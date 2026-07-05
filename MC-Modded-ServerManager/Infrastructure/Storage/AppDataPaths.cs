using System.IO;

namespace MC_Modded_ServerManager.Infrastructure.Storage;

public sealed class AppDataPaths
{
    public AppDataPaths()
    {
        Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ModdedMinecraftServerManager");
        Data = Path.Combine(Root, "data");
        Logs = Path.Combine(Root, "logs");
        Temp = Path.Combine(Root, "temp");
        Backups = Path.Combine(Root, "backups");
        ManualDownloads = Path.Combine(Root, "manual-downloads");

        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Temp);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(ManualDownloads);
    }

    public string Root { get; }
    public string Data { get; }
    public string Logs { get; }
    public string Temp { get; }
    public string Backups { get; }
    public string ManualDownloads { get; }
    public string DatabaseFile => Path.Combine(Data, "manager.db");
}
