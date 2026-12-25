using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        [DllImport("ntdll")] private static extern int NtSuspendProcess(IntPtr process);
        [DllImport("ntdll")] private static extern int NtResumeProcess(IntPtr process);

        private static void MapProcesses()
        {
            Map("process/list", args =>
            {
                var titles = Process.GetProcesses().ToDictionary(process => process.Id, process => process.MainWindowTitle);

                using var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine, WorkingSetSize, KernelModeTime, UserModeTime, ThreadCount, Priority FROM Win32_Process");
                using var results = searcher.Get();

                return results.Cast<ManagementObject>().Select(process => new
                {
                    pid = Convert.ToInt32(process["ProcessId"]),
                    parent = Convert.ToInt32(process["ParentProcessId"]),
                    name = (string)process["Name"],
                    path = (string)process["ExecutablePath"],
                    commandLine = (string)process["CommandLine"],
                    memory = Convert.ToInt64(process["WorkingSetSize"]),
                    cpuSeconds = (Convert.ToUInt64(process["KernelModeTime"]) + Convert.ToUInt64(process["UserModeTime"])) / 10000000.0,
                    threads = Convert.ToInt32(process["ThreadCount"]),
                    priority = Convert.ToInt32(process["Priority"]),
                    title = titles.TryGetValue(Convert.ToInt32(process["ProcessId"]), out var title) ? title : string.Empty,
                }).ToArray();
            });

            Map("process/priority", args =>
            {
                using var process = Process.GetProcessById(args.Number("pid"));
                process.PriorityClass = (ProcessPriorityClass)Enum.Parse(typeof(ProcessPriorityClass), args.Require("level"), true);
                return process.PriorityClass.ToString();
            });

            Map("process/suspend", args => Freeze(args.Number("pid"), NtSuspendProcess));
            Map("process/resume", args => Freeze(args.Number("pid"), NtResumeProcess));

            Map("process/killtree", args =>
            {
                using var process = Process.GetProcessById(args.Number("pid"));
                return KillTree(process);
            });

            Map("process/modules", args =>
            {
                using var process = Process.GetProcessById(args.Number("pid"));
                return process.Modules.Cast<ProcessModule>().Select(module => new { name = module.ModuleName, path = module.FileName }).ToArray();
            });
        }

        private static object Freeze(int pid, Func<IntPtr, int> action)
        {
            using var process = Process.GetProcessById(pid);
            int status = action(process.Handle);

            if (status < 0) throw new Win32Exception($"The process could not be changed (0x{status:X8}).");

            return true;
        }

        internal static int KillTree(Process process)
        {
            int killed = 0;
            DateTime started = process.StartTime;

            using (var searcher = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE ParentProcessId = " + process.Id))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject result in results)
                {
                    try
                    {
                        using var child = Process.GetProcessById(Convert.ToInt32(result["ProcessId"]));

                        if (child.StartTime >= started) killed += KillTree(child);
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                }
            }

            try
            {
                process.Kill();
                killed++;
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) when (process.HasExited) { }

            return killed;
        }
    }
}
