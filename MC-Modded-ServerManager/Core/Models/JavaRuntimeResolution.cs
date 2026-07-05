namespace MC_Modded_ServerManager.Core.Models;

public sealed class JavaRuntimeResolution
{
    public string ExecutablePath { get; set; } = string.Empty;
    public string? JavaHome { get; set; }
    public string? JavaBinDirectory { get; set; }
    public int MajorVersion { get; set; }
    public bool IsManagedRuntime { get; set; }
}
