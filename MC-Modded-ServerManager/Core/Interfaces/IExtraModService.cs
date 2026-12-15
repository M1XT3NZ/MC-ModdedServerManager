using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

/// <summary>Mods added to a server on top of its modpack. They survive modpack updates.</summary>
public interface IExtraModService
{
    /// <summary>The Minecraft version and modloader mods must match: from the installed pack, the profile or the server folder.</summary>
    (string? MinecraftVersion, ModLoaderType Loader) GetTarget(ServerProfile profile);

    Task<OperationResult<ExtraMod>> AddJarAsync(ServerProfile profile, string jarPath, CancellationToken cancellationToken);

    Task<OperationResult<ExtraMod>> AddFromCurseForgeAsync(ServerProfile profile, CurseForgeModResult mod, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    Task<OperationResult> RemoveAsync(ServerProfile profile, ExtraMod mod, CancellationToken cancellationToken);

    /// <summary>Puts the extra mods back into the server's mods folder (after a modpack update). Returns warnings.</summary>
    IReadOnlyList<string> RestoreInto(ServerProfile profile);
}
