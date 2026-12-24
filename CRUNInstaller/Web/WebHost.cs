
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CRUNInstaller.Web
{
    internal static class WebHost
    {
        private const string prefix = "crun://connect/v2/";
        private const string address = "http://127.0.0.1:51214/";

        public static bool TryStart(string[] args)
        {
            if (args.Length != 1 || !args[0].StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

            string nonce = args[0].Substring(prefix.Length);
            if (!WebApi.IsNonce(nonce)) throw new ArgumentException("The CRUN web invitation is invalid.");
            if (Helper.IsAdministrator())
                throw new InvalidOperationException("Open CRUN from a browser running as a standard user.");

            string invitations = Path.Combine(Program.trustedTokensPath, "WebInvitations");
            Directory.CreateDirectory(invitations);
            foreach (string existing in Directory.EnumerateFiles(invitations))
            {
                if (WebApi.IsNonce(Path.GetFileName(existing)) && File.GetLastWriteTimeUtc(existing).AddMinutes(3) < DateTime.UtcNow)
                    File.Delete(existing);
            }

            using (var invitation = new FileStream(Path.Combine(invitations, nonce), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (invitation.Length == 0) invitation.WriteByte(1);
            }

            using (var identity = WindowsIdentity.GetCurrent())
            using (var mutex = new Mutex(false, @"Local\CRUN.Web." + identity.User.Value))
            {
                try { if (!mutex.WaitOne(0)) return true; }
                catch (AbandonedMutexException) { }

                try
                {
                    using var process = Process.GetCurrentProcess();
                    using var marker = new EventWaitHandle(false, EventResetMode.ManualReset, ProcessMarker(process.Id));
                    Run(invitations);
                }
                finally { mutex.ReleaseMutex(); }
            }

            return true;
        }

        public static bool IsHostProcess(int pid)
        {
            if (!EventWaitHandle.TryOpenExisting(ProcessMarker(pid), out var marker)) return false;
            marker.Dispose();
            return true;
        }

        private static string ProcessMarker(int pid) => @"Local\CRUN.Web.Host." + pid;

        private static void Run(string invitations)
        {
            using var dispatcher = new Control();
            _ = dispatcher.Handle;
            using var application = new ApplicationContext();
            using var listener = new HttpListener();
            using var menu = new ContextMenuStrip();
            using var expiry = new System.Windows.Forms.Timer { Interval = 60000 };
            using var icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "CRUN Web", ContextMenuStrip = menu };
            var api = new WebApi(invitations, (origin, canWrite) => AskOnUi(dispatcher, origin, canWrite));

            listener.Prefixes.Add(address);
            listener.Start();

            menu.Items.Add("Revoke all website permissions", null, (_, _) =>
            {
                api.RevokeAll();
                icon.ShowBalloonTip(2000, "CRUN Web", "All web sessions were revoked.", ToolTipIcon.Info);
            });
            menu.Items.Add("Exit CRUN Web", null, (_, _) => application.ExitThread());
            expiry.Tick += (_, _) => api.ExpireSessions();
            expiry.Start();
            icon.Visible = true;

            var running = api.Listen(listener);
            _ = running.ContinueWith(_ =>
            {
                if (!dispatcher.IsDisposed)
                {
                    try { dispatcher.BeginInvoke(new Action(application.ExitThread)); }
                    catch (InvalidOperationException) { }
                }
            }, TaskContinuationOptions.OnlyOnFaulted);

            try { Application.Run(application); }
            finally
            {
                api.Shutdown();
                icon.Visible = false;
                listener.Stop();
                running.GetAwaiter().GetResult();
            }
        }

        private static Task<string> AskOnUi(Control dispatcher, string origin, bool canWrite)
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    string permission = canWrite ? "read, create, modify and move files" : "read files";
                    string message = origin + " is requesting permission to " + permission
                        + " in one folder you choose. The session lasts up to two hours.\n\nDo you want to choose a folder?";

                    if (MessageBox.Show(message, "CRUN Web", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        result.TrySetResult(null);
                        return;
                    }

                    using var picker = new FolderBrowserDialog { Description = "Choose the folder to share with " + origin, ShowNewFolderButton = false };
                    result.TrySetResult(picker.ShowDialog() == DialogResult.OK ? picker.SelectedPath : null);
                }
                catch (Exception ex) { result.TrySetException(ex); }
            }));

            return result.Task;
        }
    }
}
