using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        private static void MapFiles()
        {
            Map("files/stat", args => Describe(args.FilePath("path")));

            Map("files/entries", args => Walk(args.FilePath("path"), args.Text("pattern", "*"), args.Flag("recursive"))
                .Take(args.Number("limit", 10000))
                .Select(Describe)
                .ToArray());

            Map("files/mkdir", args => Directory.CreateDirectory(args.FilePath("path")).FullName);

            Map("files/copy", args =>
            {
                Copy(args.FilePath("source"), args.FilePath("destination"), args.Flag("overwrite"));
                return true;
            });

            Map("files/zip", args =>
            {
                string source = args.FilePath("source");
                string destination = args.FilePath("destination");

                if (Directory.Exists(source)) ZipFile.CreateFromDirectory(source, destination);
                else
                {
                    using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
                    archive.CreateEntryFromFile(source, Path.GetFileName(source));
                }

                return true;
            });

            Map("files/extract", args =>
            {
                using var source = File.OpenRead(args.FilePath("source"));
                Helper.UnzipFromMemory(source, args.FilePath("destination"), args.Flag("overwrite"));
                return true;
            });

            Map("files/hash", args =>
            {
                using var algorithm = HashAlgorithm.Create(args.Text("algorithm", "SHA256").ToUpperInvariant())
                    ?? throw new ArgumentException("Unknown hash algorithm.");
                using var source = File.OpenRead(args.FilePath("path"));

                return Helper.ToHex(algorithm.ComputeHash(source)).ToLowerInvariant();
            });

            Map("files/attributes", args =>
            {
                File.SetAttributes(args.FilePath("path"), (FileAttributes)Enum.Parse(typeof(FileAttributes), args.Require("attributes"), true));
                return true;
            });

            Map("files/drives", args => DriveInfo.GetDrives().Where(drive => drive.IsReady).Select(drive => new
            {
                name = drive.Name,
                label = drive.VolumeLabel,
                type = drive.DriveType.ToString(),
                format = drive.DriveFormat,
                size = drive.TotalSize,
                free = drive.AvailableFreeSpace,
            }).ToArray());
        }

        private static object Describe(string path)
        {
            bool directory = Directory.Exists(path);
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);

            if (!info.Exists) throw new FileNotFoundException("Path not found", path);

            return new
            {
                name = info.Name,
                path = info.FullName,
                directory,
                size = info is FileInfo file ? file.Length : (long?)null,
                created = info.CreationTimeUtc.ToString("o"),
                modified = info.LastWriteTimeUtc.ToString("o"),
                accessed = info.LastAccessTimeUtc.ToString("o"),
                attributes = info.Attributes.ToString(),
            };
        }

        private static IEnumerable<string> Walk(string root, string pattern, bool recursive)
        {
            var pending = new Queue<string>();
            pending.Enqueue(root);

            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                string[] found;

                try
                {
                    found = Directory.GetFileSystemEntries(current, pattern);

                    if (recursive)
                    {
                        foreach (string directory in Directory.GetDirectories(current))
                        {
                            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0) pending.Enqueue(directory);
                        }
                    }
                }
                catch (UnauthorizedAccessException) when (current != root) { continue; }

                foreach (string path in found) yield return path;
            }
        }

        private static void Copy(string source, string destination, bool overwrite)
        {
            if (!Directory.Exists(source))
            {
                File.Copy(source, destination, overwrite);
                return;
            }

            string from = Path.GetFullPath(source).TrimEnd('\\') + "\\";

            if ((Path.GetFullPath(destination).TrimEnd('\\') + "\\").StartsWith(from, StringComparison.OrdinalIgnoreCase))
                throw new IOException("A folder cannot be copied inside itself.");

            Directory.CreateDirectory(destination);

            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite);

            foreach (string directory in Directory.GetDirectories(source))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                    Copy(directory, Path.Combine(destination, Path.GetFileName(directory)), overwrite);
            }
        }
    }
}
