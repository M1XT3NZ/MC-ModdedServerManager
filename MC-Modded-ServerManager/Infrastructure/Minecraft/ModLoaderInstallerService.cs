using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

public sealed class ModLoaderInstallerService : IModLoaderInstallerService
{
    public const string HttpClientName = "ModLoaderInstaller";
    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(20);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IJavaRuntimeService _javaRuntimeService;
    private readonly AppDataPaths _paths;
    private readonly ILogger<ModLoaderInstallerService> _logger;

    public ModLoaderInstallerService(
        IHttpClientFactory httpClientFactory,
        IJavaRuntimeService javaRuntimeService,
        AppDataPaths paths,
        ILogger<ModLoaderInstallerService> logger)
    {
        _paths = paths;
        _httpClientFactory = httpClientFactory;
        _javaRuntimeService = javaRuntimeService;
        _logger = logger;
    }

    public async Task<OperationResult<ModLoaderInstallResult>> InstallServerAsync(
        ServerProfile profile,
        string minecraftVersion,
        string modLoaderId,
        string serverDirectory,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion) || string.IsNullOrWhiteSpace(modLoaderId))
        {
            return OperationResult<ModLoaderInstallResult>.Fail("The modpack does not name a Minecraft version and modloader.");
        }

        var separator = modLoaderId.IndexOf('-');
        if (separator <= 0 || separator == modLoaderId.Length - 1)
        {
            return OperationResult<ModLoaderInstallResult>.Fail($"Unrecognized modloader id '{modLoaderId}'.");
        }

        var loader = modLoaderId[..separator].Trim().ToLowerInvariant();
        var loaderVersion = modLoaderId[(separator + 1)..].Trim();
        Directory.CreateDirectory(serverDirectory);

        try
        {
            progress?.Report(new OperationProgress { Operation = "Update", Detail = $"Installing {modLoaderId} server", Percent = 62 });
            var result = loader switch
            {
                "forge" => await InstallWithInstallerJarAsync(profile, minecraftVersion, ForgeInstallerUrl(minecraftVersion, loaderVersion), serverDirectory, ["--installServer"], progress, cancellationToken),
                "neoforge" => await InstallWithInstallerJarAsync(profile, minecraftVersion, NeoForgeInstallerUrl(minecraftVersion, loaderVersion), serverDirectory, ["--installServer"], progress, cancellationToken),
                "fabric" => await InstallFabricAsync(minecraftVersion, loaderVersion, serverDirectory, cancellationToken),
                "quilt" => await InstallQuiltAsync(profile, minecraftVersion, loaderVersion, serverDirectory, progress, cancellationToken),
                _ => OperationResult<ModLoaderInstallResult>.Fail($"Modloader '{loader}' is not supported for automatic installation.")
            };

            if (result.Success && result.Value is not null)
            {
                result.Value.LoaderId = modLoaderId;
                ApplyMemorySettings(profile, serverDirectory, result.Value);
                _logger.LogInformation(
                    "Installed {LoaderId} for Minecraft {MinecraftVersion} (script: {Script}, jar: {Jar})",
                    modLoaderId,
                    minecraftVersion,
                    result.Value.StartupScript,
                    result.Value.ServerJar);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to install {LoaderId}", modLoaderId);
            return OperationResult<ModLoaderInstallResult>.Fail($"Failed to install {modLoaderId}: {ex.Message}", ex);
        }
    }

    private static string ForgeInstallerUrl(string minecraftVersion, string forgeVersion)
    {
        var full = $"{minecraftVersion}-{forgeVersion}";
        return $"https://maven.minecraftforge.net/net/minecraftforge/forge/{full}/forge-{full}-installer.jar";
    }

    private static string NeoForgeInstallerUrl(string minecraftVersion, string neoForgeVersion)
    {
        // NeoForge for 1.20.1 was still published under the "forge" artifact with the Minecraft version prefix.
        if (minecraftVersion == "1.20.1")
        {
            var version = neoForgeVersion.StartsWith("1.20.1-", StringComparison.Ordinal) ? neoForgeVersion : $"1.20.1-{neoForgeVersion}";
            return $"https://maven.neoforged.net/releases/net/neoforged/forge/{version}/forge-{version}-installer.jar";
        }

        return $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{neoForgeVersion}/neoforge-{neoForgeVersion}-installer.jar";
    }

    private async Task<OperationResult<ModLoaderInstallResult>> InstallWithInstallerJarAsync(
        ServerProfile profile,
        string minecraftVersion,
        string installerUrl,
        string serverDirectory,
        IReadOnlyList<string> installerArguments,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var installerPath = Path.Combine(serverDirectory, Path.GetFileName(new Uri(installerUrl).LocalPath));
        await DownloadAsync(installerUrl, installerPath, cancellationToken);
        try
        {
            var run = await RunInstallerAsync(profile, minecraftVersion, installerPath, serverDirectory, installerArguments, progress, cancellationToken);
            if (!run.Success)
            {
                return OperationResult<ModLoaderInstallResult>.Fail(run.Message, run.Exception);
            }
        }
        finally
        {
            TryDelete(installerPath);
            TryDelete(installerPath + ".log");
            TryDelete(Path.Combine(serverDirectory, "installer.log"));
        }

        // Forge/NeoForge 1.17+ create run.bat/run.sh; older Forge creates forge-<mc>-<version>[-universal].jar.
        var script = OperatingSystem.IsWindows() ? "run.bat" : "run.sh";
        if (File.Exists(Path.Combine(serverDirectory, script)))
        {
            return OperationResult<ModLoaderInstallResult>.Ok(new ModLoaderInstallResult { StartupScript = script });
        }

        var jar = Directory.EnumerateFiles(serverDirectory, "*.jar", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null &&
                           (name.StartsWith("forge-", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase)) &&
                           !name.Contains("installer", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => name!.Contains("universal", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        return jar is null
            ? OperationResult<ModLoaderInstallResult>.Fail("The installer finished but produced no startup script or server jar.")
            : OperationResult<ModLoaderInstallResult>.Ok(new ModLoaderInstallResult { ServerJar = jar });
    }

    private async Task<OperationResult<ModLoaderInstallResult>> InstallFabricAsync(
        string minecraftVersion,
        string loaderVersion,
        string serverDirectory,
        CancellationToken cancellationToken)
    {
        // Fabric serves a ready-made server launcher; it downloads the vanilla server on first start.
        var installerVersion = await GetLatestFabricInstallerVersionAsync(cancellationToken);
        var url = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}/{Uri.EscapeDataString(loaderVersion)}/{Uri.EscapeDataString(installerVersion)}/server/jar";
        const string jarName = "fabric-server-launch.jar";
        await DownloadAsync(url, Path.Combine(serverDirectory, jarName), cancellationToken);
        return OperationResult<ModLoaderInstallResult>.Ok(new ModLoaderInstallResult { ServerJar = jarName });
    }

    private async Task<string> GetLatestFabricInstallerVersionAsync(CancellationToken cancellationToken)
    {
        using var client = _httpClientFactory.CreateClient(HttpClientName);
        await using var stream = await client.GetStreamAsync("https://meta.fabricmc.net/v2/versions/installer", cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var versions = document.RootElement.EnumerateArray().ToList();
        var stable = versions.FirstOrDefault(element => element.TryGetProperty("stable", out var isStable) && isStable.GetBoolean());
        var chosen = stable.ValueKind == JsonValueKind.Undefined ? versions.First() : stable;
        return chosen.GetProperty("version").GetString()
               ?? throw new InvalidOperationException("Fabric meta returned no installer version.");
    }

    private async Task<OperationResult<ModLoaderInstallResult>> InstallQuiltAsync(
        ServerProfile profile,
        string minecraftVersion,
        string loaderVersion,
        string serverDirectory,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        const string metadataUrl = "https://maven.quiltmc.org/repository/release/org/quiltmc/quilt-installer/maven-metadata.xml";
        string installerVersion;
        using (var client = _httpClientFactory.CreateClient(HttpClientName))
        {
            var xml = await client.GetStringAsync(metadataUrl, cancellationToken);
            var versioning = XDocument.Parse(xml).Root?.Element("versioning");
            installerVersion = versioning?.Element("release")?.Value
                               ?? versioning?.Element("latest")?.Value
                               ?? throw new InvalidOperationException("Quilt maven metadata has no installer version.");
        }

        var installerUrl = $"https://maven.quiltmc.org/repository/release/org/quiltmc/quilt-installer/{installerVersion}/quilt-installer-{installerVersion}.jar";
        var installerPath = Path.Combine(_paths.Temp, $"quilt-installer-{Guid.NewGuid():N}.jar");
        await DownloadAsync(installerUrl, installerPath, cancellationToken);
        try
        {
            var run = await RunInstallerAsync(
                profile,
                minecraftVersion,
                installerPath,
                serverDirectory,
                ["install", "server", minecraftVersion, loaderVersion, "--download-server", $"--install-dir={serverDirectory}"],
                progress,
                cancellationToken);
            if (!run.Success)
            {
                return OperationResult<ModLoaderInstallResult>.Fail(run.Message, run.Exception);
            }
        }
        finally
        {
            TryDelete(installerPath);
        }

        const string jarName = "quilt-server-launch.jar";
        return File.Exists(Path.Combine(serverDirectory, jarName))
            ? OperationResult<ModLoaderInstallResult>.Ok(new ModLoaderInstallResult { ServerJar = jarName })
            : OperationResult<ModLoaderInstallResult>.Fail("The Quilt installer finished but quilt-server-launch.jar was not created.");
    }

    private async Task<OperationResult> RunInstallerAsync(
        ServerProfile profile,
        string minecraftVersion,
        string installerPath,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var javaProfile = new ServerProfile
        {
            Id = profile.Id,
            ServerName = profile.ServerName,
            ServerRootFolder = workingDirectory,
            JavaExecutablePath = profile.JavaExecutablePath,
            CurseForge = new CurseForgeModpackSettings { MinecraftVersion = minecraftVersion }
        };
        var java = await _javaRuntimeService.ResolveAsync(javaProfile, cancellationToken);
        if (!java.Success || java.Value is null)
        {
            return OperationResult.Fail($"No suitable Java for the installer: {java.Message}");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = java.Value.ExecutablePath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(installerPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        var lastLines = new Queue<string>();
        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (lastLines)
            {
                lastLines.Enqueue(line);
                while (lastLines.Count > 10)
                {
                    lastLines.Dequeue();
                }
            }

            progress?.Report(new OperationProgress { Operation = "Update", Detail = line, Percent = 63 });
        }

        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        if (!process.Start())
        {
            return OperationResult.Fail("The modloader installer could not be started.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(InstallerTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return OperationResult.Fail($"The modloader installer did not finish within {InstallerTimeout.TotalMinutes:0} minutes.");
        }

        if (process.ExitCode != 0)
        {
            string tail;
            lock (lastLines)
            {
                tail = string.Join(Environment.NewLine, lastLines);
            }

            return OperationResult.Fail($"The modloader installer exited with code {process.ExitCode}.{Environment.NewLine}{tail}");
        }

        return OperationResult.Ok();
    }

    /// <summary>Forge/NeoForge scripts read JVM flags from user_jvm_args.txt; carry the profile's memory settings over.</summary>
    private static void ApplyMemorySettings(ServerProfile profile, string serverDirectory, ModLoaderInstallResult result)
    {
        if (result.StartupScript is null)
        {
            return;
        }

        var argsFile = Path.Combine(serverDirectory, "user_jvm_args.txt");
        if (!File.Exists(argsFile))
        {
            return;
        }

        var lines = File.ReadAllLines(argsFile);
        var hasMemory = lines.Any(line => !line.TrimStart().StartsWith('#') &&
                                          (line.Contains("-Xmx", StringComparison.Ordinal) || line.Contains("-Xms", StringComparison.Ordinal)));
        if (hasMemory)
        {
            return;
        }

        File.AppendAllLines(argsFile, [$"-Xms{profile.JavaMemoryMin}", $"-Xmx{profile.JavaMemoryMax}"]);
    }

    private async Task DownloadAsync(string url, string destination, CancellationToken cancellationToken)
    {
        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Download failed with HTTP {(int)response.StatusCode}: {url}");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = File.Create(destination);
        await input.CopyToAsync(output, cancellationToken);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
