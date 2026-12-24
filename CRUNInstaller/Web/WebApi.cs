
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

namespace CRUNInstaller.Web
{
    internal sealed class WebApi
    {
        private const int maxUploadBytes = 8 * 1024 * 1024;
        private static readonly Regex noncePattern = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
        private readonly ConcurrentDictionary<string, Session> sessions = new ConcurrentDictionary<string, Session>(StringComparer.Ordinal);
        private readonly SemaphoreSlim approval = new SemaphoreSlim(1);
        private readonly SemaphoreSlim requests = new SemaphoreSlim(12);
        private readonly SemaphoreSlim runningJobs = new SemaphoreSlim(4);
        private readonly string invitations;
        private readonly Func<string, bool, Task<string>> ask;
        private readonly Dictionary<string, DateTime> lastPrompt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private int authorizationGeneration;
        private volatile bool shuttingDown;

        public WebApi(string invitations, Func<string, bool, Task<string>> ask)
        {
            this.invitations = invitations;
            this.ask = ask;
        }

        public static bool IsNonce(string value) => value != null && noncePattern.IsMatch(value);

        public async Task Listen(HttpListener listener)
        {
            try
            {
                while (listener.IsListening)
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    if (!requests.Wait(0))
                    {
                        context.Response.StatusCode = 503;
                        context.Response.Close();
                        continue;
                    }

                    _ = Task.Run(async () =>
                    {
                        try { await Handle(context).ConfigureAwait(false); }
                        finally { requests.Release(); }
                    });
                }
            }
            catch (HttpListenerException) when (!listener.IsListening) { }
            catch (ObjectDisposedException) { }
        }

        public void Shutdown()
        {
            shuttingDown = true;
            RevokeAll();
        }

        public void RevokeAll()
        {
            Interlocked.Increment(ref authorizationGeneration);
            foreach (string token in sessions.Keys)
                if (sessions.TryRemove(token, out var session)) session.Revoke();
        }

        public void ExpireSessions()
        {
            foreach (var entry in sessions)
                if (entry.Value.Expired && sessions.TryRemove(entry.Key, out var old)) old.Revoke();
        }

        private async Task Handle(HttpListenerContext context)
        {
            var req = context.Request;
            var res = context.Response;

            try
            {
                if (!IPAddress.IsLoopback(req.RemoteEndPoint.Address) || req.Url.Host != "127.0.0.1")
                    throw new WebApiException(403, "local_only", "This API is available on this computer only.");

                string origin = Origin(req.Headers["Origin"]);
                if (origin == null)
                    throw new WebApiException(403, "invalid_origin", "Use a secure web origin.");

                res.AddHeader("Access-Control-Allow-Origin", origin);
                res.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                res.AddHeader("Access-Control-Allow-Headers", "Content-Type, Authorization");
                res.AddHeader("Vary", "Origin");
                res.AddHeader("Cache-Control", "no-store");
                res.AddHeader("X-Content-Type-Options", "nosniff");

                string path = req.Url.AbsolutePath;
                if (!path.StartsWith("/api/v2/", StringComparison.Ordinal))
                    throw new WebApiException(404, "unknown_operation", "This web operation does not exist.");

                if (req.HttpMethod == "OPTIONS")
                {
                    res.StatusCode = 204;
                    return;
                }

                string operation = req.HttpMethod + " " + path.Substring("/api/v2/".Length);

                if (operation == "GET status")
                {
                    await Reply(res, new
                    {
                        protocol = "crun-web",
                        apiVersion = 2,
                        version = Program.currentAssembly.GetCustomAttribute<AssemblyFileVersionAttribute>().Version,
                        features = new[] { "workspaces", "jobs.copy" },
                    }).ConfigureAwait(false);
                    return;
                }

                if (operation == "POST session")
                {
                    await Connect(req, res, origin).ConfigureAwait(false);
                    return;
                }

                var session = GetSession(req, origin);
                var query = HttpUtility.ParseQueryString(req.Url.Query, Encoding.UTF8);

                switch (operation)
                {
                    case "GET session":
                        await Reply(res, session.Info()).ConfigureAwait(false);
                        break;

                    case "POST session/revoke":
                        sessions.TryRemove(session.Token, out _);
                        session.Revoke();
                        res.StatusCode = 204;
                        break;

                    case "GET files/list":
                        string offsetText = query["offset"] ?? "0";
                        if (!int.TryParse(offsetText, out int offset) || offset < 0 || offset > 1000000)
                            throw new WebApiException(400, "invalid_offset", "The offset is invalid.");
                        await Reply(res, session.Workspace.List(query["path"], offset)).ConfigureAwait(false);
                        break;

                    case "GET files/stat":
                        await Reply(res, session.Workspace.Stat(query["path"])).ConfigureAwait(false);
                        break;

                    case "GET files/read":
                        string file = session.Workspace.Resolve(query["path"]);
                        using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
                        {
                            res.ContentType = "application/octet-stream";
                            res.ContentLength64 = input.Length;
                            await input.CopyToAsync(res.OutputStream).ConfigureAwait(false);
                        }
                        break;

                    case "POST files/write":
                        session.RequireWrite();
                        using (var content = await ReadBody(req, maxUploadBytes).ConfigureAwait(false))
                        {
                            session.RequireWrite();
                            await Helper.WriteFileAsync(session.Workspace.Resolve(query["path"]), content).ConfigureAwait(false);
                        }
                        res.StatusCode = 204;
                        break;

                    case "POST files/mkdir":
                        session.RequireWrite();
                        var folder = await ReadJson(req).ConfigureAwait(false);
                        session.RequireWrite();
                        session.Workspace.CreateDirectory(Text(folder, "path"));
                        res.StatusCode = 204;
                        break;

                    case "POST files/move":
                        session.RequireWrite();
                        var move = await ReadJson(req).ConfigureAwait(false);
                        session.RequireWrite();
                        session.Workspace.Move(Text(move, "source"), Text(move, "destination"));
                        res.StatusCode = 204;
                        break;

                    case "POST jobs/copy":
                        session.RequireWrite();
                        var copy = await ReadJson(req).ConfigureAwait(false);
                        string source = Text(copy, "source");
                        string destination = Text(copy, "destination");
                        session.Workspace.Resolve(source);
                        session.Workspace.Resolve(destination);
                        if (!runningJobs.Wait(0))
                            throw new WebApiException(409, "jobs_busy", "CRUN is running too many jobs. Try again shortly.");
                        WebCopyJob job;
                        try { job = session.NewJob(); }
                        catch { runningJobs.Release(); throw; }
                        _ = Task.Run(async () =>
                        {
                            try { await job.Run(session.Workspace, source, destination).ConfigureAwait(false); }
                            finally { runningJobs.Release(); }
                        });
                        await Reply(res, job.Snapshot(), 202).ConfigureAwait(false);
                        break;

                    case "GET jobs/status":
                        await Reply(res, session.FindJob(query["id"]).Snapshot()).ConfigureAwait(false);
                        break;

                    case "POST jobs/cancel":
                        var cancel = await ReadJson(req).ConfigureAwait(false);
                        var selected = session.FindJob(Text(cancel, "id"));
                        selected.Cancel();
                        await Reply(res, selected.Snapshot()).ConfigureAwait(false);
                        break;

                    default:
                        throw new WebApiException(404, "unknown_operation", "This web operation does not exist.");
                }
            }
            catch (WebApiException ex) { await Error(res, ex.Status, ex.Code, ex.Message).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { await Error(res, 403, "file_permission", "Windows denied access to this item.").ConfigureAwait(false); }
            catch (FileNotFoundException) { await Error(res, 404, "item_not_found", "The item does not exist.").ConfigureAwait(false); }
            catch (DirectoryNotFoundException) { await Error(res, 404, "item_not_found", "The folder does not exist.").ConfigureAwait(false); }
            catch (ArgumentException) { await Error(res, 400, "invalid_input", "The request has an invalid value.").ConfigureAwait(false); }
            catch (IOException) { await Error(res, 409, "file_conflict", "The file operation could not be completed.").ConfigureAwait(false); }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (Exception) { await Error(res, 500, "internal_error", "CRUN could not finish the request.").ConfigureAwait(false); }
            finally
            {
                try { res.Close(); }
                catch (HttpListenerException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task Connect(HttpListenerRequest req, HttpListenerResponse res, string origin)
        {
            var body = await ReadJson(req).ConfigureAwait(false);
            string nonce = Text(body, "nonce");
            string access = Text(body, "access");

            if (!IsNonce(nonce) || (access != "read" && access != "write"))
                throw new WebApiException(400, "invalid_invitation", "The invitation or permission is invalid.");

            if (!approval.Wait(0))
                throw new WebApiException(409, "approval_busy", "Another connection is awaiting approval in CRUN.");

            try
            {
                if (shuttingDown) throw new WebApiException(503, "closing", "CRUN is closing.");

                string invite = Path.Combine(invitations, nonce);
                if (!File.Exists(invite))
                    throw new WebApiException(409, "awaiting_launch", "Open CRUN to approve this connection.");

                bool expired = File.GetLastWriteTimeUtc(invite).AddMinutes(3) < DateTime.UtcNow;
                File.Delete(invite);
                if (expired) throw new WebApiException(409, "invitation_expired", "Open CRUN with a new invitation.");

                ExpireSessions();
                if (sessions.Count >= 24)
                    throw new WebApiException(409, "session_limit", "Close a CRUN session before connecting another site.");

                DateTime now = DateTime.UtcNow;
                foreach (string key in lastPrompt.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
                    lastPrompt.Remove(key);
                if (lastPrompt.ContainsKey(origin))
                    throw new WebApiException(429, "approval_rate", "Wait a few seconds before reopening this permission dialog.");
                lastPrompt[origin] = now.AddSeconds(5);

                int generation = Volatile.Read(ref authorizationGeneration);
                bool canWrite = access == "write";
                string directory = await ask(origin, canWrite).ConfigureAwait(false);
                if (directory == null) throw new WebApiException(403, "approval_denied", "The connection was cancelled in CRUN.");

                var session = new Session(NewToken(), origin, new WebWorkspace(directory), canWrite);
                sessions.TryAdd(session.Token, session);
                if (shuttingDown || Volatile.Read(ref authorizationGeneration) != generation)
                {
                    sessions.TryRemove(session.Token, out _);
                    session.Revoke();
                    throw new WebApiException(403, "approval_revoked", "The approval was revoked in CRUN.");
                }

                try { await Reply(res, new { token = session.Token, session = session.Info() }, 201).ConfigureAwait(false); }
                catch
                {
                    sessions.TryRemove(session.Token, out _);
                    session.Revoke();
                    throw;
                }
            }
            finally { approval.Release(); }
        }

        private Session GetSession(HttpListenerRequest request, string origin)
        {
            const string prefix = "Bearer ";
            string authorization = request.Headers["Authorization"];

            if (authorization == null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !sessions.TryGetValue(authorization.Substring(prefix.Length), out var session) || session.Origin != origin)
                throw new WebApiException(401, "session_required", "Authorize this site in CRUN.");

            if (session.Expired)
            {
                if (sessions.TryRemove(session.Token, out var old)) old.Revoke();
                throw new WebApiException(401, "session_expired", "The CRUN session has expired.");
            }

            return session;
        }

        private static string Origin(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
                || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)))
                return null;

            string canonical = uri.GetLeftPart(UriPartial.Authority);
            return value == canonical ? canonical : null;
        }

        private static string NewToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Helper.Base64Url.ToBase64Url(bytes);
        }

        private static async Task<MemoryStream> ReadBody(HttpListenerRequest req, int limit)
        {
            if (req.ContentLength64 > limit)
                throw new WebApiException(413, "body_too_large", "The request exceeds the size limit.");

            var body = new MemoryStream();
            try
            {
                byte[] buffer = new byte[65536];
                int size;
                while ((size = await req.InputStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    if (body.Length + size > limit)
                        throw new WebApiException(413, "body_too_large", "The request exceeds the size limit.");
                    body.Write(buffer, 0, size);
                }
                body.Position = 0;
                return body;
            }
            catch
            {
                body.Dispose();
                throw;
            }
        }

        private static async Task<Dictionary<string, object>> ReadJson(HttpListenerRequest req)
        {
            if (!string.Equals(req.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                throw new WebApiException(415, "json_required", "Send a JSON request.");

            using (var body = await ReadBody(req, 16384).ConfigureAwait(false))
            using (var reader = new StreamReader(body, Encoding.UTF8))
            {
                try
                {
                    return new JavaScriptSerializer { RecursionLimit = 8 }.Deserialize<Dictionary<string, object>>(reader.ReadToEnd())
                        ?? throw new WebApiException(400, "invalid_json", "A JSON object is required.");
                }
                catch (ArgumentException) { throw new WebApiException(400, "invalid_json", "A JSON object is required."); }
                catch (InvalidOperationException) { throw new WebApiException(400, "invalid_json", "A JSON object is required."); }
            }
        }

        private static string Text(Dictionary<string, object> body, string key) =>
            body.TryGetValue(key, out var value) && value is string text ? text
            : throw new WebApiException(400, "invalid_input", "Required text field: " + key);

        private static Task Reply(HttpListenerResponse res, object body, int status = 200)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body));
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            return res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        }

        private static async Task Error(HttpListenerResponse res, int status, string code, string message)
        {
            try { await Reply(res, new { error = new { code, message } }, status).ConfigureAwait(false); }
            catch (HttpListenerException) { }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        private sealed class Session
        {
            private readonly Dictionary<string, WebCopyJob> jobs = new Dictionary<string, WebCopyJob>(StringComparer.Ordinal);
            private readonly DateTime expiresAt = DateTime.UtcNow.AddHours(2);
            private readonly bool canWrite;
            private volatile bool revoked;

            public string Token { get; }
            public string Origin { get; }
            public WebWorkspace Workspace { get; }
            public bool Expired => revoked || expiresAt <= DateTime.UtcNow;

            public Session(string token, string origin, WebWorkspace workspace, bool canWrite)
            {
                Token = token;
                Origin = origin;
                Workspace = workspace;
                this.canWrite = canWrite;
            }

            public object Info() => new
            {
                origin = Origin,
                workspace = Workspace.Name,
                capabilities = canWrite ? new[] { "files.read", "files.write", "jobs.copy" } : new[] { "files.read" },
                expiresAt = expiresAt.ToString("o"),
            };

            public void RequireWrite()
            {
                if (Expired) throw new WebApiException(401, "session_expired", "The CRUN session has expired.");
                if (!canWrite) throw new WebApiException(403, "write_denied", "This session can only read files.");
            }

            public WebCopyJob NewJob()
            {
                lock (jobs)
                {
                    RequireWrite();
                    if (jobs.Count >= 20)
                    {
                        foreach (string id in jobs.Where(item => item.Value.Finished).Select(item => item.Key).ToArray())
                            jobs.Remove(id);
                    }

                    if (jobs.Count >= 20) throw new WebApiException(409, "jobs_busy", "This session has too many active jobs.");

                    var job = new WebCopyJob();
                    jobs.Add(job.Id, job);
                    return job;
                }
            }

            public WebCopyJob FindJob(string id)
            {
                lock (jobs)
                {
                    if (id != null && jobs.TryGetValue(id, out var job)) return job;
                    throw new WebApiException(404, "unknown_job", "This job does not exist in your session.");
                }
            }

            public void Revoke()
            {
                lock (jobs)
                {
                    revoked = true;
                    foreach (var job in jobs.Values) job.Cancel();
                }
            }
        }
    }
}
