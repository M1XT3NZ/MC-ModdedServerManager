using System.IO;
using System.Text.RegularExpressions;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

/// <summary>
/// Parses vanilla/Forge/NeoForge/Fabric server console output for player events.
/// </summary>
public static partial class MinecraftOutputParser
{
    // "There are 2 of a max of 20 players online: Steve, Alex" (1.13+) or "There are 2/20 players online:" (older).
    [GeneratedRegex(@"There are (?<online>\d+) of a max(?: of)? (?<max>\d+) players online:?(?<names>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ModernListRegex();

    [GeneratedRegex(@"There are (?<online>\d+)/(?<max>\d+) players online:?(?<names>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyListRegex();

    // The name must directly follow the log prefix, so chat lines like "<Steve> Bob joined the game" do not match.
    [GeneratedRegex(@"(?:\]:\s*|^)(?<name>\.?[A-Za-z0-9_]{1,16}) joined the game\s*$")]
    private static partial Regex JoinRegex();

    [GeneratedRegex(@"(?:\]:\s*|^)(?<name>\.?[A-Za-z0-9_]{1,16}) left the game\s*$")]
    private static partial Regex LeaveRegex();

    [GeneratedRegex(@"Done \([\d.,]+s\)!")]
    private static partial Regex ServerReadyRegex();

    [GeneratedRegex(@"^\s*max-players\s*=\s*(?<max>\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex MaxPlayersPropertyRegex();

    public static bool TryParsePlayerList(string line, out int online, out int max, out List<string> names)
    {
        online = 0;
        max = 0;
        names = new List<string>();
        var match = ModernListRegex().Match(line);
        if (!match.Success)
        {
            match = LegacyListRegex().Match(line);
        }

        if (!match.Success ||
            !int.TryParse(match.Groups["online"].Value, out online) ||
            !int.TryParse(match.Groups["max"].Value, out max))
        {
            return false;
        }

        names = match.Groups["names"].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        return true;
    }

    public static bool TryParseJoin(string line, out string name) => TryMatchName(JoinRegex(), line, out name);

    public static bool TryParseLeave(string line, out string name) => TryMatchName(LeaveRegex(), line, out name);

    public static bool IsServerReady(string line) => ServerReadyRegex().IsMatch(line);

    public static int? ReadMaxPlayers(string serverDirectory)
    {
        try
        {
            var path = Path.Combine(serverDirectory, "server.properties");
            if (!File.Exists(path))
            {
                return null;
            }

            var match = MaxPlayersPropertyRegex().Match(File.ReadAllText(path));
            return match.Success && int.TryParse(match.Groups["max"].Value, out var max) ? max : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryMatchName(Regex regex, string line, out string name)
    {
        var match = regex.Match(line);
        name = match.Success ? match.Groups["name"].Value : string.Empty;
        return match.Success;
    }
}
