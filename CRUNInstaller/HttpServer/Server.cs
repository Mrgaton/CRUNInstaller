using Microsoft.Win32;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

namespace CRUNInstaller.HttpServer
{
    internal static class Server
    {
        public static HttpListener listener;

        public static string token;

        private static readonly ushort[] defaultPorts = [51213, 61213];

        public static void Start(ushort[] ports = null, bool safe = true)
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new ArgumentException("The server requires a token.");

            ServicePointManager.DefaultConnectionLimit = 1000;

            using (listener = new HttpListener())
            using (var cancellation = new CancellationTokenSource())
            {
                foreach (var port in ports ?? defaultPorts)
                {
                    listener.Prefixes.Add($"http://{(!safe ? "*" : "127.0.0.1")}:" + port + '/');
                }

                Volatile.Write(ref running, 1);
                Interlocked.Exchange(ref lastHealthCheck, DateTime.UtcNow.Ticks);
                listener.Start();

                var watchdog = WatchHealth(cancellation.Token);
                try
                {
                    HandleIncomingConnections().GetAwaiter().GetResult();
                }
                finally
                {
                    cancellation.Cancel();
                    watchdog.GetAwaiter().GetResult();
                }
            }
        }

        private static long lastHealthCheck;
        private static int running;

        private static async Task WatchHealth(CancellationToken cancellation)
        {
            try
            {
                while (Volatile.Read(ref running) != 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), cancellation).ConfigureAwait(false);

                    if (Sockets.Count == 0 && Interlocked.Read(ref lastHealthCheck) < DateTime.UtcNow.AddMinutes(-2).Ticks)
                    {
                        Stop();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private static void Stop()
        {
            if (Interlocked.Exchange(ref running, 0) == 0) return;

            Sockets.CloseAll();
            listener.Stop();
        }

        private static async Task HandleIncomingConnections()
        {
            try
            {
                while (Volatile.Read(ref running) != 0)
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => context.Request.IsWebSocketRequest ? Sockets.Handle(context) : HandleRequest(context.Request, context.Response));
                }
            }
            catch (HttpListenerException) when (Volatile.Read(ref running) == 0) { }
            catch (ObjectDisposedException) when (Volatile.Read(ref running) == 0) { }
        }

        private const string PathNotFound = "Path not found";

        private static byte[] ReadRange(string path, long offset, int length)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Position = offset;

            var buffer = new byte[(int)Math.Max(0, Math.Min(length, file.Length - offset))];
            int total = 0, count;

            while (total < buffer.Length && (count = file.Read(buffer, total, buffer.Length - total)) > 0) total += count;

            if (total < buffer.Length) Array.Resize(ref buffer, total);

            return buffer;
        }

        private static object ToRegistryData(string value, RegistryValueKind kind)
        {
            switch (kind)
            {
                case RegistryValueKind.MultiString: return value.Split('\n');
                case RegistryValueKind.DWord: return unchecked((int)long.Parse(value));
                case RegistryValueKind.QWord: return long.Parse(value);
                case RegistryValueKind.Binary:
                    string hex = value.Replace("-", "").Replace(" ", "");
                    return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
                default: return value;
            }
        }

        private static async Task HandleRequest(HttpListenerRequest req, HttpListenerResponse res)
        {
            bool closeServer = false;

            try
            {
                if (!req.IsLocal)
                {
                    res.StatusCode = 403;
                    return;
                }

                res.AddHeader("Access-Control-Allow-Origin", "*");
                res.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                res.AddHeader("Access-Control-Allow-Headers", "Content-Type, Authorization");

                if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))    
                {
                    res.Return();
                    return;
                }

                if (!string.Equals(req.Headers["Authorization"], token, StringComparison.Ordinal))
                {
                    res.StatusCode = 401;
                    await res.Return("Unauthorized");
                    return;
                }

                NameValueCollection query = new NameValueCollection();

                var requestQuery = HttpUtility.ParseQueryString(req.Url.Query, Encoding.UTF8);
                foreach (string key in requestQuery.AllKeys)
                    query[key] = Environment.ExpandEnvironmentVariables(requestQuery[key] ?? string.Empty);

                string path = query["path"];
                string uriLowered = req.Url.LocalPath.ToLowerInvariant();

                switch (uriLowered)
                {
                    case "/close" when req.HttpMethod == "POST":
                        res.Return();
                        closeServer = true;
                        break;

                    case "/gcd":
                        await res.Return(Directory.GetCurrentDirectory());
                        break;

                    case "/scd":
                        Directory.SetCurrentDirectory(path);
                        res.Return();
                        break;

                    case "/read":
                        if (query["offset"] != null || query["length"] != null)
                        {
                            await res.Return(Convert.ToBase64String(ReadRange(path, long.Parse(query["offset"] ?? "0"), int.Parse(query["length"] ?? "65536"))));
                            break;
                        }

                        bool base64 = bool.TryParse(query["base64"], out bool result) && result;

                        if (base64) 
                            await res.Return(Convert.ToBase64String(File.ReadAllBytes(path)));
                        else 
                            await res.Return(File.ReadAllText(path));
                        break;

                    case "/list":
                        var pattern = query["pattern"];

                        if (!string.IsNullOrEmpty(pattern))
                        {
                            await res.Return(string.Join("\n", Directory.EnumerateDirectories(path, pattern).Select(dir => dir + '\\').Concat(Directory.EnumerateFiles(path, pattern))));

                        }
                        else
                        {
                            await res.Return(string.Join("\n", Directory.EnumerateDirectories(path).Select(dir => dir + '\\').Concat(Directory.EnumerateFiles(path))));
                        }
                        break;

                    case "/exist":
                        await res.Return((Directory.Exists(path) || (!query.GetBoolean("directory") && File.Exists(path))).ToString());
                        break;

                    case "/move":
                        if (Directory.Exists(path))
                        {
                            Directory.Move(path, query["new"]);
                        }
                        else
                        {
                            File.Move(path, query["new"]);
                        }
                        
                        res.Return();
                        break;

                    case "/write":
                        bool append = query.GetBoolean("append");

                        using (var source = req.InputStream)
                        {
                            if (append || query["offset"] != null)
                            {
                                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                                file.Position = append ? file.Length : long.Parse(query["offset"]);
                                await source.CopyToAsync(file);
                            }
                            else await Helper.WriteFileAsync(path, source);
                        }

                        res.Return();
                        break;

                    case "/download":
                        using (var source = await Program.client.GetStreamAsync(query["url"]))
                            await Helper.WriteFileAsync(path, source);
                        res.Return();
                        break;

                    case "/attributes":
                        if (!Directory.Exists(path) && !File.Exists(path))
                        {
                            res.StatusCode = 404;
                            await res.Return(PathNotFound);
                        }
                        else
                        {
                            await res.Return(File.GetAttributes(path).ToString());
                        }

                        break;

                    case "/delete":
                        if (Directory.Exists(path))
                        {
                            Directory.Delete(path, bool.TryParse(query["recursive"], out bool recursive) && recursive);
                        }
                        else if (!query.GetBoolean("directory") && File.Exists(path))
                        {
                            File.Delete(path);
                        }
                        else
                        {
                            res.StatusCode = 404;
                            await res.Return(PathNotFound);
                            break;
                        }

                        await res.Return(true.ToString());
                        break;

                    case "/plist":
                        await res.Return(string.Join("\n", Process.GetProcesses().Select(p => p.ProcessName + '|' + p.Id)));
                        break;

                    case "/pkill":
                        string processName = query["name"];

                        List<Process> tarjetProcesses = [];

                        if (processName != null)
                        {
                            foreach (var procName in processName.Split('|'))
                            {
                                foreach (var proc in Process.GetProcessesByName(procName.EndsWith(".exe", StringComparison.InvariantCultureIgnoreCase) ? procName.Substring(0, procName.Length - 4) : procName))
                                {
                                    tarjetProcesses.Add(proc);
                                }
                            }
                        }
                        else if (int.TryParse(query["pid"], out int pid) && pid > 0) tarjetProcesses.Add(Process.GetProcessById(pid));

                        foreach (var proc in tarjetProcesses) proc.Kill();
                        await res.Return(tarjetProcesses.Count.ToString());
                        break;

                    case "/run":
                        bool hide = ArgsProcessor.ParseBool(query["hide"]);
                        bool async = ArgsProcessor.ParseBool(query["async"]);
                        bool detail = ArgsProcessor.ParseBool(query["detail"]);
                        bool uac = ArgsProcessor.ParseBool(query["uac"]) && !Helper.IsAdministrator();
                        bool capture = !async && !uac;

                        if (Helper.IsLink(path)) path = Helper.DownloadFile(path);

                        ProcessStartInfo info = new ProcessStartInfo()
                        {
                            FileName = path,
                            Arguments = query["args"],

                            CreateNoWindow = hide,
                            UseShellExecute = uac || (async && ArgsProcessor.ParseBool(query["shell"], false)),
                            RedirectStandardOutput = capture,
                            RedirectStandardError = capture,

                            Verb = uac ? "runas" : "",
                            WindowStyle = hide ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
                        };

                        using (var p = Process.Start(info))
                        {
                            if (async)
                            {
                                res.Return();
                                break;
                            }

                            var errorReader = capture ? p.StandardError.ReadToEndAsync() : Task.FromResult(string.Empty);

                            if (detail)
                            {
                                string stdout = capture ? await p.StandardOutput.ReadToEndAsync() : string.Empty;
                                string stderr = await errorReader;
                                p?.WaitForExit();

                                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                                await res.Return(serializer.Serialize(new { code = p?.ExitCode, stdout, stderr }));
                            }
                            else
                            {
                                res.ContentType = "text/plain; charset=utf-8";
                                using (var sw = new StreamWriter(res.OutputStream, new UTF8Encoding(false), 1024, leaveOpen: true))
                                {
                                    string line;
                                    while (capture && (line = await p.StandardOutput.ReadLineAsync()) != null)
                                        await sw.WriteLineAsync(line);

                                    await sw.WriteAsync(await errorReader);
                                }

                                p?.WaitForExit();
                            }
                        }
                        break;

                    case "/unzip":
                        using (var source = await Program.client.GetStreamAsync(query["url"]))
                            Helper.UnzipFromMemory(source, path, overwrite: false);

                        res.Return();
                        break;

                    case "/health":
                        Interlocked.Exchange(ref lastHealthCheck, DateTime.UtcNow.Ticks);

                        res.Return();
                        break;

                    case "/service/start":
                        using (var service = new ServiceController(path))
                            service.Start(string.IsNullOrEmpty(query["args"]) ? [] : query["args"].Split('|'));
                        res.Return();
                        break;
                    case "/service/stop":
                        using (var service = new ServiceController(path))
                            service.Stop();
                        res.Return();
                        break;
                    case "/service/restart":
                        using (var service = new ServiceController(path))
                        {
                            service.Stop();
                            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                            service.Start(string.IsNullOrEmpty(query["args"]) ? [] : query["args"].Split('|'));
                        }
                        res.Return();
                        break;
                    case "/service/info":
                        using (var service = new ServiceController(path))
                            await res.Return($"{service.DisplayName}|{service.ServiceType}|{service.StartType}|{service.Status}");
                        break;
                    case "/service/list":
                        var content = ServiceController.GetServices().Select(s =>
                        s.DisplayName + '|' + s.ServiceType + '|' + s.StartType + '|' + s.Status);

                        await res.Return(string.Join("\n", content));
                        break;

                    case "/env":
                        var sb = new StringBuilder();
                        foreach(DictionaryEntry env in Environment.GetEnvironmentVariables())
                        {
                            sb.AppendLine(env.Key + "=" + env.Value);
                        }
                        await res.Return(sb.ToString());
                        break;

                    case "/registry/get":
                        {
                            var subKeyPath = path.Contains("\\") ? path.Substring(path.IndexOf('\\') + 1) : string.Empty;
                            var hive = Helper.ParseHive(path.Split('\\')[0]);

                            using (var regKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(subKeyPath))
                            {
                                var val = regKey?.GetValue(query["key"]);

                                if (val is byte[])
                                {
                                    await res.Return(BitConverter.ToString((byte[])val));
                                }
                                else
                                {
                                    await res.Return(val?.ToString() ?? string.Empty);
                                }
                            }
                            break;
                        }

                    case "/registry/set":
                        {
                            var subKeyPath = path.Contains("\\") ? path.Substring(path.IndexOf('\\') + 1) : string.Empty;
                            var hive = Helper.ParseHive(path.Split('\\')[0]);
                            using (var regKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default).CreateSubKey(subKeyPath))
                            {
                                var kind = (RegistryValueKind)Enum.Parse(typeof(RegistryValueKind), query["kind"], true);
                                regKey.SetValue(query["key"], ToRegistryData(requestQuery["value"] ?? string.Empty, kind), kind);
                                res.Return();
                            }
                            break;
                        }

                    case "/registry/delete":
                        {
                            var subKeyPath = path.Contains("\\") ? path.Substring(path.IndexOf('\\') + 1) : string.Empty;
                            var hive = Helper.ParseHive(path.Split('\\')[0]);
                            using (var regKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(subKeyPath, writable: true))
                            {
                                regKey?.DeleteValue(query["key"], throwOnMissingValue: false);
                                res.Return();
                            }
                            break;
                        }

                    case "/registry/list":
                        {
                            var subKeyPath = path.Contains("\\") ? path.Substring(path.IndexOf('\\') + 1) : string.Empty;
                            var hive = Helper.ParseHive(path.Split('\\')[0]);
                            using (var regKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default).OpenSubKey(subKeyPath, writable: false))
                            {
                                if (regKey == null)
                                {
                                    res.StatusCode = 404;
                                    await res.Return(PathNotFound);
                                }
                                else
                                {
                                    await res.Return(string.Join("\n", regKey.GetValueNames().Select(v => v + '=' + regKey.GetValue(v)).Concat(regKey.GetSubKeyNames().Select(skn => skn + '\\'))));
                                }
                            }
                            break;
                        }

                    case "/management/query":
                        var oquery = path.StartsWith("win32_", StringComparison.OrdinalIgnoreCase) ? path : "Win32_" + path;
                        string formattedResult;

                        using (var searcher = new ManagementObjectSearcher("select * from " + oquery))
                        using (var results = searcher.Get())
                        using (var wmiObject = results.Cast<ManagementObject>().FirstOrDefault())
                        {
                            if (wmiObject == null)
                            {
                                res.StatusCode = 404;
                                formattedResult = $"No WMI object found for query: 'select * from {oquery}'";
                            }
                            else
                            {
                                var formattedProperties = wmiObject.Properties
                                    .Cast<PropertyData>()
                                    .Select(prop => {
                                        string key = prop.Name;
                                        object value = prop.Value;
                                        string valueString;

                                        if (value == null)
                                        {
                                            valueString = "null";
                                        }
                                        else if (prop.IsArray && value is byte[] byteArray)
                                        {
                                            valueString = string.Concat(byteArray.Select(b => b.ToString("X2")));
                                        }
                                        else if (prop.IsArray && value is Array arr)
                                        {
                                            var elements = arr.Cast<object>()
                                                              .Select(el => el?.ToString() ?? "null");
                                            valueString = $"[{string.Join(", ", elements)}]";
                                        }
                                        else
                                        {
                                            valueString = value.ToString();
                                        }

                                        return $"{key}={valueString}";
                                    });

                                formattedResult = string.Join(Environment.NewLine, formattedProperties);
                            }
                        }

                        await res.Return(formattedResult);
                        break;

                    case "/dllinvoke":
                       var returned = DynamicInvoker.InvokeSingle(query["dll"], query["method"], requestQuery["params"], System.Runtime.InteropServices.CallingConvention.Winapi, query["returnType"] ?? "void");

                        await res.Return(returned);
                        break;

                    default:
                        if (Api.Has(uriLowered))
                        {
                            await res.Return(await Api.Invoke(uriLowered, req.InputStream));
                            break;
                        }

                        res.StatusCode = 404;
                        await res.Return("Not found " + req.Url.PathAndQuery.ToString());
                        break;
                }

            }
            catch (Exception ex)
            {
                try
                {
                    res.StatusCode = 500;
                    await res.Return(ex.Message);
                }
                catch (HttpListenerException) { }
                catch (InvalidOperationException) { }
                catch (IOException) { }
            }
            finally
            {
                try { res.Close(); }
                catch (HttpListenerException) { }
                catch (IOException) { }
                if (closeServer) Stop();
            }
        }

    }
}