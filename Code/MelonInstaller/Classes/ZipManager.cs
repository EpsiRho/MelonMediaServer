using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

namespace MelonInstaller.Classes
{
    public static class ZipManager
    {
        public static Task ExtractZip(string zipPath, string extractPath, IProgress<double> progress)
        {
            return Task.Run(() =>
            {
                if (OperatingSystem.IsWindows())
                {
                    ZipFile.ExtractToDirectory(zipPath, extractPath, overwriteFiles: true);
                    progress.Report(1);
                }
                else ExtractReplacing(zipPath, extractPath, progress);
            });
        }

        /// <summary>
        /// Linux and macOS: each file is written under a temporary name, made executable if it's a program, then
        /// renamed over the old one. Writing into the old file instead fails while it's running on Linux ("Text file
        /// busy") and gets the process killed on macOS, which is exactly what happens on update, when the server
        /// starts Installer/MelonInstaller and it extracts over itself. After a rename the running program keeps its
        /// old copy and the next launch gets the new one, and a program is never left half-written or not executable.
        /// </summary>
        [UnsupportedOSPlatform("windows")]
        private static void ExtractReplacing(string zipPath, string extractPath, IProgress<double> progress)
        {
            var root = Path.GetFullPath(extractPath);
            var inside = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = zip.Entries;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var path = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!path.StartsWith(inside, StringComparison.Ordinal))
                    throw new IOException($"The archive has a file outside the install folder: {entry.FullName}");

                if (entry.FullName.EndsWith('/')) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temp = path + ".melon-new";
                    try
                    {
                        // Keeps the permissions the zip recorded, if any.
                        entry.ExtractToFile(temp, overwrite: true);
                        if (IsNativeProgram(temp)) MarkExecutable(temp);
                        File.Move(temp, path, overwrite: true);
                    }
                    catch
                    {
                        File.Delete(temp);
                        throw;
                    }
                }
                progress.Report((i + 1d) / entries.Count);
            }
        }

        /// <summary>
        /// Zips made on Windows or with Compress-Archive don't record Unix permissions, so the server, CLI and
        /// installer would extract as plain data and refuse to start. Execute goes to whoever can read the file,
        /// like chmod a+X.
        /// </summary>
        [UnsupportedOSPlatform("windows")]
        private static void MarkExecutable(string path)
        {
            var mode = File.GetUnixFileMode(path);
            if (mode.HasFlag(UnixFileMode.UserRead)) mode |= UnixFileMode.UserExecute;
            if (mode.HasFlag(UnixFileMode.GroupRead)) mode |= UnixFileMode.GroupExecute;
            if (mode.HasFlag(UnixFileMode.OtherRead)) mode |= UnixFileMode.OtherExecute;
            File.SetUnixFileMode(path, mode);
        }

        /// <summary>
        /// True for ELF (Linux) and Mach-O thin or universal (macOS) binaries, and for #! scripts. Checking the header
        /// rather than a list of names covers anything added to the bundle later.
        /// </summary>
        private static bool IsNativeProgram(string path)
        {
            Span<byte> head = stackalloc byte[4];
            using (var file = File.OpenRead(path))
                if (file.ReadAtLeast(head, 4, throwOnEndOfStream: false) < 4) return false;

            if (head[0] == (byte)'#' && head[1] == (byte)'!') return true;
            return BitConverter.ToUInt32(head) switch
            {
                0x464C457F => true,               // ELF: 7F 'E' 'L' 'F'
                0xFEEDFACF or 0xCFFAEDFE => true, // Mach-O 64-bit, either byte order
                0xFEEDFACE or 0xCEFAEDFE => true, // Mach-O 32-bit, either byte order
                0xCAFEBABE or 0xBEBAFECA => true, // universal (fat) Mach-O
                _ => false,
            };
        }

        public static async Task CreateZip(string zipPath, string buildFolderPath, IProgress<double> progress)
        {
            string[] allFilesToZip = Directory.GetFiles(buildFolderPath, "*.*", System.IO.SearchOption.AllDirectories);

            // Progress vars
            double size = allFilesToZip.Length;
            double finished = 0;


            // Create the zip file by file
            using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                // Go over all files and zip them.
                foreach (var file in allFilesToZip)
                {
                    // Forward slashes so the archive extracts correctly on Linux and macOS too.
                    string fileRelativePath = Path.GetRelativePath(buildFolderPath, file).Replace('\\', '/');

                    zip.CreateEntryFromFile(file, fileRelativePath);
                    finished++;
                    progress.Report(finished / size);
                }
            }
        }
    }
}
