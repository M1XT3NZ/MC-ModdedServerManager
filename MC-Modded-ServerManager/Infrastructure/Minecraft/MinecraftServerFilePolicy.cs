using System.IO;
using MC_Modded_ServerManager.Core.Options;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

public static class MinecraftServerFilePolicy
{
    public static bool IsWorldPath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        return ProtectedServerPaths.AlwaysProtectedDirectories.Any(directory =>
            normalized.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAdminFile(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath);
        return ProtectedServerPaths.AlwaysProtectedFiles.Any(file =>
            string.Equals(file, fileName, StringComparison.OrdinalIgnoreCase));
    }
}
