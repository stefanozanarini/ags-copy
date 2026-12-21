using System.Runtime.InteropServices;

namespace AgsCopy.Core;

/// <summary>Free space where a folder is, as the account that copies sees it (quotas included).</summary>
public static class DiskSpace
{
    /// <summary>Below this a destination counts as full: no copy can be expected to fit.</summary>
    public const long FullBelow = 64L << 20;

    /// <summary>The free bytes for <paramref name="path"/>, or of the nearest folder above it that exists; null when it cannot be told.</summary>
    public static long? Free(string path)
    {
        for (var dir = path; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                if (!OperatingSystem.IsWindows()) return new DriveInfo(dir).AvailableFreeSpace;
                // GetDiskFreeSpaceEx answers for a \\server\share as well, where DriveInfo does not.
                return GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, out var available, out _, out _) ? (long)available : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong availableToCaller, out ulong total, out ulong totalFree);
}
