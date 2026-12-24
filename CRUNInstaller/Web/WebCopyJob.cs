
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CRUNInstaller.Web
{
    internal sealed class WebCopyJob
    {
        private readonly object stateLock = new object();
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private string state = "running";
        private string error;
        private long totalBytes;
        private long bytesCopied;

        public string Id { get; } = Guid.NewGuid().ToString("N");

        public object Snapshot()
        {
            lock (stateLock)
            {
                return new
                {
                    id = Id,
                    state,
                    totalBytes = Interlocked.Read(ref totalBytes),
                    bytesCopied = Interlocked.Read(ref bytesCopied),
                    error,
                };
            }
        }

        public bool Finished
        {
            get
            {
                lock (stateLock) return state != "running" && state != "cancelling";
            }
        }

        public void Cancel()
        {
            lock (stateLock)
            {
                if (state != "running") return;
                state = "cancelling";
                cancellation.Cancel();
            }
        }

        public async Task Run(WebWorkspace workspace, string source, string destination)
        {
            string temporary = null;

            try
            {
                string from = workspace.Resolve(source);
                string to = workspace.Resolve(destination);

                using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
                {
                    Interlocked.Exchange(ref totalBytes, input.Length);
                    string candidate = Path.Combine(Path.GetDirectoryName(to), Path.GetRandomFileName());

                    using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        temporary = candidate;
                        byte[] buffer = new byte[65536];
                        int count;

                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation.Token).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, count, cancellation.Token).ConfigureAwait(false);
                            Interlocked.Add(ref bytesCopied, count);
                        }
                    }
                }

                lock (stateLock)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    File.Move(temporary, workspace.Resolve(destination));
                    temporary = null;
                    state = "completed";
                }
            }
            catch (OperationCanceledException)
            {
                lock (stateLock) state = "cancelled";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is WebApiException)
            {
                lock (stateLock)
                {
                    state = cancellation.IsCancellationRequested ? "cancelled" : "failed";
                    if (state == "failed") error = "The file could not be copied. Check that the source exists and the destination is free.";
                }
            }
            finally
            {
                if (temporary != null)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                lock (stateLock) cancellation.Dispose();
            }
        }
    }
}
