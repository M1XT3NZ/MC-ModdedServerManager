namespace MC_Modded_ServerManager.Core.Models;

public sealed class ModLoaderInstallResult
{
    public string LoaderId { get; set; } = string.Empty;

    /// <summary>Startup script relative to the server directory, when the loader creates one (Forge/NeoForge 1.17+).</summary>
    public string? StartupScript { get; set; }

    /// <summary>Server jar relative to the server directory, when the loader is launched with java -jar.</summary>
    public string? ServerJar { get; set; }
}
