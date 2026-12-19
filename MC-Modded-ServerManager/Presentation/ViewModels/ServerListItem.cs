using CommunityToolkit.Mvvm.ComponentModel;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

/// <summary>One row in the sidebar server list: a profile plus its live runtime status.</summary>
public sealed partial class ServerListItem : ObservableObject
{
    public ServerListItem(ServerProfile profile, ServerRuntimeState state)
    {
        Profile = profile;
        Refresh(state);
    }

    public ServerProfile Profile { get; }

    [ObservableProperty]
    private string name = string.Empty;

    [ObservableProperty]
    private ServerStatus status;

    [ObservableProperty]
    private string detail = string.Empty;

    public void Refresh(ServerRuntimeState state)
    {
        Name = Profile.ServerName;
        Status = state.DisplayStatus;
        Detail = state.Status == ServerStatus.Online && state.OnlinePlayers is not null
            ? $"Online · {state.PlayerSummary} players"
            : state.DisplayStatus == ServerStatus.Starting && state.Status == ServerStatus.Online ? "Loading" : state.DisplayStatus.ToString();
    }
}
