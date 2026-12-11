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

    private string MigrationInProgressMarker => Path.Combine(Root, ".legacy-migration-in-progress");
    private string MigrationCompleteMarker => Path.Combine(Root, ".legacy-migration-complete");

    /// <summary>
    /// Copies data from the old LocalAppData root. Resumable: files already present are skipped,
    /// failures are collected per folder, and the database is copied first so an
    /// interrupted run never leaves the app to create an empty one.
    /// Call this off the UI thread before any service opens the database.
    /// </summary>
    public IReadOnlyList<string> MigrateLegacyAppData()
    {
        var failures = new List<string>();
        if (File.Exists(MigrationCompleteMarker) ||
            !Directory.Exists(LegacyRoot) ||
            string.Equals(GetNormalizedRoot(LegacyRoot), GetNormalizedRoot(Root), StringComparison.OrdinalIgnoreCase))
        {
            return failures;
        }

        // A database without an in-progress marker means this install never needed (or already finished) migration.
        if (File.Exists(DatabaseFile) && !File.Exists(MigrationInProgressMarker))
        {
            TryWriteMarker(MigrationCompleteMarker, failures);
            return failures;
        }

        TryWriteMarker(MigrationInProgressMarker, failures);

        // Logs are skipped: the new log file is already open, and old logs are not needed.
        var folders = new (string Name, string Destination)[]
        {
            ("data", Data),
            ("backups", Backups),
            ("java-runtimes", JavaRuntimes),
            ("manual-downloads", ManualDownloads)
        };

        foreach (var (name, destination) in folders)
        {
            CopyDirectoryContents(Path.Combine(LegacyRoot, name), destination, failures);
        }

        if (failures.Count == 0)
        {
            TryWriteMarker(MigrationCompleteMarker, failures);
            try
            {
                File.Delete(MigrationInProgressMarker);
            }
            catch (Exception ex)
            {
                failures.Add($"{MigrationInProgressMarker}: {ex.Message}");
            }
        }

        return failures;
    }

    private static void CopyDirectoryContents(string source, string destination, List<string> failures)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var target = Path.Combine(destination, relative);
                try
                {
                    if (File.Exists(target))
                    {
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add($"{file}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add($"{source}: {ex.Message}");
        }
    }

    private static void TryWriteMarker(string path, List<string> failures)
    {
        try
        {
            File.WriteAllText(path, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add($"{path}: {ex.Message}");
        }
    }

    private static string GetNormalizedRoot(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
}
