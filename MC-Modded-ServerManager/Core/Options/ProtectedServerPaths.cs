namespace MC_Modded_ServerManager.Core.Options;

public static class ProtectedServerPaths
{
    public static readonly string[] AlwaysProtectedFiles =
    [
        "server.properties",
        "whitelist.json",
        "ops.json",
        "banned-players.json",
        "banned-ips.json"
    ];

    public static readonly string[] AlwaysProtectedDirectories =
    [
        "world",
        "world_nether",
        "world_the_end",
        "backups"
    ];
}
