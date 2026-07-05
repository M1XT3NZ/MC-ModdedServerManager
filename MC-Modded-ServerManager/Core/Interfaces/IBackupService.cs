using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IBackupService
{
    Task<OperationResult<BackupEntry>> CreateBackupAsync(ServerProfile profile, string reason, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<BackupEntry>> GetBackupsAsync(Guid serverId, CancellationToken cancellationToken);
    Task<OperationResult> RestoreBackupAsync(ServerProfile profile, BackupEntry backup, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
    Task EnforceRetentionAsync(ServerProfile profile, CancellationToken cancellationToken);
}
