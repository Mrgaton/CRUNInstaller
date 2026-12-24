using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CRUNInstaller
{
    internal static class Helper
    {
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Auto)] private static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);

        public static bool RemoveFilesOnBoot = true;

        public static void RemoveOnBoot(string filePath)
        {
            if (RemoveFilesOnBoot) MoveFileEx(filePath, null, 0x4);
        }

        public static bool IsLink(string data) => data != null && !string.IsNullOrEmpty(data) && data.TrimStart('!').StartsWith("http", StringComparison.InvariantCultureIgnoreCase) && data.Contains("://");

        public static string QuoteArgument(string value) => "\"" + Regex.Replace(Regex.Replace(value, @"(\\*)""", @"$1$1\"""), @"(\\+)$", "$1$1") + "\"";

        public static bool PathsEquals(string path1, string path2) => StringComparer.InvariantCultureIgnoreCase.Equals(Path.GetFullPath(path1), Path.GetFullPath(path2));

        public static bool OnInstallPath => PathsEquals(Program.currentAssembly.Location, Program.installPath);

        public static string GetHeaderValue(WebHeaderCollection headers, string headerName)
        {
            foreach (string key in headers.AllKeys)
            {
                if (string.Equals(key, headerName, StringComparison.OrdinalIgnoreCase)) return headers[key];
            }

            return null;
        }

        public static char fileNameCharSeparator = '^';

        public static void DownloadZip(string zipFileUrl)
        {
            if (string.IsNullOrWhiteSpace(zipFileUrl))
                throw new ArgumentException("A ZIP URL is required.");

            string tempFilesPath = Directory.GetCurrentDirectory();

            string download = zipFileUrl.TrimStart('!');
            string[] urlSplited = download.Split([fileNameCharSeparator], 2);
            string cacheName = download.Hash();
            string folder = urlSplited.Length > 1 ? urlSplited[1] : cacheName;

            string combinedFolder = Path.Combine(tempFilesPath, folder);
            string hashFileName = Path.Combine(combinedFolder, cacheName + ".db");

            if (zipFileUrl[0] == '!' || !File.Exists(hashFileName))
            {
                File.Delete(hashFileName);
                using (var stream = Program.client.GetStreamAsync(urlSplited[0]).GetAwaiter().GetResult())
                    UnzipFromMemory(stream, combinedFolder);

                File.WriteAllBytes(hashFileName, []);
                File.SetAttributes(hashFileName, FileAttributes.System | FileAttributes.Hidden);

                RemoveOnBoot(hashFileName);
                if (!string.IsNullOrEmpty(folder)) RemoveOnBoot(combinedFolder);
            }

            Directory.SetCurrentDirectory(combinedFolder);
        }

        public static void DownloadFiles(string[] filesUris)
        {
            string tempFilesPath = Directory.GetCurrentDirectory();

            foreach (var file in filesUris)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;

                var splited = file.Split([fileNameCharSeparator], 2);

                string url = splited[0];
                string fileName = splited.Length > 1 && splited[1].Length > 0
                    ? splited[1]
                    : Path.GetFileName(new Uri(url.TrimStart('!')).AbsolutePath);
                string path = Path.Combine(tempFilesPath, fileName);

                if (file[0] != '!' && File.Exists(path)) continue;

                using (Stream stream = Program.client.GetStreamAsync(url.TrimStart('!')).GetAwaiter().GetResult())
                    WriteFileAsync(path, stream).GetAwaiter().GetResult();
            }
        }

        public static string DownloadFile(string url, string ext = null)
        {
            string tempFilesPath = Directory.GetCurrentDirectory();

            var parts = url.Split([fileNameCharSeparator], 2);
            bool refresh = parts[0][0] == '!';
            url = parts[0].TrimStart('!');
            string fileName = parts.Length > 1 ? parts[1] : null;
            ext ??= Path.GetExtension(new Uri(url).AbsolutePath);

            string filePath = fileName != null ? Path.Combine(tempFilesPath, fileName.Replace('/', '\\')) : Path.Combine(tempFilesPath, (url.Split('?')[0] + ext).Hash()) + (string.IsNullOrEmpty(ext) ? ".exe" : ext);

            if (refresh || !File.Exists(filePath))
            {
                using (var stream = Program.client.GetStreamAsync(url).GetAwaiter().GetResult())
                    WriteFileAsync(filePath, stream).GetAwaiter().GetResult();

                RemoveOnBoot(filePath);
            }

            return filePath;
        }

        public static async Task WriteFileAsync(string path, Stream source, bool overwrite = true)
        {
            path = Path.GetFullPath(path);
            string tempPath = Path.Combine(Path.GetDirectoryName(path), Path.GetRandomFileName());
            var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

            try
            {
                using (file)
                    await source.CopyToAsync(file).ConfigureAwait(false);

                if (overwrite && File.Exists(path)) File.Replace(tempPath, path, null);
                else File.Move(tempPath, path);
            }
            finally
            {
                File.Delete(tempPath);
            }
        }

        //private static char GetHexLoweredValue(int i) => (i < 10) ? ((char)(i + 48)) : ((char)(i - 10 + 97));
        private static char GetHexValue(int i) => (i < 10) ? ((char)(i + 48)) : ((char)(i - 10 + 65));

        public static string Hash(this string str)
        {
            using (var hash = SHA384.Create())
                return Base64Url.ToBase64Url(hash.ComputeHash(Encoding.UTF8.GetBytes(str)));
        }

        public static string ToHex(byte[] value)
        {
            char[] array = new char[value.Length * 2];

            int i, di = 0;

            for (i = 0; i < array.Length; i += 2)
            {
                byte b = value[di++];

                array[i] = GetHexValue(b / 16);
                array[i + 1] = GetHexValue(b % 16);
            }

            return new string(array);
        }

        /*public static int GetHexVal(int val) => val - (val < 58 ? 48 : (val < 97 ? 55 : 87));
        public static int GetUpperedHexVal(int val) => val - (val < 58 ? 48 : 55);
        public static int GetLoweredHexVal(int val) => val - (val < 58 ? 48 : 87);
        public static byte[] FromHex(string hex)
        {
            if (hex.Length % 2 == 1) throw new Exception("The binary key cannot have an odd number of digits");

            byte[] arr = new byte[hex.Length >> 1];

            for (int i = 0; i < hex.Length >> 1; ++i)
            {
                arr[i] = (byte)((GetHexVal(hex[i << 1]) << 4) + (GetHexVal(hex[(i << 1) + 1])));
            }

            return arr;
        }*/

        public static void UnzipFromMemory(Stream zipStream, string outputPath, bool overwrite = true)
        {
            string root = Directory.CreateDirectory(outputPath).FullName.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

            using (var archive = new ZipArchive(zipStream))
            {
                foreach (var entry in archive.Entries)
                {
                    string entryName = entry.FullName.Replace('/', '\\');
                    string entryPath = Path.GetFullPath(Path.Combine(root, entryName));

                    if (Path.IsPathRooted(entryName) || !entryPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("ZIP entry is outside the destination directory.");

                    bool directory = entryName.EndsWith("\\", StringComparison.Ordinal);
                    string path = root;

                    foreach (string part in entryName.TrimEnd('\\').Split('\\'))
                    {
                        if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
                            || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                            throw new InvalidDataException("Invalid ZIP entry name.");

                        path = Path.Combine(path, part);
                        if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException("ZIP entries cannot follow reparse points.");
                    }

                    if (directory) Directory.CreateDirectory(entryPath);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(entryPath));
                        using (var source = entry.Open())
                            WriteFileAsync(entryPath, source, overwrite).GetAwaiter().GetResult();
                    }
                }
            }
        }
        public static void KillClonedInstances(string executablePath = null, bool keepWebHost = false)
        {
            executablePath ??= Program.currentAssembly.Location;
            using var currentProcess = Process.GetCurrentProcess();

            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
            {
                using (p)
                {
                    if (p.Id == currentProcess.Id) continue;

                    string path;
                    try { path = p.MainModule.FileName; }
                    catch (Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }

                    if (!PathsEquals(path, executablePath)) continue;
                    if (keepWebHost && Web.WebHost.IsHostProcess(p.Id)) continue;

                    try { p.Kill(); }
                    catch (InvalidOperationException) when (p.HasExited) { }
                    catch (Win32Exception) when (p.HasExited) { }

                    if (!p.WaitForExit(5000)) throw new TimeoutException("Could not stop the running CRUN process.");
                }
            }
        }
        public static string GetTempFilePath(string path, string ext)
        {
            string tarjetFilePath = null;
            while (tarjetFilePath == null || File.Exists(tarjetFilePath)) tarjetFilePath = Path.Combine(path, Path.GetRandomFileName() + ext);
            return tarjetFilePath;
        }

        public static bool IsAdministrator()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static void EnsureElevated(bool wait = false)
        {
            if (IsAdministrator())
                return;
            
            var processStartInfo = new ProcessStartInfo
            {
                FileName = Process.GetCurrentProcess().MainModule.FileName,
                Arguments = string.Join(" ", Environment.GetCommandLineArgs().Skip(1)),
                Verb = "runas",
                UseShellExecute = true
            };

            using var process = Process.Start(processStartInfo);

            if (wait) process.WaitForExit();
            Environment.Exit(wait ? process.ExitCode : 0);
        }
        public static RegistryHive ParseHive(string hive)
        {
            switch (hive.Replace("_", "").ToUpper())
            {
                case "HKLM":
                case "HKEYLOCALMACHINE":
                    return RegistryHive.LocalMachine;
                case "HKCU":
                case "HKEYCURRENTUSER":
                    return RegistryHive.CurrentUser;
                case "HKCR":
                case "HKEYCLASSESROOT":
                    return RegistryHive.ClassesRoot;
                case "HKU":
                case "HKEYUSERS":
                    return RegistryHive.Users;
                case "HKCC":
                case "HKEYCURRENTCONFIG":
                    return RegistryHive.CurrentConfig;
                default:
                    throw new ArgumentException($"Unknown hive: {hive}");
            }
        }
        public static class Base64Url
        {
            public static string ToBase64Url(byte[] data) => Convert.ToBase64String(data).Trim('=').Replace('+', '-').Replace('/', '_');

            public static byte[] FromBase64Url(string data) => Convert.FromBase64String(data.Replace('_', '/').Replace('-', '+').PadRight(data.Length + (4 - data.Length % 4) % 4, '='));
        }
    }
}
