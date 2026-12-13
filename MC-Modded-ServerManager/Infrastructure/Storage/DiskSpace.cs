using System.IO;
using System.Runtime.InteropServices;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Storage;

/// <summary>Free-space checks before work that writes a lot (backups, modpack updates).</summary>
public static class DiskSpace
{
    public static readonly long Gigabyte = 1024L * 1024 * 1024;

    /// <summary>Free bytes for the folder (local drive or network share), or null if it cannot be read.</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            // The folder may not exist yet; walk up to the nearest one that does.
            var directory = Path.GetFullPath(path);
            while (!Directory.Exists(directory))
            {
                var parent = Path.GetDirectoryName(directory);
                if (parent is null)
                {
                    return null;
                }

                directory = parent;
            }

            // Unlike DriveInfo, this also works for \\server\share paths.
            return GetDiskFreeSpaceEx(directory, out var available, out _, out _) ? (long)available : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Fails with a readable message when the folder's drive has less than <paramref name="requiredBytes"/> free.</summary>
    public static OperationResult Require(string path, long requiredBytes, string purpose)
    {
        var free = FreeBytes(path);
        if (free is null || free >= requiredBytes)
        {
            return OperationResult.Ok();
        }

        return OperationResult.Fail(
            $"Not enough disk space for {purpose}: {DriveName(path)} has {Format(free.Value)} free, about {Format(requiredBytes)} is needed.");
    }

    public static string Format(long bytes) => bytes >= Gigabyte
        ? $"{bytes / (double)Gigabyte:0.#} GB"
        : $"{bytes / 1024d / 1024d:0} MB";

    private static string DriveName(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root ? root : path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
}
