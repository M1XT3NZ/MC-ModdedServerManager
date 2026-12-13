using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.Updates;

/// <summary>A newer release of the manager on GitHub.</summary>
/// <param name="Sha256">Checksum GitHub publishes for the download, when available.</param>
public sealed record AppUpdateInfo(
    Version Version,
    string Notes,
    string PageUrl,
    string? DownloadUrl,
    long DownloadSize,
    string? Sha256);

/// <summary>
/// Checks GitHub for a newer release and installs it in place: the running exe is renamed (Windows allows that),
/// the new one takes its name, and the manager restarts. Servers keep running and are reconnected afterwards.
/// </summary>
public sealed class AppUpdateService
{
    public const string HttpClientName = "GitHub";
    public const string WaitForProcessArgument = "--wait-for-pid";
    private const string Repository = "M1XT3NZ/MC-ModdedServerManager";
    private const string AssetSuffix = "-win-x64.zip";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppDataPaths _paths;
    private readonly ILogger<AppUpdateService> _logger;

    public AppUpdateService(IHttpClientFactory httpClientFactory, AppDataPaths paths, ILogger<AppUpdateService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _paths = paths;
        _logger = logger;
    }

    public static Version CurrentVersion { get; } = typeof(AppUpdateService).Assembly.GetName().Version is { } version
        ? new Version(version.Major, version.Minor, Math.Max(0, version.Build))
        : new Version(1, 0, 0);

    public static string ReleasesPage => $"https://github.com/{Repository}/releases";

    /// <summary>
    /// Only the published single-file exe can replace itself. A development build (exe plus dlls, run from an IDE)
    /// gets the release page instead.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "The empty location is exactly how a single-file app is detected.")]
    public static bool CanInstallInPlace =>
        OperatingSystem.IsWindows() &&
        string.IsNullOrEmpty(typeof(AppUpdateService).Assembly.Location) &&
        Environment.ProcessPath is not null;

    /// <summary>The newest release if it is newer than this version, otherwise null.</summary>
    public async Task<OperationResult<AppUpdateInfo?>> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return OperationResult<AppUpdateInfo?>.Ok(null, "No releases published yet.");
            }

            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version))
            {
                return OperationResult<AppUpdateInfo?>.Fail($"The latest release has an unexpected version tag ({tag}).");
            }

            version = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
            if (version <= CurrentVersion)
            {
                return OperationResult<AppUpdateInfo?>.Ok(null, $"You have the latest version ({CurrentVersion}).");
            }

            string? downloadUrl = null;
            string? sha256 = null;
            long size = 0;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString()?.EndsWith(AssetSuffix, StringComparison.OrdinalIgnoreCase) != true)
                {
                    continue;
                }

                downloadUrl = asset.GetProperty("browser_download_url").GetString();
                size = asset.TryGetProperty("size", out var sizeElement) ? sizeElement.GetInt64() : 0;
                if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } digestText &&
                    digestText.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha256 = digestText["sha256:".Length..];
                }

                break;
            }

            var info = new AppUpdateInfo(
                version,
                root.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
                root.TryGetProperty("html_url", out var page) ? page.GetString() ?? ReleasesPage : ReleasesPage,
                downloadUrl,
                size,
                sha256);
            return OperationResult<AppUpdateInfo?>.Ok(info, $"Version {version} is available.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            _logger.LogInformation(ex, "Update check failed");
            return OperationResult<AppUpdateInfo?>.Fail($"Could not check for updates: {ex.Message}", ex);
        }
    }

    /// <summary>Downloads the release, checks it, and puts the new exe in place of the running one.</summary>
    public async Task<OperationResult> DownloadAndInstallAsync(AppUpdateInfo update, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        if (!CanInstallInPlace || update.DownloadUrl is null)
        {
            return OperationResult.Fail("This copy can't update itself. Download the new version from the release page.");
        }

        var currentExe = Environment.ProcessPath!;
        var folder = Path.Combine(_paths.Temp, "app-update", update.Version.ToString());
        var zipPath = Path.Combine(folder, "update.zip");
        var extracted = Path.Combine(folder, "extracted");
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
            var space = DiskSpace.Require(folder, Math.Max(update.DownloadSize, 50L * 1024 * 1024) * 4, "the app update");
            if (!space.Success)
            {
                return space;
            }

            await DownloadAsync(update, zipPath, progress, cancellationToken);

            if (update.Sha256 is not null)
            {
                await using var zipStream = File.OpenRead(zipPath);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(zipStream, cancellationToken));
                if (!actual.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return OperationResult.Fail("The download is damaged (checksum mismatch). Nothing was changed; try again.");
                }
            }

            progress?.Report(new OperationProgress { Operation = "Updating app", Detail = "Unpacking", Percent = 92 });
            ZipFile.ExtractToDirectory(zipPath, extracted);
            var newExe = Directory.EnumerateFiles(extracted, Path.GetFileName(currentExe), SearchOption.AllDirectories).FirstOrDefault()
                         ?? Directory.EnumerateFiles(extracted, "*.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (newExe is null)
            {
                return OperationResult.Fail("The download does not contain the app. Nothing was changed.");
            }

            progress?.Report(new OperationProgress { Operation = "Updating app", Detail = "Replacing the app", Percent = 96 });
            // A running exe can be renamed but not overwritten: move it aside, then put the new one in its place.
            var oldExe = currentExe + ".old";
            TryDelete(oldExe);
            File.Move(currentExe, oldExe);
            try
            {
                File.Move(newExe, currentExe);
            }
            catch
            {
                File.Move(oldExe, currentExe);
                throw;
            }

            return OperationResult.Ok($"Version {update.Version} installed. Restarting…");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or TaskCanceledException)
        {
            _logger.LogError(ex, "App update failed");
            return OperationResult.Fail($"The update failed: {ex.Message}. Nothing was changed.", ex);
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Temp files; removed on the next update.
            }
        }
    }

    /// <summary>Starts the (new) exe, which waits for this process to exit before it opens.</summary>
    public static void StartNewVersion() =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{WaitForProcessArgument} {Environment.ProcessId}")
        {
            UseShellExecute = false
        });

    /// <summary>Called first thing on start: lets the previous version finish closing, then removes its exe.</summary>
    public static void FinishPreviousUpdate(string[] args)
    {
        var index = Array.IndexOf(args, WaitForProcessArgument);
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid))
        {
            try
            {
                using var previous = Process.GetProcessById(pid);
                previous.WaitForExit(TimeSpan.FromSeconds(30));
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }

        if (Environment.ProcessPath is { } exe)
        {
            TryDelete(exe + ".old");
        }
    }

    private async Task DownloadAsync(AppUpdateInfo update, string zipPath, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? update.DownloadSize;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = File.Create(zipPath);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            done += read;
            if (total > 0)
            {
                progress?.Report(new OperationProgress
                {
                    Operation = "Updating app",
                    Detail = $"Downloading {DiskSpace.Format(done)} of {DiskSpace.Format(total)}",
                    Percent = done * 90d / total
                });
            }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still locked; removed after the next start.
        }
    }

    /// <summary>GitHub's API requires a User-Agent; a generic one identifies nothing about the user.</summary>
    public static void ConfigureClient(HttpClient client)
    {
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ModdedMinecraftServerManager", CurrentVersion.ToString()));
        client.Timeout = TimeSpan.FromMinutes(10);
    }
}
