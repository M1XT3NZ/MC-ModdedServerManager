namespace MC_Modded_ServerManager.Core.Models;

public sealed class OperationProgress
{
    public string Operation { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public double Percent { get; init; }
    public long? BytesCompleted { get; init; }
    public long? BytesTotal { get; init; }
}
