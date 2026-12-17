using System.IO;
using System.Security.Cryptography;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

/// <summary>What <see cref="ServerFolderInspector.DetectLaunch"/> found in a server folder.</summary>
public sealed record LaunchDetection(string? StartupScript, string? ServerJar, bool LooksLikeServer)
{
    public bool Found => StartupScript is not null || ServerJar is not null;

    public string Describe() => StartupScript is not null
        ? $"Found startup script {StartupScript}."
        : ServerJar is not null
            ? $"Found server jar {ServerJar}."
            : LooksLikeServer
                ? "This looks like a server folder, but no startup script or server jar was found."
                : "No server files found in this folder.";
}

/// <summary>Reads and adjusts files in a Minecraft server folder: launch files, server.properties and eula.txt.</summary>
public static class ServerFolderInspector
{
    private static readonly string[] UnixScripts = ["startserver.sh", "start.sh", "run.sh"];

    // Launcher jars produced by the modloader installers, best first.
    private static readonly string[] KnownJars = ["fabric-server-launch.jar", "quilt-server-launch.jar", "server.jar", "minecraft_server.jar"];

    /// <summary>Finds the best way to launch the server in <paramref name="root"/>. Paths are relative to it.</summary>
    public static LaunchDetection DetectLaunch(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return new LaunchDetection(null, null, false);
        }

        var looksLikeServer = File.Exists(Path.Combine(root, "server.properties")) ||
                              File.Exists(Path.Combine(root, "eula.txt")) ||
                              Directory.Exists(Path.Combine(root, "mods")) ||
                              Directory.Exists(Path.Combine(root, "world"));

        // The analyzer knows the start scripts of the common server pack kinds (start_server.bat, vh-setup.bat, ...).
        var analysis = LaunchAnalyzer.Analyze(root);
        var script = analysis.Kind == LaunchKind.Jar ? null : analysis.Script;
        if (script is null && !OperatingSystem.IsWindows())
        {
            script = UnixScripts.FirstOrDefault(name => File.Exists(Path.Combine(root, name)));
        }

        var jar = FindServerJar(root);
        return new LaunchDetection(script, jar, looksLikeServer || script is not null || jar is not null);
    }

    /// <summary>A server jar in <paramref name="root"/> (never an installer), relative to it, or null.</summary>
    public static string? FindServerJar(string root)
    {
        string? jar = KnownJars.FirstOrDefault(name => File.Exists(Path.Combine(root, name)));
        if (jar is null)
        {
            try
            {
                // Forge/NeoForge universal jars (older versions) or any other single server jar; never an installer.
                jar = Directory.EnumerateFiles(root, "*.jar", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName)
                    .Where(name => name is not null && !name.Contains("installer", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(name => name!.StartsWith("forge-", StringComparison.OrdinalIgnoreCase) ||
                                               name.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                jar = null;
            }
        }

        return jar;
    }

    /// <summary>Points the profile at the detected launch files. Returns false when nothing was found.</summary>
    public static bool ApplyLaunch(ServerProfile profile, LaunchDetection detection)
    {
        if (detection.StartupScript is not null)
        {
            profile.UseStartupScript = true;
            profile.StartupScriptPath = detection.StartupScript;
            return true;
        }

        if (detection.ServerJar is not null)
        {
            profile.UseStartupScript = false;
            profile.ServerJarPath = detection.ServerJar;
            return true;
        }

        return false;
    }

    /// <summary>The folder the server runs in, where it reads server.properties and eula.txt.</summary>
    public static string GetServerDirectory(ServerProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.WorkingDirectory))
        {
            return profile.WorkingDirectory;
        }

        if (profile.UseStartupScript && !string.IsNullOrWhiteSpace(profile.StartupScriptPath))
        {
            var script = Resolve(profile.ServerRootFolder, profile.StartupScriptPath);
            return Path.GetDirectoryName(script) ?? profile.ServerRootFolder;
        }

        return profile.ServerRootFolder;
    }

    /// <summary>True when the configured startup script or server jar exists.</summary>
    /// <summary>
    /// True when the server can be started: its start script or jar exists, or the folder holds a modloader installer
    /// the manager runs before the first start.
    /// </summary>
    public static bool HasLaunchTarget(ServerProfile profile)
    {
        var path = profile.UseStartupScript ? profile.StartupScriptPath : profile.ServerJarPath;
        if (!string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(profile.ServerRootFolder) &&
            File.Exists(Resolve(profile.ServerRootFolder, path)))
        {
            return true;
        }

        return LaunchAnalyzer.Analyze(profile).Install is not null;
    }

    public static bool IsEulaAccepted(string serverDirectory)
    {
        try
        {
            var path = Path.Combine(serverDirectory, "eula.txt");
            return File.Exists(path) && File.ReadLines(path)
                .Any(line => line.Replace(" ", string.Empty).Equals("eula=true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void AcceptEula(string serverDirectory)
    {
        Directory.CreateDirectory(serverDirectory);
        File.WriteAllText(Path.Combine(serverDirectory, "eula.txt"), "# Accepted in MC-Modded-ServerManager\neula=true\n");
    }

    public static Dictionary<string, string> ReadProperties(string serverDirectory)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(serverDirectory, "server.properties");
        if (!File.Exists(path))
        {
            return properties;
        }

        foreach (var line in File.ReadLines(path))
        {
            var trimmed = line.TrimStart();
            var separator = trimmed.IndexOf('=');
            if (trimmed.StartsWith('#') || separator <= 0)
            {
                continue;
            }

            properties[trimmed[..separator].Trim()] = trimmed[(separator + 1)..].Trim();
        }

        return properties;
    }

    /// <summary>Sets keys in server.properties, keeping every other line and comment as it was.</summary>
    public static void WriteProperties(string serverDirectory, IReadOnlyDictionary<string, string> values)
    {
        Directory.CreateDirectory(serverDirectory);
        var path = Path.Combine(serverDirectory, "server.properties");
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
        var remaining = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].TrimStart();
            var separator = trimmed.IndexOf('=');
            if (trimmed.StartsWith('#') || separator <= 0)
            {
                continue;
            }

            var key = trimmed[..separator].Trim();
            if (remaining.Remove(key, out var value))
            {
                lines[i] = $"{key}={value}";
            }
        }

        lines.AddRange(remaining.Select(pair => $"{pair.Key}={pair.Value}"));
        File.WriteAllLines(path, lines);
    }

    /// <summary>Copies RCON settings from server.properties into the profile when RCON is enabled there.</summary>
    public static bool ImportRcon(ServerProfile profile, IReadOnlyDictionary<string, string> properties)
    {
        if (!properties.TryGetValue("enable-rcon", out var enabled) || !enabled.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            !properties.TryGetValue("rcon.password", out var password) || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        profile.Rcon.Enabled = true;
        profile.Rcon.Host = "127.0.0.1";
        profile.Rcon.Password = password;
        if (properties.TryGetValue("rcon.port", out var portText) && int.TryParse(portText, out var port))
        {
            profile.Rcon.Port = port;
        }

        return true;
    }

    /// <summary>Turns on RCON in server.properties with a random password and mirrors it in the profile.</summary>
    public static void EnableRcon(ServerProfile profile, IEnumerable<ServerProfile> otherProfiles)
    {
        var port = profile.Rcon.Port > 0 ? profile.Rcon.Port : 25575;
        // Servers running side by side need different RCON ports.
        var taken = otherProfiles.Where(other => other.Id != profile.Id && other.Rcon.Enabled).Select(other => other.Rcon.Port).ToHashSet();
        while (taken.Contains(port))
        {
            port++;
        }

        var password = string.IsNullOrWhiteSpace(profile.Rcon.Password)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()
            : profile.Rcon.Password;

        WriteProperties(GetServerDirectory(profile), new Dictionary<string, string>
        {
            ["enable-rcon"] = "true",
            ["rcon.port"] = port.ToString(),
            ["rcon.password"] = password
        });

        profile.Rcon.Enabled = true;
        profile.Rcon.Host = "127.0.0.1";
        profile.Rcon.Port = port;
        profile.Rcon.Password = password;
    }

    /// <summary>Suggested -Xmx/-Xms for a modded server on this PC, e.g. ("8G", "4G").</summary>
    /// <param name="dedicated">The PC only runs servers, so most of the RAM can go to Minecraft.</param>
    public static (string Max, string Min, long TotalGigabytes) RecommendMemory(bool dedicated = false)
    {
        var totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var totalGb = Math.Max(1, (long)Math.Round(totalBytes / 1024d / 1024d / 1024d));
        // Desktop: half the RAM, as the PC is also used for other things; packs rarely benefit past 12 GB there.
        // Dedicated: everything except ~4 GB for Windows, up to 24 GB (larger heaps mostly make GC pauses longer).
        var max = dedicated
            ? Math.Clamp(totalGb - 4, 4, 24)
            : Math.Clamp(totalGb / 2, 4, 12);
        var min = Math.Max(2, max / 2);
        return ($"{max}G", $"{min}G", totalGb);
    }

    public static string Resolve(string root, string path)
        => Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));
}
