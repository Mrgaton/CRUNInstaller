using Microsoft.Win32;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace CRUNInstaller.Commands
{
    internal static class Installer
    {
        private static readonly string localFontName = Program.programProduct + "Font.ttf";
        private static readonly string fontPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), localFontName);

        private const string fontsRegKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";
        private static readonly string regInstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Program.programProduct;
        private static readonly string protocolCommandPath = Program.programProduct + @"\shell\open\command";
        private static readonly string[] installValueNames = ["DisplayName", "Publisher", "DisplayVersion", "UninstallString"];

        private const string autoLaunchProtocolsKeyValue = "AutoLaunchProtocolsFromOrigins";
        private const string allowedOrigin = "https://gato.ovh";

        private static readonly string[] regBrowsersAllowListPath = [
            @"Software\Policies\Google\Chrome",
            @"Software\Policies\Microsoft\Edge",
            @"Software\Policies\BraveSoftware\Brave",
            @"Software\Policies\Mozilla\Firefox"
        ];

        public static void Install()
        {
            Helper.EnsureElevated(wait: true);

            RunExclusive(() => ApplyChanges((rollback, backups) =>
            {
                if (!File.Exists(fontPath))
                {
                    using (var font = Program.currentAssembly.GetManifestResourceStream("CRUNInstaller.CrunRfont-Regularo.ttf"))
                    {
                        if (font == null) throw new InvalidOperationException("The installer font is missing.");
                        Helper.WriteFileAsync(fontPath, font).GetAwaiter().GetResult();
                    }
                    rollback.Push(() => File.Delete(fontPath));
                }

                SetRegistryValue(Registry.LocalMachine, fontsRegKey, localFontName, localFontName, rollback);

                if (!Helper.OnInstallPath)
                {
                    Helper.KillClonedInstances(Program.installPath);
                    ReplaceExecutable(rollback, backups);
                }

                SetRegistryValue(Registry.LocalMachine, regInstallKeyPath, "DisplayName", Program.programProduct + " Uninstaller", rollback);
                SetRegistryValue(Registry.LocalMachine, regInstallKeyPath, "Publisher", "TnfCorp", rollback);
                SetRegistryValue(Registry.LocalMachine, regInstallKeyPath, "DisplayVersion", Program.programVersion.ToString(), rollback);
                SetRegistryValue(Registry.LocalMachine, regInstallKeyPath, "UninstallString", "\"" + Program.installPath + "\" Uninstall", rollback);

                UpdateBrowserPolicies(true, rollback);

                SetRegistryValue(Registry.ClassesRoot, Program.programProduct, string.Empty, $"URL: {Program.programProduct} Protocol", rollback);
                SetRegistryValue(Registry.ClassesRoot, Program.programProduct, "URL Protocol", string.Empty, rollback);
                SetRegistryValue(Registry.ClassesRoot, protocolCommandPath, string.Empty, "\"" + Program.installPath + "\" \"%1\"", rollback);
            }));

            MessageBox.Show($"CRUN v{Program.programVersion} installed successfully", Application.ProductName + " Installer", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        public static void Uninstall()
        {
            Helper.EnsureElevated(wait: true);

            if (Helper.OnInstallPath)
            {
                string tempFilePath = Helper.GetTempFilePath(Path.GetTempPath(), ".exe");

                File.Copy(Program.currentAssembly.Location, tempFilePath);
                Helper.RemoveOnBoot(tempFilePath);
                using (Process.Start(tempFilePath, "Uninstall")) { }
                return;
            }

            if (MessageBox.Show("Are you sure you want to uninstall CRUN? :C", Application.ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            RunExclusive(() =>
            {
                Helper.KillClonedInstances(Program.installPath);

                ApplyChanges((rollback, backups) =>
                {
                    MoveToBackup(Program.installPath, rollback, backups);
                    MoveToBackup(fontPath, rollback, backups);

                    SetRegistryValue(Registry.LocalMachine, fontsRegKey, localFontName, null, rollback);
                    UpdateBrowserPolicies(false, rollback);

                    foreach (string name in installValueNames)
                        SetRegistryValue(Registry.LocalMachine, regInstallKeyPath, name, null, rollback);

                    SetRegistryValue(Registry.ClassesRoot, protocolCommandPath, string.Empty, null, rollback);
                    SetRegistryValue(Registry.ClassesRoot, Program.programProduct, "URL Protocol", null, rollback);
                    SetRegistryValue(Registry.ClassesRoot, Program.programProduct, string.Empty, null, rollback);

                    DeleteEmptyKey(Registry.LocalMachine, regInstallKeyPath);
                    DeleteEmptyProtocolKeys();

                    if (Directory.Exists(Program.trustedTokensPath))
                    {
                        string backup = Helper.GetTempFilePath(Path.GetDirectoryName(Program.trustedTokensPath), ".bak");
                        Directory.Move(Program.trustedTokensPath, backup);
                        rollback.Push(() => Directory.Move(backup, Program.trustedTokensPath));
                        backups.Add(backup);
                    }
                });
            });

            MessageBox.Show(Program.programProduct + " uninstalled successfully", Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void RunExclusive(Action action)
        {
            using var mutex = new Mutex(false, @"Global\" + Program.programProduct + "Installer");

            try
            {
                if (!mutex.WaitOne(0))
                    throw new InvalidOperationException("Another installation or uninstallation is already running.");
            }
            catch (AbandonedMutexException) { }

            try { action(); }
            finally { mutex.ReleaseMutex(); }
        }

        private static void ApplyChanges(Action<Stack<Action>, List<string>> action)
        {
            var rollback = new Stack<Action>();
            var backups = new List<string>();

            try
            {
                action(rollback, backups);
            }
            catch (Exception ex)
            {
                var errors = new List<Exception> { ex };

                while (rollback.Count > 0)
                {
                    try { rollback.Pop()(); }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count > 1)
                    throw new AggregateException("The installer could not restore all changes.", errors);

                throw;
            }

            foreach (string backup in backups) DeleteBackup(backup);
        }

        private static void ReplaceExecutable(Stack<Action> rollback, List<string> backups)
        {
            string destination = Program.installPath;
            string directory = Path.GetDirectoryName(destination);
            string staged = Helper.GetTempFilePath(directory, ".tmp");

            try
            {
                File.Copy(Program.currentAssembly.Location, staged);

                if (File.Exists(destination))
                {
                    string backup = Helper.GetTempFilePath(directory, ".bak");
                    rollback.Push(() => RestoreFile(backup, destination));
                    File.Replace(staged, destination, backup);
                    backups.Add(backup);
                }
                else
                {
                    File.Move(staged, destination);
                    rollback.Push(() => File.Delete(destination));
                }
            }
            finally
            {
                DeleteBackup(staged);
            }
        }

        private static void MoveToBackup(string path, Stack<Action> rollback, List<string> backups)
        {
            if (!File.Exists(path)) return;

            string backup = Helper.GetTempFilePath(Path.GetDirectoryName(path), ".bak");
            File.Move(path, backup);
            rollback.Push(() => RestoreFile(backup, path));
            backups.Add(backup);
        }

        private static void RestoreFile(string backup, string destination)
        {
            if (!File.Exists(backup)) return;

            if (File.Exists(destination)) File.Replace(backup, destination, null);
            else File.Move(backup, destination);
        }

        private static void DeleteBackup(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else File.Delete(path);
            }
            catch (IOException) { Helper.RemoveOnBoot(path); }
            catch (UnauthorizedAccessException) { Helper.RemoveOnBoot(path); }
        }

        private static void SetRegistryValue(RegistryKey root, string path, string name, string value, Stack<Action> rollback)
        {
            using var existingKey = root.OpenSubKey(path, true);
            var oldValue = existingKey?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var oldKind = oldValue == null ? RegistryValueKind.Unknown : existingKey.GetValueKind(name);

            if (value == null && oldValue == null) return;
            if (oldKind == RegistryValueKind.String && Equals(oldValue, value)) return;

            if (existingKey == null)
            {
                var newPaths = new List<string>();
                string parent = path;

                while (parent.Length > 0)
                {
                    using var key = root.OpenSubKey(parent);
                    if (key != null) break;

                    newPaths.Add(parent);
                    int separator = parent.LastIndexOf('\\');
                    parent = separator < 0 ? string.Empty : parent.Substring(0, separator);
                }

                using var newKey = root.CreateSubKey(path);
                rollback.Push(() =>
                {
                    using (var key = root.OpenSubKey(path, true)) key?.DeleteValue(name, false);
                    foreach (string newPath in newPaths) DeleteEmptyKey(root, newPath);
                });
                newKey.SetValue(name, value, RegistryValueKind.String);
            }
            else
            {
                rollback.Push(() =>
                {
                    using var key = oldValue == null ? root.OpenSubKey(path, true) : root.CreateSubKey(path);
                    if (oldValue == null) key?.DeleteValue(name, false);
                    else key.SetValue(name, oldValue, oldKind);
                });

                if (value == null) existingKey.DeleteValue(name, false);
                else existingKey.SetValue(name, value, RegistryValueKind.String);
            }
        }

        private static void DeleteEmptyKey(RegistryKey root, string path)
        {
            using (var key = root.OpenSubKey(path))
            {
                if (key == null || key.ValueCount != 0 || key.SubKeyCount != 0) return;
            }

            root.DeleteSubKey(path, false);
        }

        private static void DeleteEmptyProtocolKeys()
        {
            DeleteEmptyKey(Registry.ClassesRoot, protocolCommandPath);
            DeleteEmptyKey(Registry.ClassesRoot, Program.programProduct + @"\shell\open");
            DeleteEmptyKey(Registry.ClassesRoot, Program.programProduct + @"\shell");
            DeleteEmptyKey(Registry.ClassesRoot, Program.programProduct);
        }

        private static void UpdateBrowserPolicies(bool install, Stack<Action> rollback)
        {
            foreach (string path in regBrowsersAllowListPath)
            {
                using var key = Registry.LocalMachine.OpenSubKey(path);
                var current = key?.GetValue(autoLaunchProtocolsKeyValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (current != null && (current is not string || key.GetValueKind(autoLaunchProtocolsKeyValue) != RegistryValueKind.String)) continue;

                string value = UpdateBrowserPolicy((string)current, install, out bool changed);
                if (changed) SetRegistryValue(Registry.LocalMachine, path, autoLaunchProtocolsKeyValue, value, rollback);
            }
        }

        private static string UpdateBrowserPolicy(string json, bool install, out bool changed)
        {
            var serializer = new JavaScriptSerializer();
            List<Dictionary<string, object>> policies;
            changed = false;

            bool repaired = false;
            try
            {
                string text = json?.Trim();
                if (text != null && text.StartsWith("[,", StringComparison.Ordinal))
                {
                    text = "[" + text.Substring(2);
                    repaired = true;
                }

                policies = text == null ? [] : serializer.Deserialize<List<Dictionary<string, object>>>(text);
            }
            catch (ArgumentException) { return json; }
            catch (InvalidOperationException) { return json; }

            if (policies == null) return json;

            if (install)
            {
                if (policies.Any(IsCrunPolicy))
                {
                    if (!repaired) return json;
                }
                else
                {
                    policies.Add(new Dictionary<string, object>
                    {
                        { "protocol", Program.programProduct.ToLowerInvariant() },
                        { "allowed_origins", new[] { allowedOrigin } }
                    });
                }
            }
            else
            {
                if (policies.RemoveAll(policy => IsCrunPolicy(policy) && policy.Count == 2
                    && policy.TryGetValue("allowed_origins", out var origins) && origins is IEnumerable values
                    && values.Cast<object>().SequenceEqual(new object[] { allowedOrigin })) == 0) return json;
            }

            changed = true;
            return policies.Count == 0 ? null : serializer.Serialize(policies);
        }

        private static bool IsCrunPolicy(Dictionary<string, object> policy) =>
            policy != null && policy.TryGetValue("protocol", out var protocol)
            && string.Equals(protocol as string, Program.programProduct, StringComparison.OrdinalIgnoreCase);
    }
}