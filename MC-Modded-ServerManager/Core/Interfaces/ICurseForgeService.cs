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
    Task<OperationResult<CurseForgeManifest>> ReadManifestAsync(string extractedFolder, CancellationToken cancellationToken);
}
