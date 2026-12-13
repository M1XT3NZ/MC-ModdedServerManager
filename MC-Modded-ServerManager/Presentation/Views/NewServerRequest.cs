namespace MC_Modded_ServerManager.Presentation.Views;

public enum NewServerSource
{
    CurseForgeModpack,
    ExistingFolder,
    Empty
}

/// <summary>What the new-server dialog collected.</summary>
public sealed record NewServerRequest
{
    public required string Name { get; init; }
    public required NewServerSource Source { get; init; }
    public string ModpackReference { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public string ExistingFolder { get; init; } = string.Empty;
    public required string MemoryMax { get; init; }
    public required string MemoryMin { get; init; }
    public bool StartWhenReady { get; init; }
}
