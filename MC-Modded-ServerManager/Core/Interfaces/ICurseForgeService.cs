using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface ICurseForgeService
{
    Task<OperationResult> ValidateApiKeyAsync(CancellationToken cancellationToken);
    Task<OperationResult<CurseForgeModpack>> ResolveModpackAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetFilesAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetFilesAsync(int projectId, CancellationToken cancellationToken);
    Task<OperationResult<CurseForgeModpackFile>> GetLatestServerPackFileAsync(int projectId, CurseForgeModpackSettings settings, CancellationToken cancellationToken);
    Task<OperationResult<CurseForgeModpackFile>> GetFileAsync(string apiKey, int projectId, int fileId, CancellationToken cancellationToken);
    Task<OperationResult<CurseForgeModpackFile>> ResolveServerPackFileAsync(string apiKey, CurseForgeModpackFile file, CancellationToken cancellationToken);
    Task<OperationResult<string>> GetDownloadUrlAsync(string apiKey, int projectId, int fileId, CancellationToken cancellationToken);
    Task<OperationResult<string>> DownloadFileAsync(string apiKey, CurseForgeModpackFile file, string destinationFolder, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
    /// <summary>Searches mods (not modpacks) for the given Minecraft version and loader, most popular first.</summary>
    Task<OperationResult<IReadOnlyList<CurseForgeModResult>>> SearchModsAsync(string query, string? minecraftVersion, ModLoaderType loader, CancellationToken cancellationToken);

    /// <summary>A mod's files for the given Minecraft version and loader, newest first.</summary>
    Task<OperationResult<IReadOnlyList<CurseForgeModpackFile>>> GetModFilesAsync(int projectId, string? minecraftVersion, ModLoaderType loader, CancellationToken cancellationToken);

    Task<OperationResult<string>> GetModNameAsync(int projectId, CancellationToken cancellationToken);

    Task<OperationResult<CurseForgeManifest>> ReadManifestAsync(string extractedFolder, CancellationToken cancellationToken);
}
