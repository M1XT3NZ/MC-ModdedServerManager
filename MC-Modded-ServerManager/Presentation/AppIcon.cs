using Avalonia.Controls;
using Avalonia.Platform;

namespace MC_Modded_ServerManager.Presentation;

public static class AppIcon
{
    private static readonly Uri IconUri = new("avares://MC-Modded-ServerManager/Assets/app-icon.png");

    public static WindowIcon Load()
    {
        using var stream = AssetLoader.Open(IconUri);
        return new WindowIcon(stream);
    }
}
