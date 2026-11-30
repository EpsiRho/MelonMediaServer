using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Melon.LocalClasses;

/// <summary>
/// Where files sit on disk, so the scanner can read a hard drive front to back instead of jumping around it.
/// </summary>
/// <remarks>
/// A hard drive's cost is the seek: reading albums in folder order sends the head all over the platter, and 15 reads
/// at once make it worse. Sorting by each file's first physical block (NTFS/ReFS cluster from
/// <c>FSCTL_GET_RETRIEVAL_POINTERS</c>, Linux block from <c>FIEMAP</c>) turns that into one sweep, and a few reads in
/// flight let the drive's own queue merge neighbours. SSDs don't seek, so they keep folder order and more reads at once.
/// Everything here is best effort: anything that can't be asked (network shares, macOS, odd file systems) falls back
/// to folder order.
/// </remarks>
public static class DiskLayout
{
    public enum Media { Unknown, Ssd, Hdd, Network }

    /// <summary>One physical disk's share of a scan: its files in the order to read them, and how many at once.</summary>
    public sealed record Queue(string Disk, Media Media, List<string> Files, int Parallelism, bool PhysicalOrder);

    /// <summary>Reads in flight per hard drive. Enough for the drive to reorder neighbours, few enough not to seek.</summary>
    public static int HddParallelism { get; set; } = 8;
    public static int SsdParallelism { get; set; } = 16;
    public static int OtherParallelism { get; set; } = 8;

    /// <summary>
    /// Splits files by the disk they live on and orders each disk's list for reading. Different disks are read at the
    /// same time; files on one hard drive are read in physical order.
    /// </summary>
    public static List<Queue> Plan(IReadOnlyList<string> files)
    {
        // One volume lookup per folder, not per file.
        var volumeOfDir = new ConcurrentDictionary<string, (string Disk, Media Media)>(StringComparer.OrdinalIgnoreCase);
        var byDisk = new Dictionary<string, (Media Media, List<string> Files)>();
        foreach (var file in files)
        {
            var dir = Path.GetDirectoryName(file) ?? "";
            var info = volumeOfDir.GetOrAdd(dir, d => Describe(d));
            if (!byDisk.TryGetValue(info.Disk, out var entry)) byDisk[info.Disk] = entry = (info.Media, new List<string>());
            entry.Files.Add(file);
        }

        var queues = new List<Queue>();
        foreach (var (disk, (media, list)) in byDisk)
        {
            bool sort = media is Media.Hdd or Media.Unknown;
            var ordered = list;
            bool physical = false;
            if (sort)
            {
                var keys = new ulong[list.Count];
                // Asking for the layout only touches file system metadata (the MFT / inode), which the read needs anyway.
                Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => keys[i] = PhysicalOffset(list[i]) ?? ulong.MaxValue);
                physical = keys.Any(k => k != ulong.MaxValue);
                if (physical)
                {
                    // Files the file system wouldn't place keep their folder order, at the end.
                    var idx = Enumerable.Range(0, list.Count).ToArray();
                    Array.Sort(keys, idx);
                    ordered = idx.Select(i => list[i]).ToList();
                }
            }
            int parallel = media switch
            {
                Media.Hdd => HddParallelism,
                Media.Ssd => SsdParallelism,
                _ => physical ? HddParallelism : OtherParallelism,
            };
            queues.Add(new Queue(disk, media, ordered, Math.Max(1, parallel), physical));
        }
        return queues;
    }

    /// <summary>The disk a folder is on, and what kind it is.</summary>
    public static (string Disk, Media Media) Describe(string directory)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows.Describe(directory);
            if (OperatingSystem.IsLinux()) return Linux.Describe(directory);
        }
        catch (Exception) { }
        return (Path.GetPathRoot(directory) ?? "", Media.Unknown);
    }

    /// <summary>Byte (Linux) or cluster (Windows) where the file's data starts, or null when the file system won't say.</summary>
    public static ulong? PhysicalOffset(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows.FirstCluster(path);
            if (OperatingSystem.IsLinux()) return Linux.FirstBlock(path);
        }
        catch (Exception) { }
        return null;
    }

    private static class Windows
    {
        private const uint FSCTL_GET_RETRIEVAL_POINTERS = 0x00090073;
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
        private const int ERROR_MORE_DATA = 234;
        private const uint DRIVE_REMOTE = 4;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool DeviceIoControl(SafeFileHandle device, uint code, void* inBuffer, int inSize,
                                                          void* outBuffer, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumePathNameW(string fileName, char[] volumePath, int length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, char[] volumeName, int length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);

        public static unsafe ulong? FirstCluster(string path)
        {
            // FILE_READ_ATTRIBUTES only: opening for read makes antivirus scan the file on open, which cost more than the
            // read we are trying to speed up. Share read/write/delete, OPEN_EXISTING.
            using var handle = CreateFileW(path.Length >= 260 && !path.StartsWith(@"\\?\") ? @"\\?\" + Path.GetFullPath(path) : path,
                                           0x80, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            long startingVcn = 0;
            // RETRIEVAL_POINTERS_BUFFER: ExtentCount (4) + pad (4) + StartingVcn (8) + first extent { NextVcn (8), Lcn (8) }
            byte* output = stackalloc byte[32];
            if (!DeviceIoControl(handle, FSCTL_GET_RETRIEVAL_POINTERS, &startingVcn, sizeof(long), output, 32, out _, IntPtr.Zero)
                && Marshal.GetLastWin32Error() != ERROR_MORE_DATA)
                return null; // small files living inside the MFT, compressed or network files
            if (*(uint*)output == 0) return null;
            long lcn = *(long*)(output + 24);
            return lcn < 0 ? null : (ulong)lcn;
        }

        public static unsafe (string, Media) Describe(string directory)
        {
            var root = new char[1024];
            if (!GetVolumePathNameW(directory, root, root.Length)) return (Path.GetPathRoot(directory) ?? "", Media.Unknown);
            var mount = new string(root).TrimEnd('\0');
            if (mount.StartsWith(@"\\") && !mount.StartsWith(@"\\?\") || GetDriveTypeW(mount) == DRIVE_REMOTE) return (mount, Media.Network);

            var volume = new char[256];
            string device = GetVolumeNameForVolumeMountPointW(mount, volume, volume.Length)
                ? new string(volume).TrimEnd('\0').TrimEnd('\\') // \\?\Volume{guid}
                : @"\\.\" + mount.TrimEnd('\\');
            // No access rights needed for these two queries, so no admin either.
            using var handle = CreateFileW(device, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid) return (mount, Media.Unknown);

            string disk = mount;
            // STORAGE_DEVICE_NUMBER: DeviceType, DeviceNumber, PartitionNumber. Two volumes on one drive share a queue.
            uint* number = stackalloc uint[3];
            if (DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, number, 12, out _, IntPtr.Zero))
                disk = $"disk{number[1]}";

            // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceSeekPenaltyProperty (7), QueryType = 0 }
            uint* query = stackalloc uint[3];
            query[0] = 7; query[1] = 0; query[2] = 0;
            // DEVICE_SEEK_PENALTY_DESCRIPTOR { Version, Size, IncursSeekPenalty }
            byte* answer = stackalloc byte[12];
            if (!DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, answer, 12, out int got, IntPtr.Zero) || got < 9)
                return (disk, Media.Unknown);
            return (disk, answer[8] != 0 ? Media.Hdd : Media.Ssd);
        }
    }

    private static class Linux
    {
        private const ulong FS_IOC_FIEMAP = 0xC020660B;

        [DllImport("libc", SetLastError = true)]
        private static extern unsafe int ioctl(int fd, ulong request, void* arg);

        public static unsafe ulong? FirstBlock(string path)
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // struct fiemap (32 bytes) + one struct fiemap_extent (56 bytes)
            byte* buffer = stackalloc byte[88];
            new Span<byte>(buffer, 88).Clear();
            *(ulong*)(buffer + 8) = ulong.MaxValue; // fm_length: the whole file
            *(uint*)(buffer + 24) = 1;              // fm_extent_count
            if (ioctl((int)handle.DangerousGetHandle(), FS_IOC_FIEMAP, buffer) != 0) return null;
            if (*(uint*)(buffer + 20) == 0) return null; // fm_mapped_extents
            return *(ulong*)(buffer + 32 + 8);          // fe_physical
        }

        public static (string, Media) Describe(string directory)
        {
            var full = Path.GetFullPath(directory);
            // Longest mount point that contains the folder; field 3 of mountinfo is the device's major:minor.
            string? best = null, device = null, fsType = null;
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var parts = line.Split(' ');
                if (parts.Length < 10) continue;
                var mountPoint = parts[4].Replace("\\040", " ");
                bool contains = full == mountPoint || full.StartsWith(mountPoint.TrimEnd('/') + "/");
                if (!contains || (best != null && mountPoint.Length < best.Length)) continue;
                int dash = Array.IndexOf(parts, "-");
                best = mountPoint; device = parts[2]; fsType = dash > 0 && dash + 1 < parts.Length ? parts[dash + 1] : null;
            }
            if (device == null) return ("/", Media.Unknown);
            if (fsType is "nfs" or "nfs4" or "cifs" or "smb3" or "sshfs" or "fuse.sshfs" or "9p") return (best!, Media.Network);

            // /sys/dev/block/8:1 links to .../sda/sda1. A partition has no queue/ of its own; its disk, one level up, does.
            // (.NET folds ".." without following links, so resolve the link first.)
            var link = new DirectoryInfo($"/sys/dev/block/{device}");
            var node = link.ResolveLinkTarget(true)?.FullName ?? link.FullName;
            foreach (var disk in new[] { node, Path.GetDirectoryName(node) })
            {
                var rotational = disk == null ? null : Path.Combine(disk, "queue", "rotational");
                if (rotational == null || !File.Exists(rotational)) continue;
                return (Path.GetFileName(disk)!, File.ReadAllText(rotational).Trim() == "1" ? Media.Hdd : Media.Ssd);
            }
            return (device, Media.Unknown); // btrfs, zfs, overlay and friends report no single disk
        }
    }
}
