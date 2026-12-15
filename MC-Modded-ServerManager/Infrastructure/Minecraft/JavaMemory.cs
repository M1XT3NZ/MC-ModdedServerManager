using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

/// <summary>Java heap sizes as typed in the profile ("4G", "6144M") and the user_jvm_args.txt used by start scripts.</summary>
public static partial class JavaMemory
{
    /// <summary>Null when both sizes are usable, otherwise what is wrong.</summary>
    public static string? Validate(string? min, string? max)
    {
        if (ToMegabytes(min) is not { } minMb)
        {
            return $"Min memory \"{min}\" isn't a size Java understands. Use a number with G or M, like 4G or 4096M.";
        }

        if (ToMegabytes(max) is not { } maxMb)
        {
            return $"Max memory \"{max}\" isn't a size Java understands. Use a number with G or M, like 8G or 8192M.";
        }

        if (minMb > maxMb)
        {
            return $"Min memory ({min}) is larger than max memory ({max}); Java refuses to start like that.";
        }

        return maxMb < 512 ? $"Max memory {max} is far too small for a Minecraft server." : null;
    }

    /// <summary>"4G" → 4096. Requires a G or M suffix: a bare "8" means 8 bytes to Java.</summary>
    public static long? ToMegabytes(string? size)
    {
        var match = SizeRegex().Match(size?.Trim() ?? string.Empty);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return null;
        }

        return char.ToUpperInvariant(match.Groups[2].Value[0]) == 'G' ? value * 1024 : value;
    }

    /// <summary>
    /// Start scripts (NeoForge/Forge run.bat, ATM10 startserver.bat) read their memory from user_jvm_args.txt, not from
    /// the manager. Writes the profile's sizes there so the memory set in the app is what the server gets.
    /// Returns true when the file was changed.
    /// </summary>
    public static bool SyncUserJvmArgs(ServerProfile profile, string scriptDirectory)
    {
        var path = Path.Combine(scriptDirectory, "user_jvm_args.txt");
        if (!File.Exists(path) || Validate(profile.JavaMemoryMin, profile.JavaMemoryMax) is not null)
        {
            return false;
        }

        var original = File.ReadAllLines(path);
        var lines = new List<string>(original.Length + 2);
        foreach (var line in original)
        {
            if (line.TrimStart().StartsWith('#'))
            {
                lines.Add(line);
                continue;
            }

            // Drop existing heap sizes; other arguments on the same line stay.
            var cleaned = HeapArgRegex().Replace(line, string.Empty).Trim();
            if (cleaned.Length > 0 || line.Trim().Length == 0)
            {
                lines.Add(cleaned.Length > 0 ? cleaned : line);
            }
        }

        lines.Add($"-Xms{profile.JavaMemoryMin.Trim()}");
        lines.Add($"-Xmx{profile.JavaMemoryMax.Trim()}");
        if (lines.SequenceEqual(original))
        {
            return false;
        }

        File.WriteAllLines(path, lines);
        return true;
    }

    /// <summary>The -Xms/-Xmx sizes in user_jvm_args.txt (null where missing or unusable).</summary>
    public static (string? Min, string? Max) ReadUserJvmArgs(string scriptDirectory)
    {
        var path = Path.Combine(scriptDirectory, "user_jvm_args.txt");
        if (!File.Exists(path))
        {
            return (null, null);
        }

        string? min = null;
        string? max = null;
        foreach (var line in File.ReadLines(path).Where(line => !line.TrimStart().StartsWith('#')))
        {
            foreach (Match match in HeapArgRegex().Matches(line))
            {
                var size = match.Value[4..];
                if (ToMegabytes(size) is null)
                {
                    continue;
                }

                if (match.Value.StartsWith("-Xms", StringComparison.Ordinal))
                {
                    min = size;
                }
                else
                {
                    max = size;
                }
            }
        }

        return (min, max);
    }

    [GeneratedRegex(@"^(\d+)\s*([GgMm])[Bb]?$")]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"(?<!\S)-Xm[sx]\S*")]
    private static partial Regex HeapArgRegex();
}
