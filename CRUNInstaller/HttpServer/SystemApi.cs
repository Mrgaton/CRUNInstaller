using Microsoft.Win32;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, Load;
            public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
        }

        [DllImport("kernel32")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32")] private static extern ulong GetTickCount64();
        [DllImport("user32")] private static extern bool LockWorkStation();

        private static void MapSystem()
        {
            Map("system/info", args =>
            {
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                GlobalMemoryStatusEx(ref memory);

                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var system = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                using var processor = machine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");

                int build = int.Parse((string)system.GetValue("CurrentBuildNumber"));
                string name = (string)system.GetValue("ProductName");

                return new
                {
                    os = build >= 22000 ? name.Replace("Windows 10", "Windows 11") : name,
                    build,
                    machine = Environment.MachineName,
                    user = Environment.UserName,
                    domain = Environment.UserDomainName,
                    administrator = Helper.IsAdministrator(),
                    cpu = ((string)processor?.GetValue("ProcessorNameString"))?.Trim(),
                    processors = Environment.ProcessorCount,
                    memoryTotal = memory.TotalPhysical,
                    memoryFree = memory.AvailablePhysical,
                    uptimeSeconds = GetTickCount64() / 1000,
                    screens = Screen.AllScreens.Select(screen => new
                    {
                        x = screen.Bounds.X,
                        y = screen.Bounds.Y,
                        width = screen.Bounds.Width,
                        height = screen.Bounds.Height,
                        primary = screen.Primary,
                    }).ToArray(),
                };
            });

            Map("system/env", args => Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value));

            Map("system/setenv", args =>
            {
                var target = (EnvironmentVariableTarget)Enum.Parse(typeof(EnvironmentVariableTarget), args.Text("target", "Process"), true);
                Environment.SetEnvironmentVariable(args.Require("name"), args.Text("value"), target);
                return true;
            });

            Map("system/power", args =>
            {
                bool force = args.Flag("force");
                string options = " /t " + args.Number("delay") + (force ? " /f" : "");

                switch (args.Require("action").ToLowerInvariant())
                {
                    case "shutdown": RunTool("shutdown.exe", "/s" + options); break;
                    case "restart": RunTool("shutdown.exe", "/r" + options); break;
                    case "abort": RunTool("shutdown.exe", "/a"); break;
                    case "logoff": RunTool("shutdown.exe", "/l"); break;
                    case "lock": LockWorkStation(); break;
                    case "sleep": Application.SetSuspendState(PowerState.Suspend, force, false); break;
                    case "hibernate": Application.SetSuspendState(PowerState.Hibernate, force, false); break;
                    default: throw new ArgumentException("Unknown power action.");
                }

                return true;
            });

            Map("system/programs", args => InstalledPrograms());

            Map("system/events", args =>
            {
                using var log = new EventLog(args.Text("log", "Application"));
                var entries = new List<object>();
                int count = log.Entries.Count;

                for (int i = count - 1; i >= 0 && i >= count - args.Number("count", 50); i--)
                {
                    var entry = log.Entries[i];

                    entries.Add(new
                    {
                        time = entry.TimeGenerated.ToUniversalTime().ToString("o"),
                        level = entry.EntryType.ToString(),
                        source = entry.Source,
                        id = entry.InstanceId & 0xFFFF,
                        message = entry.Message,
                    });
                }

                return entries;
            });

            Map("wmi", args =>
            {
                string query = args.Text("query");

                if (query == null)
                {
                    string name = args.Require("class");
                    if (!Regex.IsMatch(name, @"\A\w+\z")) throw new ArgumentException("Invalid class name.");
                    query = "SELECT * FROM " + name;
                }

                using var searcher = new ManagementObjectSearcher(args.Text("namespace", @"root\cimv2"), query);
                using var results = searcher.Get();

                return results.Cast<ManagementObject>().Select(item => item.Properties.Cast<PropertyData>()
                    .ToDictionary(property => property.Name, property => property.Value is char letter ? letter.ToString() : property.Value)).ToArray();
            });

            Map("registry/values", args =>
            {
                using var key = OpenKey(args.Require("path"), writable: false) ?? throw new FileNotFoundException("Registry key not found.");

                return new
                {
                    values = key.GetValueNames().Select(name =>
                    {
                        object data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

                        return new { name, kind = key.GetValueKind(name).ToString(), data = data is byte[] bytes ? Helper.ToHex(bytes) : data };
                    }).ToArray(),
                    keys = key.GetSubKeyNames(),
                };
            });

            Map("registry/deletekey", args =>
            {
                string path = args.Require("path");
                int split = path.IndexOf('\\');

                if (split < 0 || split == path.Length - 1) throw new ArgumentException("A hive cannot be deleted.");

                using var root = RegistryKey.OpenBaseKey(Helper.ParseHive(path.Substring(0, split)), RegistryView.Default);

                if (args.Flag("recursive")) root.DeleteSubKeyTree(path.Substring(split + 1));
                else root.DeleteSubKey(path.Substring(split + 1));

                return true;
            });

            Map("service/startup", args =>
            {
                using var service = new ManagementObject("Win32_Service.Name='" + args.Require("name").Replace("\\", "\\\\").Replace("'", "\\'") + "'");
                uint code = (uint)service.InvokeMethod("ChangeStartMode", new object[] { args.Require("mode") });

                if (code != 0) throw new InvalidOperationException(code == 2 ? "Access is denied." : "The start mode could not be changed, code " + code);

                return true;
            });

            MapFirewall();
            MapTasks();
        }

        private static dynamic CreateComObject(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true));

        private static void MapFirewall()
        {
            Map("firewall/list", args =>
            {
                var rules = new List<object>();

                foreach (dynamic rule in CreateComObject("HNetCfg.FwPolicy2").Rules)
                {
                    rules.Add(new
                    {
                        name = (string)rule.Name,
                        direction = (int)rule.Direction == 1 ? "in" : "out",
                        action = (int)rule.Action == 1 ? "allow" : "block",
                        protocol = (int)rule.Protocol,
                        localPorts = (string)rule.LocalPorts,
                        remoteAddresses = (string)rule.RemoteAddresses,
                        program = (string)rule.ApplicationName,
                        enabled = (bool)rule.Enabled,
                    });
                }

                return rules;
            });

            Map("firewall/add", args =>
            {
                dynamic rule = CreateComObject("HNetCfg.FWRule");

                rule.Name = args.Require("name");
                rule.Direction = args.Text("direction", "in") == "out" ? 2 : 1;
                rule.Action = args.Text("action", "allow") == "block" ? 0 : 1;

                string protocol = args.Text("protocol", "any").ToLowerInvariant();
                if (protocol != "any") rule.Protocol = protocol == "udp" ? 17 : 6;

                if (args.Has("ports")) rule.LocalPorts = args.Text("ports");
                if (args.Has("remoteAddresses")) rule.RemoteAddresses = args.Text("remoteAddresses");
                if (args.Has("program")) rule.ApplicationName = args.FilePath("program");

                rule.Enabled = true;
                CreateComObject("HNetCfg.FwPolicy2").Rules.Add(rule);

                return true;
            });

            Map("firewall/remove", args =>
            {
                CreateComObject("HNetCfg.FwPolicy2").Rules.Remove(args.Require("name"));
                return true;
            });

            Map("firewall/enable", args =>
            {
                string name = args.Require("name");
                int changed = 0;

                foreach (dynamic rule in CreateComObject("HNetCfg.FwPolicy2").Rules)
                {
                    if (!string.Equals((string)rule.Name, name, StringComparison.OrdinalIgnoreCase)) continue;

                    rule.Enabled = args.Flag("enabled", true);
                    changed++;
                }

                return changed;
            });
        }

        private static void MapTasks()
        {
            Map("tasks/list", args =>
            {
                dynamic service = CreateComObject("Schedule.Service");
                service.Connect();

                var tasks = new List<object>();
                ListTasks(service.GetFolder("\\"), tasks);
                return tasks;
            });

            Map("tasks/run", args =>
            {
                dynamic service = CreateComObject("Schedule.Service");
                service.Connect();
                service.GetFolder("\\").GetTask(args.Require("path")).Run(null);
                return true;
            });

            Map("tasks/create", args =>
            {
                string command = "/create /f /tn " + Helper.QuoteArgument(args.Require("name"))
                    + " /tr " + Helper.QuoteArgument(args.Require("command"))
                    + " /sc " + Helper.QuoteArgument(args.Text("schedule", "ONLOGON"));

                if (args.Has("time")) command += " /st " + Helper.QuoteArgument(args.Text("time"));
                if (args.Has("every")) command += " /mo " + args.Number("every");

                RunTool("schtasks.exe", command);
                return true;
            });

            Map("tasks/delete", args =>
            {
                RunTool("schtasks.exe", "/delete /f /tn " + Helper.QuoteArgument(args.Require("name")));
                return true;
            });
        }

        private static void ListTasks(dynamic folder, List<object> tasks)
        {
            try
            {
                foreach (dynamic task in folder.GetTasks(1))
                {
                    tasks.Add(new
                    {
                        name = (string)task.Name,
                        path = (string)task.Path,
                        enabled = (bool)task.Enabled,
                        state = (int)task.State,
                        lastRun = ((DateTime)task.LastRunTime).ToUniversalTime().ToString("o"),
                        nextRun = ((DateTime)task.NextRunTime).ToUniversalTime().ToString("o"),
                    });
                }

                foreach (dynamic child in folder.GetFolders(0)) ListTasks(child, tasks);
            }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
        }

        private static void RunTool(string file, string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, file),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Helper.ConsoleEncoding,
            });

            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0) throw new InvalidOperationException(error.Trim());
        }

        private static object[] InstalledPrograms()
        {
            var programs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;

                foreach (string id in uninstall.GetSubKeyNames())
                {
                    using var key = uninstall.OpenSubKey(id);
                    if (key?.GetValue("DisplayName") is not string name || Equals(key.GetValue("SystemComponent"), 1)) continue;

                    programs[name] = new
                    {
                        name,
                        version = key.GetValue("DisplayVersion") as string,
                        publisher = key.GetValue("Publisher") as string,
                        location = key.GetValue("InstallLocation") as string,
                        uninstall = key.GetValue("UninstallString") as string,
                    };
                }
            }

            return programs.Values.ToArray();
        }

        private static RegistryKey OpenKey(string path, bool writable)
        {
            var parts = path.Split(['\\'], 2);
            var hive = RegistryKey.OpenBaseKey(Helper.ParseHive(parts[0]), RegistryView.Default);

            return parts.Length > 1 ? hive.OpenSubKey(parts[1], writable) : hive;
        }
    }
}
