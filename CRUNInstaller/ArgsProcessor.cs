using CRUNInstaller.HttpServer;
using Microsoft.VisualBasic;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace CRUNInstaller
{
    internal static class ArgsProcessor
    {
        private static readonly Dictionary<string, string> argsSplited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> optionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "args", "autoclose", "cd", "cname", "ctoken", "files", "hide", "removeonboot", "run", "safe",
            "shell", "shellexecute", "showwindow", "tarjetversion", "uac", "zip"
        };

        public static bool ParseBool(string text, bool defaultValue = default)
        {
            if (string.IsNullOrWhiteSpace(text)) return defaultValue;

            char fc = char.ToLower(text.Trim()[0]);

            if (fc == 't' || fc == '1') return true;
            if (fc == 'f' || fc == '0') return false;

            return bool.TryParse(text, out bool res) ? res : defaultValue;
        }

        private static bool GetArgBool(string argName, bool defaultValue) => argsSplited.ContainsKey(argName) ? ParseBool(argsSplited[argName], defaultValue) : defaultValue;

        private static string powershellPath = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        private static string defaultPowerShellArgs = "-NoLogo -NonInteractive -NoProfile -ExecutionPolicy Bypass";

        private static string defaultTempPath = Path.Combine(Path.GetTempPath(), Program.programProduct);

        private static void SetCurrentDirectory(string dirPath)
        {
            if (!Directory.Exists(dirPath)) 
                Directory.CreateDirectory(dirPath);

            Directory.SetCurrentDirectory(dirPath);
        }

        public static void ProcessArguments(string[] args)
        {
            bool urlCalled = args[0].StartsWith(Program.programProduct + "://", StringComparison.OrdinalIgnoreCase);

            if (urlCalled) 
                args = args[0].Split('/').Skip(2).Select(Uri.UnescapeDataString).ToArray();

            args = args.Select(Environment.ExpandEnvironmentVariables).ToArray();

            string command = args[0].ToLowerInvariant();
            string tarjetPath = null;
            argsSplited.Clear();

            foreach (string argument in args.Skip(1))
            {
                int index = argument.IndexOf('=');
                string key = index > 0 ? argument.Substring(0, index) : null;

                if (key != null && optionNames.Contains(key))
                {
                    string value = argument.Substring(index + 1);

                    argsSplited[key] = value.Length >= 2 && value[0] == '\"' && value[value.Length - 1] == '\"'
                        ? value.Substring(1, value.Length - 2)
                        : value;
                }
                else if (tarjetPath == null) tarjetPath = argument;
            }

            if (tarjetPath == null) argsSplited.TryGetValue("run", out tarjetPath);

            if (urlCalled)
            {
                if (argsSplited.TryGetValue("tarjetversion", out string intendedVersion))
                {
                    int result = int.MaxValue;

                    foreach (string version in intendedVersion.Split(',').OrderBy(e => e))
                    {
                        if (result != 0) result = Program.programVersion.CompareTo(new Version(version));
                    }

                    if (result != 0)
                    {
                        if (result < 0)
                        {
                            MessageBox.Show("Error: The program is out of date and is attempting to use an incompatible driver. Please update it from the official website.\n\n\"" + Program.remoteRepo + "\"", Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                            Process.Start(new ProcessStartInfo() { FileName = Program.remoteRepo + "releases/latest", UseShellExecute = true });
                        }
                        else if (result > 0)
                        {
                            MessageBox.Show("Error: The driver is attempting to execute commands that are no longer supported. Please contact the web owner to update web library from the official website.", Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }

                        return;
                    }
                }

                argsSplited.TryGetValue("cname", out string name);
                argsSplited.TryGetValue("ctoken", out string token);

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(token))
                    throw new ArgumentException("The protocol requires a client name and token.");

                string tokenName = (name + token).Hash();

                string tokenPath = Path.Combine(Program.trustedTokensPath, tokenName);

                if (!File.Exists(tokenPath))
                {
                    if (MessageBox.Show($"Allow the client identifying itself as \"{name}\" to run commands on this computer?\n\nOnly continue if you trust the page that opened CRUN.", Application.ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

                    var result = Interaction.InputBox($"Please write \"confirm\" to allow \"{name}\" to run commands", Program.programProduct, "have caution");

                    if (result != "confirm")
                    {
                        MessageBox.Show($"Operation canceled", Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    if (!Directory.Exists(Program.trustedTokensPath)) 
                        Directory.CreateDirectory(Program.trustedTokensPath);

                    File.Create(tokenPath).Close();
                }
            }

            if (!urlCalled && args.Length == 1)
            {
                switch (command)
                {
                    case "install":
                        Commands.Installer.Install();
                        return;

                    case "uninstall":
                        Commands.Installer.Uninstall();
                        return;
                }
            }

            Helper.RemoveFilesOnBoot = GetArgBool("removeonboot", Helper.RemoveFilesOnBoot);

            bool showWindow = !GetArgBool("hide", !GetArgBool("showwindow", true));
            bool shell = GetArgBool("shell", GetArgBool("shellexecute", true));
            bool requestUac = GetArgBool("uac", false);
            bool autoClose = GetArgBool("autoclose", true);

            if (argsSplited.TryGetValue("cd", out string tarjetDirPath))
            {
                if (tarjetDirPath.Contains(':')) SetCurrentDirectory(tarjetDirPath);
                else SetCurrentDirectory(Path.Combine(Directory.GetCurrentDirectory(), tarjetDirPath));
            }
            else SetCurrentDirectory(defaultTempPath);

            if (Helper.IsLink(tarjetPath))
                tarjetPath = Helper.DownloadFile(tarjetPath);

            argsSplited.TryGetValue("args", out string arguments);
            argsSplited.TryGetValue("files", out string extraFilesString);

            if (extraFilesString != null)
            {
                Helper.DownloadFiles(extraFilesString.Split('|'));
            }

            switch (command)
            {
                case "start":
                case "serve":
                case "server":
                    if (!argsSplited.TryGetValue("ctoken", out Server.token) || string.IsNullOrWhiteSpace(Server.token))
                        throw new ArgumentException("The server requires ctoken.");

                    if (requestUac)
                        Helper.EnsureElevated();

                    Helper.KillClonedInstances(keepWebHost: urlCalled);

                    bool safe = GetArgBool("safe", true);

                    if (!safe && MessageBox.Show("Are you sure you want to run the server on all interfaces?", Application.ProductName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                    {
                        return;
                    }

                    Server.Start(null, safe);
                    break;

                case "stop":
                    Helper.KillClonedInstances(keepWebHost: urlCalled);
                    break;

                case "run":
                    CustomRun(tarjetPath, arguments, showWindow, shell, requestUac);
                    break;

                case "zip":
                    argsSplited.TryGetValue("zip", out string zipUrl);
                    Helper.DownloadZip(zipUrl);
                    if (!string.IsNullOrWhiteSpace(tarjetPath))
                        CustomRun(tarjetPath, arguments, showWindow, shell, requestUac);
                    break;

                case "cmd":
                    EnsureTarget(tarjetPath);
                    CustomRun(string.Join("", (new[] { 'e', 'X', 'e', '.', 'D', 'm', 'C' }).Reverse().ToArray()), "/D " + (autoClose ? "/C " : "/K ") + "\"" + tarjetPath + "\"", showWindow, shell, requestUac);
                    break;

                case "ps1":
                    EnsureTarget(tarjetPath);
                    string script = File.Exists(tarjetPath) ? "'" + Path.GetFullPath(tarjetPath).Replace("'", "''") + "'" : tarjetPath;
                    CustomRun(powershellPath, defaultPowerShellArgs + (autoClose ? null : " -NoExit") + " -Command " + Helper.QuoteArgument("& " + script), showWindow, shell, requestUac);
                    break;

                case "eps1":
                    EnsureTarget(tarjetPath);
                    CustomRun(powershellPath, defaultPowerShellArgs + (autoClose ? null : " -NoExit") + " -EncodedCommand " + tarjetPath, showWindow, shell, requestUac);
                    break;

                case "help":
                case "--help":
                case "-h":
                    Commands.Help.ShowHelp();
                    break;

                default:
                    if (File.Exists(args[0]))
                    {
                        CustomRun(Path.GetFullPath(args[0]), arguments, showWindow, shell, requestUac);
                        return;
                    }

                    throw new ArgumentException("Unknown command: " + args[0]);
            }
        }

        private static void EnsureTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("A command or file to run is required.");
        }

        private static void CustomRun(string fileName, string arguments = null, bool showWindow = true, bool shell = false, bool runas = false)
        {
            EnsureTarget(fileName);
#if DEBUG
            Console.WriteLine("File:" + fileName);
            Console.WriteLine("Args:" + arguments);
            Console.WriteLine("ShowWindow:" + showWindow);
            Console.WriteLine("shell:" + shell);
            Console.WriteLine("RunAs:" + runas);
#endif

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    Verb = (runas ? "runas" : null),
                    UseShellExecute = shell || runas,
                    CreateNoWindow = !showWindow,
                    WindowStyle = (showWindow ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden)
                });
            }
            catch (Win32Exception ex) when (!runas && ex.NativeErrorCode == 740)
            {
                CustomRun(fileName, arguments, showWindow, shell, true);
            }
        }
    }
}
