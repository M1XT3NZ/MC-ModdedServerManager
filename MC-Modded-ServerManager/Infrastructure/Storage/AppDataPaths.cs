using System.IO;

namespace MC_Modded_ServerManager.Infrastructure.Storage;

public sealed class AppDataPaths
{
    /// <summary>%APPDATA%\ModdedMinecraftServerManager: everything the manager stores lives under here.</summary>
    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ModdedMinecraftServerManager");

    public AppDataPaths()
    {
        LegacyRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ModdedMinecraftServerManager");
        Root = DefaultRoot;
        Data = Path.Combine(Root, "data");
        Logs = Path.Combine(Root, "logs");
        Temp = Path.Combine(Root, "temp");
        Backups = Path.Combine(Root, "backups");
        Servers = Path.Combine(Root, "servers");
        JavaRuntimes = Path.Combine(Root, "java-runtimes");
        ManualDownloads = Path.Combine(Root, "manual-downloads");
        Rollbacks = Path.Combine(Root, "rollbacks");
        ExtraMods = Path.Combine(Root, "extra-mods");

        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Temp);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(Servers);
        Directory.CreateDirectory(JavaRuntimes);
        Directory.CreateDirectory(ManualDownloads);
        Directory.CreateDirectory(Rollbacks);
        Directory.CreateDirectory(ExtraMods);
    }

    /// <summary>The manager's own copy of each server's extra mods, one folder per server ID.</summary>
    public string ExtraMods { get; }

    public string LegacyRoot { get; }
    public string Root { get; }
    public string Data { get; }
    public string Logs { get; }
    public string Temp { get; }
    public string Backups { get; }
    public string Servers { get; }
    public string JavaRuntimes { get; }
    public string ManualDownloads { get; }

    /// <summary>Files replaced or removed by modpack updates, per profile: rollbacks\{profileId}\{timestamp}.</summary>
    public string Rollbacks { get; }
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
        if (!Directory.Exists(LegacyRoot) ||
            string.Equals(GetNormalizedRoot(LegacyRoot), GetNormalizedRoot(Root), StringComparison.OrdinalIgnoreCase))
        {
            return failures;
        }

        // Already migrated: retire the old folder so a fresh app data folder never re-imports old profiles.
        if (File.Exists(MigrationCompleteMarker) ||
            (File.Exists(DatabaseFile) && !File.Exists(MigrationInProgressMarker)))
        {
            TryWriteMarker(MigrationCompleteMarker, failures);
            RetireLegacyRoot(failures);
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

            RetireLegacyRoot(failures);
        }

        return failures;
    }

    /// <summary>
    /// Renames the old LocalAppData folder to "*.migrated". Kept rather than deleted so nothing is lost,
    /// but it is no longer found by migration, so deleting the new folder really starts fresh.
    /// </summary>
    private void RetireLegacyRoot(List<string> failures)
    {
        if (!Directory.Exists(LegacyRoot))
        {
            return;
        }

        var retired = LegacyRoot + ".migrated";
        try
        {
            if (Directory.Exists(retired))
            {
                retired += "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            }

            Directory.Move(LegacyRoot, retired);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add($"{LegacyRoot}: could not rename to {retired}: {ex.Message}");
        }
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
