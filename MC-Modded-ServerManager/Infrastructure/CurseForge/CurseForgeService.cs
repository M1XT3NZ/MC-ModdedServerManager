using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.CurseForge;

public sealed partial class CurseForgeService : ICurseForgeService
{
    public const string HttpClientName = "CurseForge";
    private const int MinecraftGameId = 432;
    private const int ModpackClassId = 4471;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settingsService;
    private readonly AppDataPaths _paths;
    private readonly ILogger<CurseForgeService> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public CurseForgeService(
        IHttpClientFactory httpClientFactory,
        ISettingsService settingsService,
        AppDataPaths paths,
        ILogger<CurseForgeService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settingsService = settingsService;
        _paths = paths;
        _logger = logger;
    }

    public async Task<OperationResult> ValidateApiKeyAsync(CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult.Fail(apiKey.Message);
        }

        try
        {
            await GetAsync<CurseForgeResponse<List<GameDto>>>("/v1/games?pageSize=1", apiKey.Value, cancellationToken);
            return OperationResult.Ok("CurseForge API key is valid.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult.Fail($"CurseForge API key test failed: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<CurseForgeModpack>> ResolveModpackAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<CurseForgeModpack>.Fail(apiKey.Message);
        }

        try
        {
            var projectId = profile.CurseForge.ProjectId ?? ExtractProjectId(profile.CurseForge.ModpackReference);
            if (projectId.HasValue)
            {
                var dto = await GetAsync<CurseForgeResponse<ModDto>>($"/v1/mods/{projectId.Value}", apiKey.Value, cancellationToken);
                return OperationResult<CurseForgeModpack>.Ok(MapMod(dto.Data));
            }

            var slug = ExtractSlug(profile.CurseForge.ModpackReference);
            if (string.IsNullOrWhiteSpace(slug))
            {
                return OperationResult<CurseForgeModpack>.Fail("CurseForge modpack reference must be a URL, slug, or project ID.");
            }

            var search = await GetAsync<CurseForgeResponse<List<ModDto>>>(
                $"/v1/mods/search?gameId={MinecraftGameId}&classId={ModpackClassId}&slug={Uri.EscapeDataString(slug)}&pageSize=10",
                apiKey.Value,
                cancellationToken);
            var match = search.Data.FirstOrDefault(mod => string.Equals(mod.Slug, slug, StringComparison.OrdinalIgnoreCase))
                        ?? search.Data.FirstOrDefault();
            if (match is null)
            {
                var fallbackSearch = slug.Replace('-', ' ');
                search = await GetAsync<CurseForgeResponse<List<ModDto>>>(
                    $"/v1/mods/search?gameId={MinecraftGameId}&classId={ModpackClassId}&searchFilter={Uri.EscapeDataString(fallbackSearch)}&pageSize=10",
                    apiKey.Value,
                    cancellationToken);
                match = search.Data.FirstOrDefault(mod => string.Equals(mod.Slug, slug, StringComparison.OrdinalIgnoreCase))
                        ?? search.Data.FirstOrDefault(mod => mod.Name?.Contains(fallbackSearch, StringComparison.OrdinalIgnoreCase) == true)
                        ?? search.Data.FirstOrDefault();
            }

            if (match is null)
            {
                return OperationResult<CurseForgeModpack>.Fail($"No CurseForge modpack found for '{slug}'.");
            }

            return OperationResult<CurseForgeModpack>.Ok(MapMod(match));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve CurseForge modpack");
            return OperationResult<CurseForgeModpack>.Fail($"Failed to resolve modpack: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetFilesAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail(apiKey.Message);
        }

        var modpack = await ResolveModpackAsync(profile, cancellationToken);
        if (!modpack.Success || modpack.Value is null)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail(modpack.Message);
        }

        try
        {
            var files = new List<CurseForgeModpackFile>();
            var index = 0;
            const int pageSize = 50;
            while (true)
            {
                var query = BuildFilesQuery(profile.CurseForge, pageSize, index);
                var page = await GetAsync<CurseForgeResponse<List<FileDto>>>($"/v1/mods/{modpack.Value.ProjectId}/files?{query}", apiKey.Value, cancellationToken);
                files.AddRange(page.Data.Select(file => MapFile(modpack.Value.ProjectId, file)));

                var totalCount = page.Pagination?.TotalCount ?? files.Count;
                if (page.Data.Count < pageSize || files.Count >= totalCount)
                {
                    break;
                }

                index += pageSize;
            }

            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Ok(files);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail($"Failed to fetch modpack files: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetFilesAsync(int projectId, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail(apiKey.Message);
        }

        try
        {
            var files = new List<CurseForgeModpackFile>();
            var index = 0;
            const int pageSize = 50;
            while (true)
            {
                var page = await GetAsync<CurseForgeResponse<List<FileDto>>>($"/v1/mods/{projectId}/files?pageSize={pageSize}&index={index}", apiKey.Value, cancellationToken);
                files.AddRange(page.Data.Select(file => MapFile(projectId, file)));

                var totalCount = page.Pagination?.TotalCount ?? files.Count;
                if (page.Data.Count < pageSize || files.Count >= totalCount)
                {
                    break;
                }

                index += pageSize;
            }

            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Ok(files);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail($"Failed to fetch modpack files: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<CurseForgeModpackFile>> GetLatestServerPackFileAsync(
        int projectId,
        CurseForgeModpackSettings settings,
        CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<CurseForgeModpackFile>.Fail(apiKey.Message);
        }

        try
        {
            var mod = await GetAsync<CurseForgeResponse<ModDto>>($"/v1/mods/{projectId}", apiKey.Value, cancellationToken);
            if (mod.Data.MainFileId > 0)
            {
                var mainFile = await GetFileAsync(apiKey.Value, projectId, mod.Data.MainFileId, cancellationToken);
                if (mainFile.Success && mainFile.Value is not null && MatchesProfileFilters(mainFile.Value, settings))
                {
                    var resolvedMain = await ResolveServerPackFileAsync(apiKey.Value, mainFile.Value, cancellationToken);
                    if (resolvedMain.Success && resolvedMain.Value is not null)
                    {
                        return resolvedMain;
                    }
                    _logger.LogDebug(
                        "Main CurseForge file {ProjectId}/{MainFileId} did not resolve to a server pack: {Message}",
                        projectId,
                        mod.Data.MainFileId,
                        resolvedMain.Message);
                }
            }

            var fallbackFiles = await GetFilesAsync(projectId, cancellationToken);
            if (!fallbackFiles.Success || fallbackFiles.Value is null)
            {
                return OperationResult<CurseForgeModpackFile>.Fail(fallbackFiles.Message, fallbackFiles.Exception);
            }

            var fallback = SelectLatestServerPackFile(fallbackFiles.Value, settings);
            if (fallback is not null)
            {
                return OperationResult<CurseForgeModpackFile>.Ok(fallback);
            }

            // Server pack files often carry no game version tags, so resolve from the newest compatible client file instead.
            var latestClient = FilterCompatibleFiles(fallbackFiles.Value, settings)
                .FirstOrDefault(file => !IsServerPackFileCandidate(file));
            if (latestClient is not null)
            {
                var resolvedClient = await ResolveServerPackFileAsync(apiKey.Value, latestClient, cancellationToken);
                if (resolvedClient.Success && resolvedClient.Value is not null)
                {
                    return resolvedClient;
                }

                // No server pack exists; return the client file so the update can build the server from its manifest.
                return OperationResult<CurseForgeModpackFile>.Ok(latestClient);
            }

            return OperationResult<CurseForgeModpackFile>.Fail("No compatible CurseForge file was found for this profile's filters.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<CurseForgeModpackFile>.Fail($"Failed to fetch latest server pack file: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<CurseForgeModpackFile>> GetFileAsync(
        string apiKey,
        int projectId,
        int fileId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await GetAsync<CurseForgeResponse<FileDto>>($"/v1/mods/{projectId}/files/{fileId}", apiKey, cancellationToken);
            return OperationResult<CurseForgeModpackFile>.Ok(MapFile(projectId, response.Data));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<CurseForgeModpackFile>.Fail($"Failed to fetch CurseForge file {projectId}/{fileId}: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<CurseForgeModpackFile>> ResolveServerPackFileAsync(
        string apiKey,
        CurseForgeModpackFile file,
        CancellationToken cancellationToken)
    {
        if (IsServerPackFileCandidate(file))
        {
            return OperationResult<CurseForgeModpackFile>.Ok(file);
        }

        try
        {
            var resolved = await ResolveServerPackFileCoreAsync(apiKey, file, cancellationToken);
            if (resolved.Success && resolved.Value is not null && resolved.Value.FileId != file.FileId)
            {
                // Remember which client file this server pack belongs to so update checks can match either id.
                resolved.Value.ParentProjectFileId ??= file.FileId;
            }

            return resolved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<CurseForgeModpackFile>.Fail(
                $"Failed to resolve server pack for CurseForge file {file.ProjectId}/{file.FileId}: {ex.Message}",
                ex);
        }
    }

    public async Task<OperationResult<string>> GetDownloadUrlAsync(
        string apiKey,
        int projectId,
        int fileId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await GetAsync<CurseForgeResponse<string>>(
                $"/v1/mods/{projectId}/files/{fileId}/download-url",
                apiKey,
                cancellationToken);
            return string.IsNullOrWhiteSpace(response.Data)
                ? OperationResult<string>.Fail("CurseForge did not return a download URL for this file.")
                : OperationResult<string>.Ok(response.Data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<string>.Fail($"Failed to get download URL: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<string>> DownloadFileAsync(
        string apiKey,
        CurseForgeModpackFile file,
        string destinationFolder,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationFolder);
        var downloadUrl = file.DownloadUrl;
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            var downloadUrlResult = await GetDownloadUrlAsync(apiKey, file.ProjectId, file.FileId, cancellationToken);
            if (!downloadUrlResult.Success || string.IsNullOrWhiteSpace(downloadUrlResult.Value))
            {
                if (downloadUrlResult.Exception is HttpRequestException
                    {
                        StatusCode: System.Net.HttpStatusCode.Forbidden
                    })
                {
                    downloadUrl = BuildEdgeFallbackUrl(file.FileId, GetDownloadFileName(file));
                }
                else
                {
                    var manual = await TryUseManualDownloadAsync(apiKey, file, destinationFolder, downloadUrlResult.Message, progress, cancellationToken);
                    return manual.Success ? manual : OperationResult<string>.Fail(manual.Message);
                }
            }
            else
            {
                downloadUrl = downloadUrlResult.Value;
            }
        }

        var destination = Path.Combine(destinationFolder, string.IsNullOrWhiteSpace(file.FileName) ? $"{file.FileId}.zip" : file.FileName);
        // A pack built from its manifest downloads hundreds of files: one dropped connection must not fail it all.
        for (var attempt = 1; ; attempt++)
        {
            var result = await DownloadOnceAsync(apiKey, file, downloadUrl, destination, destinationFolder, progress, cancellationToken);
            if (result.Success || attempt == DownloadAttempts || !result.Transient)
            {
                return result.Result;
            }

            _logger.LogInformation("Download of {File} failed ({Message}); trying again", file.FileName, result.Result.Message);
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken);
        }
    }

    private const int DownloadAttempts = 3;

    private async Task<(bool Success, bool Transient, OperationResult<string> Result)> DownloadOnceAsync(
        string apiKey,
        CurseForgeModpackFile file,
        string downloadUrl,
        string destination,
        string destinationFolder,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.Add("x-api-key", apiKey);
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode == 429)
            {
                return (false, false, OperationResult<string>.Fail("CurseForge API rate limit reached. Try again later."));
            }

            if ((int)response.StatusCode >= 500)
            {
                return (false, true, OperationResult<string>.Fail($"CurseForge's download server answered {(int)response.StatusCode}."));
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var message = CreateHttpErrorMessage(response.StatusCode, downloadUrl, body);
                var manual = await TryUseManualDownloadAsync(apiKey, file, destinationFolder, message, progress, cancellationToken);
                return (manual.Success, false, manual.Success ? manual : OperationResult<string>.Fail(manual.Message));
            }

            var total = response.Content.Headers.ContentLength ?? file.FileLength;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = File.Create(destination))
            {
                var buffer = new byte[1024 * 128];
                long completed = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    completed += read;
                    progress?.Report(new OperationProgress
                    {
                        Operation = "Download",
                        Detail = file.FileName,
                        BytesCompleted = completed,
                        BytesTotal = total,
                        Percent = total > 0 ? completed * 100d / total : 0
                    });
                }
            }

            var validation = await ValidateDownloadedFileAsync(destination, file, cancellationToken);
            // A cut-off download fails the size/hash check: worth another try.
            return validation.Success
                ? (true, false, OperationResult<string>.Ok(destination, "File downloaded."))
                : (false, true, OperationResult<string>.Fail(validation.Message));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(destination);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(destination);
            // Network errors and timeouts (HttpClient reports a timeout as a cancellation) are worth another try.
            var transient = ex is HttpRequestException or IOException or TaskCanceledException;
            return (false, transient, OperationResult<string>.Fail($"Download failed: {ex.Message}", ex));
        }
    }

    private async Task<OperationResult<string>> TryUseManualDownloadAsync(
        string apiKey,
        CurseForgeModpackFile file,
        string destinationFolder,
        string apiFailureMessage,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var manualFile = FindManualDownload(file);
        if (manualFile is null)
        {
            var filePage = await GetOfficialFilePageUrlAsync(apiKey, file.ProjectId, file.FileId, cancellationToken);
            var filePageText = string.IsNullOrWhiteSpace(filePage)
                ? string.Empty
                : $" Official file page: {filePage}";

            return OperationResult<string>.Fail(
                $"{apiFailureMessage} Manual download required for CurseForge file {file.ProjectId}/{file.FileId} ({file.FileName}). " +
                $"Place the file in '{_paths.ManualDownloads}' and retry.{filePageText}");
        }

        Directory.CreateDirectory(destinationFolder);
        var destination = Path.Combine(destinationFolder, string.IsNullOrWhiteSpace(file.FileName) ? Path.GetFileName(manualFile) : file.FileName);
        progress?.Report(new OperationProgress
        {
            Operation = "Download",
            Detail = $"Using manual file {Path.GetFileName(manualFile)}",
            Percent = 100
        });

        await Task.Run(() => File.Copy(manualFile, destination, overwrite: true), cancellationToken);
        var validation = await ValidateDownloadedFileAsync(destination, file, cancellationToken);
        if (!validation.Success)
        {
            TryDeleteFile(destination);
            return OperationResult<string>.Fail(
                $"Manual file '{manualFile}' did not match CurseForge metadata for {file.ProjectId}/{file.FileId}: {validation.Message}");
        }

        return OperationResult<string>.Ok(destination, $"Used manual download for {file.FileName}.");
    }

    private async Task<string> GetOfficialFilePageUrlAsync(string apiKey, int projectId, int fileId, CancellationToken cancellationToken)
    {
        try
        {
            var mod = await GetAsync<CurseForgeResponse<ModDto>>($"/v1/mods/{projectId}", apiKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(mod.Data.Links?.WebsiteUrl))
            {
                return $"{mod.Data.Links.WebsiteUrl.TrimEnd('/')}/files/{fileId}";
            }

            if (!string.IsNullOrWhiteSpace(mod.Data.Slug))
            {
                return $"https://www.curseforge.com/minecraft/mc-mods/{mod.Data.Slug}/files/{fileId}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not resolve CurseForge file page for {ProjectId}/{FileId}", projectId, fileId);
        }

        return string.Empty;
    }

    private string? FindManualDownload(CurseForgeModpackFile file)
    {
        if (!Directory.Exists(_paths.ManualDownloads))
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            file.FileName,
            $"{file.ProjectId}-{file.FileId}-{file.FileName}",
            $"{file.ProjectId}_{file.FileId}_{file.FileName}",
            $"{file.FileId}-{file.FileName}",
            $"{file.FileId}_{file.FileName}"
        };

        return Directory
            .EnumerateFiles(_paths.ManualDownloads, "*", SearchOption.AllDirectories)
            .FirstOrDefault(path => names.Contains(Path.GetFileName(path)));
    }

    public async Task<OperationResult<CurseForgeManifest>> ReadManifestAsync(string extractedFolder, CancellationToken cancellationToken)
    {
        var manifestFile = Path.Combine(extractedFolder, "manifest.json");
        if (!File.Exists(manifestFile))
        {
            return OperationResult<CurseForgeManifest>.Fail("Modpack archive does not contain manifest.json.");
        }

        try
        {
            await using var stream = File.OpenRead(manifestFile);
            var dto = await JsonSerializer.DeserializeAsync<ManifestDto>(stream, _jsonOptions, cancellationToken);
            if (dto is null)
            {
                return OperationResult<CurseForgeManifest>.Fail("manifest.json could not be parsed.");
            }

            var primaryLoader = dto.Minecraft.ModLoaders.FirstOrDefault(loader => loader.Primary)
                                ?? dto.Minecraft.ModLoaders.FirstOrDefault();
            return OperationResult<CurseForgeManifest>.Ok(new CurseForgeManifest
            {
                Name = dto.Name ?? string.Empty,
                Version = dto.Version ?? string.Empty,
                Author = dto.Author ?? string.Empty,
                MinecraftVersion = dto.Minecraft.Version ?? string.Empty,
                ModLoaderId = primaryLoader?.Id ?? string.Empty,
                OverridesFolder = string.IsNullOrWhiteSpace(dto.Overrides) ? "overrides" : dto.Overrides,
                Files = dto.Files.Select(file => new CurseForgeManifestFile
                {
                    ProjectId = file.ProjectId,
                    FileId = file.FileId,
                    Required = file.Required
                }).ToList()
            });
        }
        catch (JsonException ex)
        {
            return OperationResult<CurseForgeManifest>.Fail("manifest.json is corrupted or unsupported.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<CurseForgeManifest>.Fail($"Failed to read manifest.json: {ex.Message}", ex);
        }
    }

    public static IReadOnlyList<CurseForgeModpackFile> FilterCompatibleFiles(
        IEnumerable<CurseForgeModpackFile> files,
        CurseForgeModpackSettings settings)
    {
        var releaseAndVersionFiltered = files
            .Where(file => IsAllowedRelease(file.ReleaseType, settings.PreferredReleaseType))
            .Where(file => file.IsAvailable)
            .Where(file => string.IsNullOrWhiteSpace(settings.MinecraftVersion) ||
                           file.GameVersions.Any(version => string.Equals(version, settings.MinecraftVersion, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var loaderFiltered = releaseAndVersionFiltered
            .Where(file => settings.ModLoader == ModLoaderType.Unknown ||
                           file.GameVersions.Any(version => MatchesLoader(version, settings.ModLoader)))
            .OrderByDescending(file => file.FileDate)
            .ThenByDescending(file => file.FileId)
            .ToList();

        return loaderFiltered.Count > 0 || settings.ModLoader == ModLoaderType.Unknown
            ? loaderFiltered
            : releaseAndVersionFiltered
                .OrderByDescending(file => file.FileDate)
                .ThenByDescending(file => file.FileId)
            .ToList();
    }

    private static CurseForgeModpackFile? SelectLatestServerPackFile(
        IEnumerable<CurseForgeModpackFile> files,
        CurseForgeModpackSettings settings)
    {
        var serverPackSettings = new CurseForgeModpackSettings
        {
            PreferredReleaseType = settings.PreferredReleaseType,
            MinecraftVersion = settings.MinecraftVersion,
            ModLoader = ModLoaderType.Unknown
        };

        return FilterCompatibleFiles(files, serverPackSettings)
            .FirstOrDefault(IsServerPackFileCandidate);
    }

    private async Task<OperationResult<CurseForgeModpackFile>> ResolveServerPackFileCoreAsync(
        string apiKey,
        CurseForgeModpackFile file,
        CancellationToken cancellationToken)
    {
        if (file.IsServerPack)
        {
            return OperationResult<CurseForgeModpackFile>.Ok(file);
        }

        if (file.ServerPackFileId is > 0)
        {
            var serverPack = await GetFileAsync(apiKey, file.ProjectId, file.ServerPackFileId.Value, cancellationToken);
            if (serverPack.Success && serverPack.Value is not null)
            {
                return serverPack;
            }
        }

        if (file.AlternateFileId is > 0)
        {
            var alternate = await GetFileAsync(apiKey, file.ProjectId, file.AlternateFileId.Value, cancellationToken);
            if (alternate.Success && alternate.Value is not null)
            {
                return alternate;
            }
        }

        var files = await GetFilesAsync(file.ProjectId, cancellationToken);
        if (!files.Success || files.Value is null)
        {
            return OperationResult<CurseForgeModpackFile>.Fail(files.Message, files.Exception);
        }

        var related = files.Value
            .Where(candidate => candidate.FileId != file.FileId)
            .FirstOrDefault(candidate =>
                candidate.ParentProjectFileId == file.FileId ||
                candidate.AlternateFileId == file.FileId ||
                (file.AlternateFileId.HasValue && candidate.FileId == file.AlternateFileId.Value) ||
                (file.ServerPackFileId.HasValue && candidate.FileId == file.ServerPackFileId.Value));

        if (related is not null)
        {
            return OperationResult<CurseForgeModpackFile>.Ok(related);
        }

        var versionToken = ExtractVersionToken(file);
        if (!string.IsNullOrWhiteSpace(versionToken))
        {
            var versionMatch = files.Value
                .Where(candidate => candidate.FileId != file.FileId)
                .FirstOrDefault(candidate =>
                    IsServerPackFileCandidate(candidate) &&
                    FileNameMatchesVersion(candidate, versionToken));

            if (versionMatch is not null)
            {
                return OperationResult<CurseForgeModpackFile>.Ok(versionMatch);
            }
        }

        return OperationResult<CurseForgeModpackFile>.Fail(
            $"No CurseForge server pack file could be resolved for {file.ProjectId}/{file.FileId}.");
    }

    private static bool FileNameMatchesVersion(CurseForgeModpackFile file, string versionToken)
    {
        if (string.IsNullOrWhiteSpace(versionToken))
        {
            return false;
        }

        var token = NormalizeVersionToken(versionToken);
        if (!token.Any(char.IsDigit))
        {
            return false;
        }

        var candidates = new[] { file.FileName, file.DisplayName };
        return candidates
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => SplitNameTokens(Path.GetFileNameWithoutExtension(value)))
            .Any(candidate => string.Equals(NormalizeVersionToken(candidate), token, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SplitNameTokens(string value)
        => value.Split(new[] { '-', '_', ' ', '+', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries);

    private static string NormalizeVersionToken(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1])
            ? trimmed[1..]
            : trimmed;
    }

    private static bool MatchesProfileFilters(CurseForgeModpackFile file, CurseForgeModpackSettings settings)
    {
        var filterSettings = new CurseForgeModpackSettings
        {
            PreferredReleaseType = settings.PreferredReleaseType,
            MinecraftVersion = settings.MinecraftVersion,
            ModLoader = ModLoaderType.Unknown
        };

        return FilterCompatibleFiles(new[] { file }, filterSettings).Count > 0;
    }

    private static bool IsServerPackFileCandidate(CurseForgeModpackFile file)
    {
        return file.IsServerPack || IsServerPackFileNameCandidate(file.FileName) || IsServerPackFileNameCandidate(file.DisplayName);
    }

    private static bool IsServerPackFileNameCandidate(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           value.StartsWith("server-", StringComparison.OrdinalIgnoreCase);

    private static string ExtractVersionToken(CurseForgeModpackFile file)
    {
        var source = !string.IsNullOrWhiteSpace(file.FileName) ? file.FileName : file.DisplayName;
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var name = Path.GetFileNameWithoutExtension(source);
        var lastDash = name.LastIndexOf('-');
        if (lastDash < 0 || lastDash + 1 >= name.Length)
        {
            return string.Empty;
        }

        return name[(lastDash + 1)..].Trim();
    }

    private async Task<OperationResult<string>> GetRequiredApiKeyAsync(CancellationToken cancellationToken)
    {
        var apiKey = await _settingsService.GetCurseForgeApiKeyAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(apiKey)
            ? OperationResult<string>.Fail(await _settingsService.GetMissingApiKeyMessageAsync(cancellationToken))
            : OperationResult<string>.Ok(apiKey);
    }

    private async Task<T> GetAsync<T>(string url, string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(CreateHttpErrorMessage(response.StatusCode, url, content), null, response.StatusCode);
        }

        return JsonSerializer.Deserialize<T>(content, _jsonOptions)
               ?? throw new JsonException("CurseForge API returned an empty response.");
    }

    private static async Task<OperationResult> ValidateDownloadedFileAsync(string destination, CurseForgeModpackFile file, CancellationToken cancellationToken)
    {
        var info = new FileInfo(destination);
        if (file.FileLength > 0 && info.Length != file.FileLength)
        {
            return OperationResult.Fail($"Downloaded file size mismatch for {file.FileName}.");
        }

        foreach (var hash in file.Hashes.Where(hash => !string.IsNullOrWhiteSpace(hash.Value)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = File.OpenRead(destination);
            var actual = hash.Algo switch
            {
                1 => Convert.ToHexString(await SHA1.HashDataAsync(stream, cancellationToken)).ToLowerInvariant(),
                2 => Convert.ToHexString(await MD5.HashDataAsync(stream, cancellationToken)).ToLowerInvariant(),
                _ => string.Empty
            };

            if (!string.IsNullOrWhiteSpace(actual) &&
                !string.Equals(actual, hash.Value, StringComparison.OrdinalIgnoreCase))
            {
                return OperationResult.Fail($"Downloaded file hash mismatch for {file.FileName}.");
            }
        }

        return OperationResult.Ok();
    }

    private const int ModClassId = 6;

    public async Task<OperationResult<IReadOnlyList<CurseForgeModResult>>> SearchModsAsync(
        string query, string? minecraftVersion, ModLoaderType loader, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<IReadOnlyList<CurseForgeModResult>>.Fail(apiKey.Message);
        }

        // sortField 2 = popularity.
        var url = $"/v1/mods/search?gameId={MinecraftGameId}&classId={ModClassId}&searchFilter={Uri.EscapeDataString(query.Trim())}&sortField=2&sortOrder=desc&pageSize=25";
        if (!string.IsNullOrWhiteSpace(minecraftVersion))
        {
            url += $"&gameVersion={Uri.EscapeDataString(minecraftVersion)}";
        }

        if (ToCurseForgeModLoaderType(loader) is { } loaderId)
        {
            url += $"&modLoaderType={loaderId}";
        }

        try
        {
            var page = await GetAsync<CurseForgeResponse<List<ModDto>>>(url, apiKey.Value, cancellationToken);
            return OperationResult<IReadOnlyList<CurseForgeModResult>>.Ok(page.Data.Select(mod => new CurseForgeModResult
            {
                ProjectId = mod.Id,
                Name = mod.Name ?? string.Empty,
                Summary = mod.Summary ?? string.Empty,
                Author = mod.Authors?.FirstOrDefault()?.Name ?? string.Empty,
                DownloadCount = (long)mod.DownloadCount,
                WebsiteUrl = mod.Links?.WebsiteUrl ?? string.Empty
            }).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<IReadOnlyList<CurseForgeModResult>>.Fail($"CurseForge search failed: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetModFilesAsync(
        int projectId, string? minecraftVersion, ModLoaderType loader, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail(apiKey.Message);
        }

        try
        {
            var query = BuildFilesQuery(new CurseForgeModpackSettings { MinecraftVersion = minecraftVersion ?? string.Empty, ModLoader = loader }, 50, 0);
            var page = await GetAsync<CurseForgeResponse<List<FileDto>>>($"/v1/mods/{projectId}/files?{query}", apiKey.Value, cancellationToken);
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Ok(page.Data
                .Select(file => MapFile(projectId, file))
                .OrderByDescending(file => file.FileDate)
                .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<IReadOnlyList<CurseForgeModpackFile>>.Fail($"Failed to fetch the mod's files: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult<string>> GetModNameAsync(int projectId, CancellationToken cancellationToken)
    {
        var apiKey = await GetRequiredApiKeyAsync(cancellationToken);
        if (!apiKey.Success || apiKey.Value is null)
        {
            return OperationResult<string>.Fail(apiKey.Message);
        }

        try
        {
            var mod = await GetAsync<CurseForgeResponse<ModDto>>($"/v1/mods/{projectId}", apiKey.Value, cancellationToken);
            return OperationResult<string>.Ok(mod.Data.Name ?? $"project {projectId}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult<string>.Fail(ex.Message, ex);
        }
    }

    private static CurseForgeModpack MapMod(ModDto dto) => new()
    {
        ProjectId = dto.Id,
        Name = dto.Name ?? string.Empty,
        Slug = dto.Slug ?? string.Empty,
        Summary = dto.Summary ?? string.Empty,
        WebsiteUrl = dto.Links?.WebsiteUrl ?? string.Empty
    };

    private static CurseForgeModpackFile MapFile(int projectId, FileDto dto) => new()
    {
        ProjectId = projectId,
        FileId = dto.Id,
        ServerPackFileId = dto.ServerPackFileId,
        ParentProjectFileId = dto.ParentProjectFileId,
        AlternateFileId = dto.AlternateFileId,
        IsAvailable = dto.IsAvailable,
        IsServerPack = dto.IsServerPack ||
                       IsServerPackFileNameCandidate(dto.FileName) ||
                       IsServerPackFileNameCandidate(dto.DisplayName),
        DisplayName = dto.DisplayName ?? dto.FileName ?? string.Empty,
        FileName = dto.FileName ?? $"{dto.Id}.zip",
        DownloadUrl = dto.DownloadUrl ?? string.Empty,
        ReleaseType = (CurseForgeReleaseType)dto.ReleaseType,
        FileDate = dto.FileDate,
        FileLength = dto.FileLength,
        GameVersions = dto.GameVersions ?? new List<string>(),
        Hashes = dto.Hashes?.Select(hash => new CurseForgeFileHash
        {
            Algo = hash.Algo,
            Value = hash.Value ?? string.Empty
        }).ToList() ?? new List<CurseForgeFileHash>(),
        Dependencies = dto.Dependencies?.Select(dependency => new CurseForgeFileDependency
        {
            ModId = dependency.ModId,
            RelationType = dependency.RelationType
        }).ToList() ?? new List<CurseForgeFileDependency>()
    };

    private static bool IsAllowedRelease(CurseForgeReleaseType actual, CurseForgeReleaseType preferred)
    {
        return preferred switch
        {
            CurseForgeReleaseType.Release => actual == CurseForgeReleaseType.Release,
            CurseForgeReleaseType.Beta => actual is CurseForgeReleaseType.Release or CurseForgeReleaseType.Beta,
            CurseForgeReleaseType.Alpha => true,
            _ => actual == CurseForgeReleaseType.Release
        };
    }

    private static bool MatchesLoader(string value, ModLoaderType loader)
    {
        return loader switch
        {
            ModLoaderType.Forge => value.Contains("forge", StringComparison.OrdinalIgnoreCase) &&
                                   !value.Contains("neoforge", StringComparison.OrdinalIgnoreCase),
            ModLoaderType.NeoForge => value.Contains("neoforge", StringComparison.OrdinalIgnoreCase),
            ModLoaderType.Fabric => value.Contains("fabric", StringComparison.OrdinalIgnoreCase),
            ModLoaderType.Quilt => value.Contains("quilt", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static string BuildFilesQuery(CurseForgeModpackSettings settings, int pageSize, int index)
    {
        var parts = new List<string>
        {
            $"pageSize={pageSize}",
            $"index={index}"
        };

        if (!string.IsNullOrWhiteSpace(settings.MinecraftVersion))
        {
            parts.Add($"gameVersion={Uri.EscapeDataString(settings.MinecraftVersion)}");
        }

        var curseForgeLoader = ToCurseForgeModLoaderType(settings.ModLoader);
        if (curseForgeLoader.HasValue)
        {
            parts.Add($"modLoaderType={curseForgeLoader.Value}");
        }

        return string.Join('&', parts);
    }

    private static string GetDownloadFileName(CurseForgeModpackFile file)
    {
        return string.IsNullOrWhiteSpace(file.FileName) ? $"{file.FileId}.zip" : file.FileName;
    }

    private static string BuildEdgeFallbackUrl(int fileId, string fileName)
    {
        var firstPart = fileId / 1000;
        var secondPart = fileId % 1000;
        return $"https://edge.forgecdn.net/files/{firstPart}/{secondPart}/{Uri.EscapeDataString(fileName)}";
    }

    private static int? ToCurseForgeModLoaderType(ModLoaderType loader) => loader switch
    {
        ModLoaderType.Forge => 1,
        ModLoaderType.Fabric => 4,
        ModLoaderType.Quilt => 5,
        ModLoaderType.NeoForge => 6,
        _ => null
    };

    private static string CreateHttpErrorMessage(System.Net.HttpStatusCode statusCode, string url, string body)
    {
        var code = (int)statusCode;
        var conciseBody = string.IsNullOrWhiteSpace(body) ? string.Empty : $" Response: {TrimForDisplay(body)}";
        if (url.Contains("/download-url", StringComparison.OrdinalIgnoreCase) && code is 401 or 403 or 404)
        {
            return $"CurseForge did not allow an automated download URL for this file ({code}). This usually means the file author or project blocks third-party/API downloads.{conciseBody}";
        }

        return code switch
        {
            401 or 403 => $"CurseForge rejected the API request ({code}). Check that the API key is valid and allowed to access the Core API.{conciseBody}",
            404 => $"CurseForge resource was not found ({code}). Check the modpack project ID, file ID, or slug.{conciseBody}",
            429 => $"CurseForge API rate limit reached ({code}). Try again later.{conciseBody}",
            _ => $"CurseForge API returned HTTP {code}.{conciseBody}"
        };
    }

    private static string TrimForDisplay(string value)
    {
        var compact = value.ReplaceLineEndings(" ").Trim();
        return compact.Length <= 400 ? compact : compact[..400] + "...";
    }

    private static int? ExtractProjectId(string reference)
    {
        if (int.TryParse(reference, out var direct))
        {
            return direct;
        }

        var match = ProjectIdRegex().Match(reference);
        return match.Success && int.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    private static string ExtractSlug(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri))
        {
            return reference.Trim();
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(segments, segment => string.Equals(segment, "modpacks", StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < segments.Length)
        {
            return segments[index + 1];
        }

        return segments.LastOrDefault() ?? string.Empty;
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

    [GeneratedRegex(@"(?:projectID|projectId|project|mods)/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectIdRegex();

    private sealed class CurseForgeResponse<T>
    {
        public T Data { get; set; } = default!;
        public PaginationDto? Pagination { get; set; }
    }

    private sealed class PaginationDto
    {
        public int ResultCount { get; set; }
        public long TotalCount { get; set; }
    }

    private sealed class GameDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed class ModDto
    {
        public int Id { get; set; }
        public int MainFileId { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public string? Summary { get; set; }
        public ModLinksDto? Links { get; set; }
        public double DownloadCount { get; set; }
        public List<AuthorDto>? Authors { get; set; }
    }

    private sealed class AuthorDto
    {
        public string? Name { get; set; }
    }

    private sealed class ModLinksDto
    {
        public string? WebsiteUrl { get; set; }
    }

    private sealed class FileDto
    {
        public int Id { get; set; }
        public int? ServerPackFileId { get; set; }
        public int? ParentProjectFileId { get; set; }
        public int? AlternateFileId { get; set; }
        public bool IsAvailable { get; set; } = true;
        public bool IsServerPack { get; set; }
        public string? DisplayName { get; set; }
        public string? FileName { get; set; }
        public string? DownloadUrl { get; set; }
        public int ReleaseType { get; set; }
        public DateTimeOffset FileDate { get; set; }
        public long FileLength { get; set; }
        public List<string>? GameVersions { get; set; }
        public List<HashDto>? Hashes { get; set; }
        public List<DependencyDto>? Dependencies { get; set; }
    }

    private sealed class HashDto
    {
        public int Algo { get; set; }
        public string? Value { get; set; }
    }

    private sealed class DependencyDto
    {
        public int ModId { get; set; }
        public int RelationType { get; set; }
    }

    private sealed class ManifestDto
    {
        public string? Name { get; set; }
        public string? Version { get; set; }
        public string? Author { get; set; }
        public ManifestMinecraftDto Minecraft { get; set; } = new();
        public List<ManifestFileDto> Files { get; set; } = new();
        public string? Overrides { get; set; }
    }

    private sealed class ManifestMinecraftDto
    {
        public string? Version { get; set; }
        public List<ManifestModLoaderDto> ModLoaders { get; set; } = new();
    }

    private sealed class ManifestModLoaderDto
    {
        public string? Id { get; set; }
        public bool Primary { get; set; }
    }

    private sealed class ManifestFileDto
    {
        [JsonPropertyName("projectID")]
        public int ProjectId { get; set; }

        [JsonPropertyName("fileID")]
        public int FileId { get; set; }

        public bool Required { get; set; } = true;
    }
}
