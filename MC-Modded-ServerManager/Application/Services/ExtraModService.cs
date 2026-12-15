using System.IO;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Application.Services;

/// <summary>
/// Keeps each extra mod twice: in the server's mods folder, and in the manager's own folder
/// (extra-mods\&lt;server id&gt;), from which it is put back whenever a modpack update touched the mods folder.
/// </summary>
public sealed partial class ExtraModService : IExtraModService
{
    private const int RequiredDependency = 3;

    private readonly ICurseForgeService _curseForge;
    private readonly ISettingsService _settings;
    private readonly IServerProfileRepository _profiles;
    private readonly IServerProcessService _processes;
    private readonly AppDataPaths _paths;
    private readonly ILogger<ExtraModService> _logger;

    public ExtraModService(
        ICurseForgeService curseForge,
        ISettingsService settings,
        IServerProfileRepository profiles,
        IServerProcessService processes,
        AppDataPaths paths,
        ILogger<ExtraModService> logger)
    {
        _curseForge = curseForge;
        _settings = settings;
        _profiles = profiles;
        _processes = processes;
        _paths = paths;
        _logger = logger;
    }

    public (string? MinecraftVersion, ModLoaderType Loader) GetTarget(ServerProfile profile)
    {
        var version = profile.InstalledModpack?.MinecraftVersion is { Length: > 0 } installed
            ? installed
            : profile.CurseForge.MinecraftVersion is { Length: > 0 } configured ? configured : null;

        var loader = ParseLoader(profile.InstalledModpack?.ModLoader);
        if (loader == ModLoaderType.Unknown)
        {
            loader = profile.CurseForge.ModLoader;
        }

        if (loader == ModLoaderType.Unknown && Directory.Exists(profile.ServerRootFolder))
        {
            var libraries = Path.Combine(profile.ServerRootFolder, "libraries");
            loader = Directory.Exists(Path.Combine(libraries, "net", "neoforged")) ? ModLoaderType.NeoForge
                : Directory.Exists(Path.Combine(libraries, "net", "minecraftforge")) ? ModLoaderType.Forge
                : File.Exists(Path.Combine(profile.ServerRootFolder, "fabric-server-launch.jar")) ? ModLoaderType.Fabric
                : File.Exists(Path.Combine(profile.ServerRootFolder, "quilt-server-launch.jar")) ? ModLoaderType.Quilt
                : ModLoaderType.Unknown;
        }

        return (version, loader);
    }

    public async Task<OperationResult<ExtraMod>> AddJarAsync(ServerProfile profile, string jarPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(jarPath) || !jarPath.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult<ExtraMod>.Fail("Pick a mod .jar file.");
        }

        var mod = new ExtraMod
        {
            Name = Path.GetFileNameWithoutExtension(jarPath),
            FileName = Path.GetFileName(jarPath)
        };
        return await InstallAsync(profile, mod, jarPath, cancellationToken);
    }

    public async Task<OperationResult<ExtraMod>> AddFromCurseForgeAsync(
        ServerProfile profile, CurseForgeModResult result, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var (version, loader) = GetTarget(profile);
        var files = await _curseForge.GetModFilesAsync(result.ProjectId, version, loader, cancellationToken);
        if (!files.Success || files.Value is null)
        {
            return OperationResult<ExtraMod>.Fail(files.Message);
        }

        // Newest release, else newest beta, else newest alpha; never a client-only file.
        var file = files.Value
            .Where(candidate => candidate.IsAvailable && !IsClientOnly(candidate) &&
                                candidate.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            .OrderBy(candidate => (int)candidate.ReleaseType)
            .ThenByDescending(candidate => candidate.FileDate)
            .FirstOrDefault();
        if (file is null)
        {
            var target = $"{version ?? "this Minecraft version"}{(loader == ModLoaderType.Unknown ? string.Empty : $" with {loader}")}";
            return OperationResult<ExtraMod>.Fail(files.Value.Any(IsClientOnly)
                ? $"{result.Name} is a client-only mod; it does nothing on a server."
                : $"{result.Name} has no server file for {target}.");
        }

        var apiKey = await _settings.GetCurseForgeApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return OperationResult<ExtraMod>.Fail(await _settings.GetMissingApiKeyMessageAsync(cancellationToken));
        }

        var downloadFolder = Path.Combine(_paths.Temp, "extra-mods", Guid.NewGuid().ToString("N"));
        try
        {
            progress?.Report(new OperationProgress { Operation = "Adding mod", Detail = $"Downloading {file.FileName}", Percent = 10 });
            var download = await _curseForge.DownloadFileAsync(apiKey, file, downloadFolder, progress, cancellationToken);
            if (!download.Success || download.Value is null)
            {
                return OperationResult<ExtraMod>.Fail(download.Message);
            }

            var mod = new ExtraMod
            {
                Name = result.Name,
                FileName = file.FileName,
                ProjectId = result.ProjectId,
                FileId = file.FileId,
                Version = file.DisplayName,
                GameVersions = file.GameVersions
            };
            var installed = await InstallAsync(profile, mod, download.Value, cancellationToken);
            if (!installed.Success)
            {
                return installed;
            }

            var dependencies = await DescribeRequiredDependenciesAsync(profile, file, cancellationToken);
            return dependencies is null
                ? installed
                : OperationResult<ExtraMod>.Ok(installed.Value!, $"{installed.Message} {dependencies}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(downloadFolder))
                {
                    Directory.Delete(downloadFolder, recursive: true);
                }
            }
            catch (IOException)
            {
                // Temp; cleaned up later.
            }
        }
    }

    public async Task<OperationResult> RemoveAsync(ServerProfile profile, ExtraMod mod, CancellationToken cancellationToken)
    {
        // A running server holds its mod jars open.
        if (_processes.GetRuntimeState(profile).Status is not (ServerStatus.Offline or ServerStatus.Crashed))
        {
            return OperationResult.Fail("Stop the server to remove a mod; the running server is using it.");
        }

        try
        {
            DeleteIfExists(Path.Combine(ModsFolder(profile), mod.FileName));
            DeleteIfExists(Path.Combine(StoreFolder(profile), mod.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return OperationResult.Fail($"Could not delete {mod.FileName}: {ex.Message}", ex);
        }

        await _profiles.UpdateAsync(profile, p => p.ExtraMods.RemoveAll(existing => existing.Id == mod.Id), cancellationToken);
        return OperationResult.Ok($"{mod.Name} removed.");
    }

    public IReadOnlyList<string> RestoreInto(ServerProfile profile)
    {
        var warnings = new List<string>();
        var mods = ModsFolder(profile);
        foreach (var mod in profile.ExtraMods)
        {
            var stored = Path.Combine(StoreFolder(profile), mod.FileName);
            var target = Path.Combine(mods, mod.FileName);
            try
            {
                if (!File.Exists(stored))
                {
                    if (!File.Exists(target))
                    {
                        warnings.Add($"{mod.Name}: its file is missing; add it again.");
                    }

                    continue;
                }

                Directory.CreateDirectory(mods);
                if (!File.Exists(target) || new FileInfo(target).Length != new FileInfo(stored).Length)
                {
                    File.Copy(stored, target, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{mod.Name}: could not be put back ({ex.Message}).");
            }

            if (File.Exists(target) && LooksLikeAnotherVersion(mods, mod.FileName) is { } other)
            {
                warnings.Add($"The pack now includes {other}, which looks like another version of {mod.Name}; remove {mod.Name} under Mods so there aren't two copies.");
            }

            var version = profile.InstalledModpack?.MinecraftVersion;
            if (mod.GameVersions.Count > 0 && !string.IsNullOrWhiteSpace(version) &&
                !mod.GameVersions.Contains(version, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"{mod.Name} is made for {string.Join("/", mod.GameVersions.Where(v => char.IsDigit(v.FirstOrDefault())))}, but the pack is now on {version}. Remove it and add it again for the new version.");
            }
        }

        return warnings;
    }

    private async Task<OperationResult<ExtraMod>> InstallAsync(ServerProfile profile, ExtraMod mod, string sourceJar, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder) || !Directory.Exists(profile.ServerRootFolder))
        {
            return OperationResult<ExtraMod>.Fail("The server folder does not exist.");
        }

        if (profile.ExtraMods.Any(existing => existing.FileName.Equals(mod.FileName, StringComparison.OrdinalIgnoreCase) ||
                                              (mod.ProjectId is not null && existing.ProjectId == mod.ProjectId)))
        {
            return OperationResult<ExtraMod>.Fail($"{mod.Name} is already added to this server.");
        }

        var mods = ModsFolder(profile);
        var store = StoreFolder(profile);
        try
        {
            Directory.CreateDirectory(mods);
            Directory.CreateDirectory(store);
            var target = Path.Combine(mods, mod.FileName);
            File.Copy(sourceJar, Path.Combine(store, mod.FileName), overwrite: true);
            if (!Path.GetFullPath(sourceJar).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourceJar, target, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return OperationResult<ExtraMod>.Fail($"Could not copy {mod.FileName}: {ex.Message}", ex);
        }

        await _profiles.UpdateAsync(profile, p =>
        {
            if (p.ExtraMods.All(existing => existing.Id != mod.Id))
            {
                p.ExtraMods.Add(mod);
            }
        }, cancellationToken);

        var message = $"{mod.Name} added.";
        if (LooksLikeAnotherVersion(mods, mod.FileName) is { } other)
        {
            message += $" The mods folder also has {other}, which looks like another version of the same mod; two copies stop the server from starting.";
        }

        if (_processes.GetRuntimeState(profile).Status is not (ServerStatus.Offline or ServerStatus.Crashed))
        {
            message += " Restart the server to load it.";
        }

        return OperationResult<ExtraMod>.Ok(mod, message);
    }

    private async Task<string?> DescribeRequiredDependenciesAsync(ServerProfile profile, CurseForgeModpackFile file, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var dependency in file.Dependencies.Where(dependency => dependency.RelationType == RequiredDependency))
        {
            if (profile.ExtraMods.Any(mod => mod.ProjectId == dependency.ModId))
            {
                continue;
            }

            var name = await _curseForge.GetModNameAsync(dependency.ModId, cancellationToken);
            names.Add(name.Success ? name.Value! : $"project {dependency.ModId}");
        }

        return names.Count == 0
            ? null
            : $"It needs {string.Join(", ", names)}. Modpacks usually include these already; if the server doesn't start, add them here too.";
    }

    /// <summary>"create-1.21.1-6.0.4.jar" next to "create-1.21.1-6.0.6.jar": same name up to the first version number.</summary>
    private static string? LooksLikeAnotherVersion(string modsFolder, string fileName)
    {
        var stem = NameStem(fileName);
        if (stem.Length < 3)
        {
            return null;
        }

        return Directory.EnumerateFiles(modsFolder, "*.jar")
            .Select(Path.GetFileName)
            .FirstOrDefault(other => other is not null &&
                                     !other.Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
                                     NameStem(other).Equals(stem, StringComparison.OrdinalIgnoreCase));
    }

    private static string NameStem(string fileName) => VersionStart().Split(Path.GetFileNameWithoutExtension(fileName))[0].TrimEnd('-', '_', '+', '.');

    [GeneratedRegex(@"[-_+]?(?:mc)?\d")]
    private static partial Regex VersionStart();

    private static bool IsClientOnly(CurseForgeModpackFile file) =>
        file.GameVersions.Contains("Client", StringComparer.OrdinalIgnoreCase) &&
        !file.GameVersions.Contains("Server", StringComparer.OrdinalIgnoreCase);

    private static ModLoaderType ParseLoader(string? value) =>
        value is null ? ModLoaderType.Unknown
        : value.Contains("neoforge", StringComparison.OrdinalIgnoreCase) ? ModLoaderType.NeoForge
        : value.Contains("forge", StringComparison.OrdinalIgnoreCase) ? ModLoaderType.Forge
        : value.Contains("fabric", StringComparison.OrdinalIgnoreCase) ? ModLoaderType.Fabric
        : value.Contains("quilt", StringComparison.OrdinalIgnoreCase) ? ModLoaderType.Quilt
        : Enum.TryParse<ModLoaderType>(value, ignoreCase: true, out var parsed) ? parsed
        : ModLoaderType.Unknown;

    private static string ModsFolder(ServerProfile profile) => Path.Combine(profile.ServerRootFolder, "mods");

    private string StoreFolder(ServerProfile profile) => Path.Combine(_paths.ExtraMods, profile.Id.ToString("N"));

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
