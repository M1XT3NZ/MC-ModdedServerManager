using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IServerProcessService
{
    event EventHandler<ServerRuntimeState>? StateChanged;
    IReadOnlyList<ServerRuntimeState> GetRuntimeStates();
    ServerRuntimeState GetRuntimeState(ServerProfile profile);
    Task<OperationResult> StartAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult> StopAsync(ServerProfile profile, ServerStopOptions? options, CancellationToken cancellationToken);
    Task<OperationResult> RestartAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult> KillAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task<OperationResult> SendCommandAsync(ServerProfile profile, string command, CancellationToken cancellationToken);

    /// <summary>Asks the running server for its player list (RCON if enabled, otherwise stdin) and updates the runtime state.</summary>
    Task<OperationResult> RefreshPlayersAsync(ServerProfile profile, CancellationToken cancellationToken);

    /// <summary>
    /// Picks up servers that kept running while the manager was closed. Returns the names of the servers reconnected.
    /// </summary>
    IReadOnlyList<string> ReconnectRunningServers(IEnumerable<ServerProfile> profiles);
}
