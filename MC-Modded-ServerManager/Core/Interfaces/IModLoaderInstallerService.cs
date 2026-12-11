using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IModLoaderInstallerService
{
    /// <summary>
    /// Installs the server side of a modloader (Forge, NeoForge, Fabric, Quilt) into <paramref name="serverDirectory"/>.
    /// </summary>
    /// <param name="modLoaderId">CurseForge manifest loader id, e.g. "forge-47.2.0", "neoforge-21.1.77", "fabric-0.15.11".</param>
    Task<OperationResult<ModLoaderInstallResult>> InstallServerAsync(
        ServerProfile profile,
        string minecraftVersion,
        string modLoaderId,
        string serverDirectory,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);
}
