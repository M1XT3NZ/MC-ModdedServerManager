using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Java;

public sealed class JavaRuntimeService : IJavaRuntimeService
{
    public const string HttpClientName = "JavaRuntime";
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> InstallationLocks = new();
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppDataPaths _paths;
    private readonly ILogger<JavaRuntimeService> _logger;

    public JavaRuntimeService(
        IHttpClientFactory httpClientFactory,
        AppDataPaths paths,
        ILogger<JavaRuntimeService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _paths = paths;
        _logger = logger;
    }

    public async Task<OperationResult<JavaRuntimeResolution>> ResolveAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        try
        {
            var requiredMajor = DetermineRequiredJavaMajor(profile);
            var configuredExecutable = NormalizeExecutablePath(profile.JavaExecutablePath);
            if (!requiredMajor.HasValue)
            {
                return OperationResult<JavaRuntimeResolution>.Ok(BuildResolution(configuredExecutable));
            }

            var configuredMajor = await TryGetJavaMajorVersionAsync(configuredExecutable, cancellationToken);
            if (configuredMajor.HasValue && IsCompatibleJava(configuredMajor.Value, requiredMajor.Value))
            {
                return OperationResult<JavaRuntimeResolution>.Ok(BuildResolution(configuredExecutable, configuredMajor.Value));
            }

            var managed = await EnsureManagedRuntimeAsync(requiredMajor.Value, cancellationToken);
            if (managed.Success && managed.Value is not null)
            {
                return managed;
            }

            var expected = configuredMajor.HasValue
                ? $"Found Java {configuredMajor.Value}"
                : "The configured Java executable could not be validated";
            return OperationResult<JavaRuntimeResolution>.Fail(
                $"{expected}, but Minecraft {GetMinecraftVersion(profile)} requires Java {requiredMajor.Value}. Automatic Java installation failed: {managed.Message}",
                managed.Exception);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve Java runtime");
            return OperationResult<JavaRuntimeResolution>.Fail($"Failed to resolve Java runtime: {ex.Message}", ex);
        }
    }

    private async Task<OperationResult<JavaRuntimeResolution>> EnsureManagedRuntimeAsync(int requiredMajor, CancellationToken cancellationToken)
    {
        var gate = InstallationLocks.GetOrAdd(requiredMajor, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var runtimeRoot = Path.Combine(_paths.JavaRuntimes, $"temurin-{requiredMajor}");
            var existing = FindJavaExecutable(runtimeRoot);
            if (existing is not null)
            {
                var version = await TryGetJavaMajorVersionAsync(existing, cancellationToken);
                if (version.HasValue && IsCompatibleJava(version.Value, requiredMajor))
                {
                    return OperationResult<JavaRuntimeResolution>.Ok(BuildResolution(existing, version.Value, isManaged: true));
                }
            }

            TryDeleteDirectory(runtimeRoot);
            Directory.CreateDirectory(runtimeRoot);

            var zipPath = Path.Combine(_paths.Temp, $"temurin-{requiredMajor}-{Guid.NewGuid():N}.zip");
            TryDeleteFile(zipPath);

            var downloadUrl = BuildAdoptiumDownloadUrl(requiredMajor);
            _logger.LogInformation("Downloading Java {JavaVersion} runtime from Adoptium.", requiredMajor);
            using (var client = _httpClientFactory.CreateClient(HttpClientName))
            using (var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    return OperationResult<JavaRuntimeResolution>.Fail(
                        $"Adoptium returned HTTP {(int)response.StatusCode} while downloading Java {requiredMajor}. {TrimForDisplay(body)}");
                }

                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = File.Create(zipPath);
                await input.CopyToAsync(output, cancellationToken);
            }

            try
            {
                ZipFile.ExtractToDirectory(zipPath, runtimeRoot, overwriteFiles: true);
            }
            catch
            {
                TryDeleteDirectory(runtimeRoot);
                throw;
            }
            finally
            {
                TryDeleteFile(zipPath);
            }

            var javaExe = FindJavaExecutable(runtimeRoot);
            if (javaExe is null)
            {
                TryDeleteDirectory(runtimeRoot);
                return OperationResult<JavaRuntimeResolution>.Fail($"Downloaded Java {requiredMajor} runtime did not contain java.exe.");
            }

            var major = await TryGetJavaMajorVersionAsync(javaExe, cancellationToken);
            if (!major.HasValue || !IsCompatibleJava(major.Value, requiredMajor))
            {
                TryDeleteDirectory(runtimeRoot);
                return OperationResult<JavaRuntimeResolution>.Fail($"Downloaded Java runtime could not be validated as Java {requiredMajor}.");
            }

            return OperationResult<JavaRuntimeResolution>.Ok(BuildResolution(javaExe, major.Value, isManaged: true));
        }
        finally
        {
            gate.Release();
        }
    }

    private static JavaRuntimeResolution BuildResolution(string executablePath, int majorVersion = 0, bool isManaged = false)
    {
        var normalized = NormalizeExecutablePath(executablePath);
        var binDirectory = GetJavaBinDirectory(normalized);
        var javaHome = GetJavaHome(normalized, binDirectory);
        return new JavaRuntimeResolution
        {
            ExecutablePath = normalized,
            JavaBinDirectory = binDirectory,
            JavaHome = javaHome,
            MajorVersion = majorVersion,
            IsManagedRuntime = isManaged
        };
    }

    private static string NormalizeExecutablePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? "java" : path.Trim();

    private static string? GetJavaBinDirectory(string executablePath)
    {
        if (!Path.IsPathRooted(executablePath))
        {
            return null;
        }

        return Path.GetDirectoryName(executablePath);
    }

    private static string? GetJavaHome(string executablePath, string? javaBinDirectory)
    {
        if (string.IsNullOrWhiteSpace(javaBinDirectory))
        {
            return null;
        }

        return Path.GetDirectoryName(javaBinDirectory);
    }

    private static async Task<int?> TryGetJavaMajorVersionAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = "-version",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return null;
            }

            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync(cancellationToken);
            var output = $"{await stderrTask}\n{await stdoutTask}";
            return ParseJavaMajorVersion(output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static int? ParseJavaMajorVersion(string output)
    {
        var match = Regex.Match(output ?? string.Empty, "\"(?<version>[^\"]+)\"");
        if (!match.Success)
        {
            return null;
        }

        var version = match.Groups["version"].Value.Trim();
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        if (version.StartsWith("1.", StringComparison.Ordinal))
        {
            var parts = version.Split('.');
            return parts.Length >= 2 && int.TryParse(parts[1], out var legacyMajor) ? legacyMajor : null;
        }

        var majorPart = version.Split('.')[0];
        return int.TryParse(majorPart, out var major) ? major : null;
    }

    /// <summary>
    /// Minecraft before 1.17 (and legacy Forge) only runs on Java 8; newer versions accept any Java at or above the minimum.
    /// </summary>
    private static bool IsCompatibleJava(int actualMajor, int requiredMajor)
        => requiredMajor <= 8 ? actualMajor == 8 : actualMajor >= requiredMajor;

    private static int? DetermineRequiredJavaMajor(ServerProfile profile)
    {
        var minecraftVersion = GetMinecraftVersion(profile);
        if (!string.IsNullOrWhiteSpace(minecraftVersion) && TryParseMinecraftVersion(minecraftVersion, out var major, out var minor, out var patch))
        {
            if (major == 1 && (minor > 20 || (minor == 20 && patch >= 5)))
            {
                return 21;
            }

            if (major == 1 && minor >= 18)
            {
                return 17;
            }

            if (major == 1 && minor == 17)
            {
                return 16;
            }

            return 8;
        }

        var scriptedVersion = TryGetRequiredJavaMajorFromStartupScript(profile);
        if (scriptedVersion.HasValue)
        {
            return scriptedVersion;
        }

        return null;
    }

    private static string GetMinecraftVersion(ServerProfile profile)
        => profile.InstalledModpack?.MinecraftVersion ?? profile.CurseForge.MinecraftVersion ?? string.Empty;

    private static int? TryGetRequiredJavaMajorFromStartupScript(ServerProfile profile)
    {
        var scriptPath = ResolveStartupScriptPath(profile);
        if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
        {
            return null;
        }

        try
        {
            var scriptText = File.ReadAllText(scriptPath);
            var matches = Regex.Matches(scriptText, @"requires\s+Java\s+(?<major>\d+)", RegexOptions.IgnoreCase);
            if (matches.Count == 0)
            {
                return null;
            }

            var requiredMajors = matches
                .Select(match => int.TryParse(match.Groups["major"].Value, out var major) ? major : (int?)null)
                .Where(major => major.HasValue)
                .Select(major => major!.Value)
                .ToList();

            return requiredMajors.Count == 0 ? null : requiredMajors.Max();
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveStartupScriptPath(ServerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.StartupScriptPath))
        {
            return null;
        }

        var path = Path.IsPathRooted(profile.StartupScriptPath)
            ? Path.GetFullPath(profile.StartupScriptPath)
            : Path.GetFullPath(Path.Combine(profile.ServerRootFolder, profile.StartupScriptPath));
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private static bool TryParseMinecraftVersion(string value, out int major, out int minor, out int patch)
    {
        major = 0;
        minor = 0;
        patch = 0;

        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor))
        {
            return false;
        }

        if (parts.Length >= 3)
        {
            var patchPart = Regex.Match(parts[2], @"\d+").Value;
            if (!string.IsNullOrWhiteSpace(patchPart))
            {
                int.TryParse(patchPart, out patch);
            }
        }

        return true;
    }

    private static string BuildAdoptiumDownloadUrl(int majorVersion)
    {
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "aarch64",
            Architecture.X86 => "x64",
            _ => "x64"
        };

        return $"https://api.adoptium.net/v3/binary/latest/{majorVersion}/ga/windows/{architecture}/jre/hotspot/normal/eclipse";
    }

    private static string? FindJavaExecutable(string root)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        foreach (var candidate in Directory.EnumerateFiles(root, "java.exe", SearchOption.AllDirectories))
        {
            var normalized = candidate.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFile(string path)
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
            // Best-effort cleanup.
        }
    }

    private static string TrimForDisplay(string value)
    {
        var compact = value.ReplaceLineEndings(" ").Trim();
        return compact.Length <= 400 ? compact : compact[..400] + "...";
    }
}
