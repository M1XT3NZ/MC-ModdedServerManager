using System.IO;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

/// <summary>
/// Reads and writes the settings a pack's start files keep (memory, restart loop, "press any key"), in whichever file
/// that kind of pack uses. Files are only written when something changes, and everything else in them is kept.
/// </summary>
public static partial class LaunchPreparer
{
    /// <summary>The memory the pack's own files set, to take over on the first start under the manager.</summary>
    public static (string? Min, string? Max) ReadMemory(string root, LaunchAnalysis analysis)
    {
        try
        {
            switch (analysis.Memory)
            {
                case MemorySource.UserJvmArgs:
                    return JavaMemory.ReadUserJvmArgs(ScriptDirectory(root, analysis));
                case MemorySource.VariablesTxt:
                    return FromFlags(LaunchAnalyzer.ReadVariables(Path.Combine(root, "variables.txt")).GetValueOrDefault("JAVA_ARGS"));
                case MemorySource.ServerStarterYaml:
                    var yaml = ReadIfExists(Path.Combine(root, "server-setup-config.yaml"));
                    return (Normalize(YamlValue(yaml, "minRam")), Normalize(YamlValue(yaml, "maxRam")));
                case MemorySource.SettingsScript:
                    var settings = LaunchAnalyzer.ReadVariables(Path.Combine(root, "settings.bat"), batchSet: true);
                    return (Normalize(settings.GetValueOrDefault("MIN_RAM")), Normalize(settings.GetValueOrDefault("MAX_RAM")));
                case MemorySource.Manager when analysis.Script is not null:
                    // "java -Xmx8G -jar server.jar": what the script would have used.
                    return FromFlags(ReadIfExists(Path.Combine(root, analysis.Script)));
                default:
                    return (null, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    /// <summary>Writes the profile's memory and the manager's settings into the pack's files. Returns what changed.</summary>
    public static IReadOnlyList<string> Prepare(string root, LaunchAnalysis analysis, ServerProfile profile)
    {
        var changes = new List<string>();
        var memory = $"{profile.JavaMemoryMin}–{profile.JavaMemoryMax}";
        switch (analysis.Memory)
        {
            case MemorySource.UserJvmArgs when JavaMemory.SyncUserJvmArgs(profile, ScriptDirectory(root, analysis)):
                changes.Add($"Memory set to {memory} in user_jvm_args.txt.");
                break;
            case MemorySource.VariablesTxt:
                var path = Path.Combine(root, "variables.txt");
                var variables = LaunchAnalyzer.ReadVariables(path);
                var javaArgs = WithMemory(variables.GetValueOrDefault("JAVA_ARGS") ?? string.Empty, profile);
                var updates = new Dictionary<string, string>
                {
                    ["JAVA_ARGS"] = $"\"{javaArgs}\"",
                    // The manager restarts the server itself, and nobody is there to press a key.
                    ["RESTART"] = "false",
                    ["WAIT_FOR_USER_INPUT"] = "false"
                };
                if (UpdateLines(path, updates, (line, key) => line.StartsWith(key + "=", StringComparison.Ordinal), (key, value) => $"{key}={value}"))
                {
                    changes.Add($"variables.txt updated: memory {memory}, the script's own restart and \"press any key\" turned off.");
                }

                break;
            case MemorySource.ServerStarterYaml:
                var yamlPath = Path.Combine(root, "server-setup-config.yaml");
                var yamlUpdates = new Dictionary<string, string>
                {
                    ["maxRam"] = profile.JavaMemoryMax,
                    ["minRam"] = profile.JavaMemoryMin,
                    ["autoRestart"] = "false"
                };
                if (UpdateLines(yamlPath, yamlUpdates, (line, key) => line.TrimStart().StartsWith(key + ":", StringComparison.Ordinal),
                        (key, value) => $"{key}: {value}", keepIndent: true))
                {
                    changes.Add($"server-setup-config.yaml updated: memory {memory}, autoRestart off.");
                }

                break;
            case MemorySource.SettingsScript:
                var settingsPath = Path.Combine(root, "settings.bat");
                var settingsUpdates = new Dictionary<string, string>
                {
                    ["MIN_RAM"] = ToMegabyteText(profile.JavaMemoryMin),
                    ["MAX_RAM"] = ToMegabyteText(profile.JavaMemoryMax)
                };
                if (UpdateLines(settingsPath, settingsUpdates,
                        (line, key) => line.TrimStart().StartsWith($"set {key}=", StringComparison.OrdinalIgnoreCase),
                        (key, value) => $"set {key}={value}"))
                {
                    changes.Add($"Memory set to {memory} in settings.bat.");
                }

                break;
        }

        return changes;
    }

    private static string ScriptDirectory(string root, LaunchAnalysis analysis) =>
        analysis.Script is not null && Path.GetDirectoryName(Path.Combine(root, analysis.Script)) is { } directory ? directory : root;

    /// <summary>Replaces -Xms/-Xmx in a flag list, keeping every other flag.</summary>
    public static string WithMemory(string flags, ServerProfile profile)
    {
        var kept = flags.Trim().Trim('"').Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(flag => !flag.StartsWith("-Xms", StringComparison.Ordinal) && !flag.StartsWith("-Xmx", StringComparison.Ordinal));
        return string.Join(' ', new[] { $"-Xmx{profile.JavaMemoryMax}", $"-Xms{profile.JavaMemoryMin}" }.Concat(kept));
    }

    private static (string? Min, string? Max) FromFlags(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var min = MinFlag().Match(text);
        var max = MaxFlag().Match(text);
        return (min.Success ? Normalize(min.Groups[1].Value) : null, max.Success ? Normalize(max.Groups[1].Value) : null);
    }

    /// <summary>"6024M", "4g", "4096" → a value JavaMemory accepts, or null.</summary>
    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim().Trim('"').ToUpperInvariant();
        if (value.All(char.IsDigit))
        {
            value += "M";
        }

        return JavaMemory.ToMegabytes(value) is > 0 ? value : null;
    }

    private static string ToMegabyteText(string value) => $"{JavaMemory.ToMegabytes(value)}M";

    private static string? YamlValue(string yaml, string key)
    {
        var match = Regex.Match(yaml, $@"^\s*{key}:\s*(?<value>\S+)", RegexOptions.Multiline);
        return match.Success ? match.Groups["value"].Value : null;
    }

    /// <summary>Rewrites the lines matching each key; returns false (and leaves the file alone) when nothing changes.</summary>
    private static bool UpdateLines(
        string path,
        IReadOnlyDictionary<string, string> updates,
        Func<string, string, bool> matches,
        Func<string, string, string> format,
        bool keepIndent = false)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var text = File.ReadAllText(path);
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(newline).ToList();
        var changed = false;
        foreach (var (key, value) in updates)
        {
            var index = lines.FindIndex(line => !line.TrimStart().StartsWith('#') && matches(line, key));
            if (index < 0)
            {
                continue;
            }

            var indent = keepIndent ? lines[index][..(lines[index].Length - lines[index].TrimStart().Length)] : string.Empty;
            var replacement = indent + format(key, value);
            if (lines[index] != replacement)
            {
                lines[index] = replacement;
                changed = true;
            }
        }

        if (changed)
        {
            File.WriteAllText(path, string.Join(newline, lines));
        }

        return changed;
    }

    private static string ReadIfExists(string path) => File.Exists(path) ? File.ReadAllText(path) : string.Empty;

    [GeneratedRegex(@"-Xms(\S+)")]
    private static partial Regex MinFlag();

    [GeneratedRegex(@"-Xmx(\S+)")]
    private static partial Regex MaxFlag();
}
