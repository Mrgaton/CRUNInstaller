
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace CRUNInstaller.Web
{
    internal sealed class WebWorkspace
    {
        private static readonly Regex reservedName = new Regex(@"^(CON|CONIN\$|CONOUT\$|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?: *\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private readonly string root;
        private readonly List<string> rootChain = new List<string>();
        public string Name => Path.GetFileName(root);

        public WebWorkspace(string directory)
        {
            root = Path.GetFullPath(directory).TrimEnd('\\');
            string drive = Path.GetPathRoot(root);

            if (drive.Length != 3 || drive[1] != ':' || root.Length < 3 || new DriveInfo(drive).DriveType == DriveType.Network)
                throw new WebApiException(400, "invalid_workspace", "Choose a folder on a local drive.");

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string systemPath in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.Combine(profile, ".ssh"),
            })
            {
                if (!string.IsNullOrEmpty(systemPath) && (Within(root, systemPath) || Within(systemPath, root)))
                    throw new WebApiException(403, "protected_workspace", "Choose a project or documents folder outside system and application data.");
            }

            string current = drive;
            foreach (string segment in root.Substring(drive.Length).Split('\\'))
            {
                current = Path.Combine(current, segment);
                CheckAttributes(current);
                rootChain.Add(current);
            }

            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The workspace is unavailable.");
        }

        public string Resolve(string relative, bool allowRoot = false)
        {
            if (string.IsNullOrEmpty(relative))
            {
                if (allowRoot)
                {
                    CheckRoot();
                    return root;
                }

                throw new WebApiException(400, "invalid_path", "A relative path is required.");
            }

            if (relative.Length > 1024 || Path.IsPathRooted(relative))
                throw new WebApiException(400, "invalid_path", "Use a relative path inside the workspace.");

            string current = root;
            CheckRoot();
            foreach (string segment in relative.Split('/', '\\'))
            {
                if (segment.Length == 0 || segment.EndsWith(".") || segment.EndsWith(" ")
                    || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || reservedName.IsMatch(segment))
                    throw new WebApiException(400, "invalid_path", "The path contains an unsupported name.");

                current = Path.Combine(current, segment);
                CheckAttributes(current);
            }

            return current;
        }

        public object List(string relative, int offset)
        {
            var selected = new List<object>();
            int index = 0;
            foreach (string path in Directory.EnumerateFileSystemEntries(Resolve(relative, allowRoot: true)))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (index++ < offset) continue;
                if (selected.Count == 200) return new { entries = selected, nextOffset = (int?)(offset + selected.Count) };

                selected.Add(Describe(path, attributes));
            }

            return new { entries = selected, nextOffset = (int?)null };
        }

        public object Stat(string relative)
        {
            string path = Resolve(relative, allowRoot: true);
            return Describe(path, File.GetAttributes(path));
        }

        public void CreateDirectory(string relative) => Directory.CreateDirectory(Resolve(relative));

        public void Move(string source, string destination)
        {
            string from = Resolve(source);
            string to = Resolve(destination);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }

        private static object Describe(string path, FileAttributes attributes)
        {
            bool directory = (attributes & FileAttributes.Directory) != 0;
            var info = new FileInfo(path);
            return new
            {
                name = Path.GetFileName(path),
                directory,
                size = directory ? (long?)null : info.Length,
                modifiedAt = File.GetLastWriteTimeUtc(path).ToString("o"),
            };
        }

        private static bool Within(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        private void CheckRoot()
        {
            foreach (string path in rootChain) CheckAttributes(path);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The workspace is unavailable.");
        }

        private static void CheckAttributes(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new WebApiException(403, "linked_path", "Linked folders and files are outside this workspace permission.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal sealed class WebApiException : Exception
    {
        public int Status { get; }
        public string Code { get; }

        public WebApiException(int status, string code, string message) : base(message)
        {
            Status = status;
            Code = code;
        }
    }
}
