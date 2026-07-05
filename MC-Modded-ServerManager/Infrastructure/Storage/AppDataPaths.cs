using System.IO;

namespace MC_Modded_ServerManager.Infrastructure.Storage;

public sealed class AppDataPaths
{
    public AppDataPaths()
    {
        LegacyRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ModdedMinecraftServerManager");
        Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ModdedMinecraftServerManager");
        Data = Path.Combine(Root, "data");
        Logs = Path.Combine(Root, "logs");
        Temp = Path.Combine(Root, "temp");
        Backups = Path.Combine(Root, "backups");
        Servers = Path.Combine(Root, "servers");
        JavaRuntimes = Path.Combine(Root, "java-runtimes");
        ManualDownloads = Path.Combine(Root, "manual-downloads");

        MigrateLegacyAppData();
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Temp);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(Servers);
        Directory.CreateDirectory(JavaRuntimes);
        Directory.CreateDirectory(ManualDownloads);
    }

    public string LegacyRoot { get; }
    public string Root { get; }
    public string Data { get; }
    public string Logs { get; }
    public string Temp { get; }
    public string Backups { get; }
    public string Servers { get; }
    public string JavaRuntimes { get; }
    public string ManualDownloads { get; }
    public string DatabaseFile => Path.Combine(Data, "manager.db");

    public string MigrateLegacyPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var fullPath = Path.GetFullPath(path);
        var legacyRoot = GetNormalizedRoot(LegacyRoot);
        if (!fullPath.StartsWith(legacyRoot, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var relative = Path.GetRelativePath(LegacyRoot, fullPath);
        return Path.GetFullPath(Path.Combine(Root, relative));
    }

    private void MigrateLegacyAppData()
    {
        if (File.Exists(DatabaseFile) ||
            !Directory.Exists(LegacyRoot) ||
            string.Equals(GetNormalizedRoot(LegacyRoot), GetNormalizedRoot(Root), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CopyDirectoryContents(Path.Combine(LegacyRoot, "data"), Data);
        CopyDirectoryContents(Path.Combine(LegacyRoot, "logs"), Logs);
        CopyDirectoryContents(Path.Combine(LegacyRoot, "backups"), Backups);
        CopyDirectoryContents(Path.Combine(LegacyRoot, "java-runtimes"), JavaRuntimes);
        CopyDirectoryContents(Path.Combine(LegacyRoot, "manual-downloads"), ManualDownloads);
    }

    private static void CopyDirectoryContents(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string GetNormalizedRoot(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
}
