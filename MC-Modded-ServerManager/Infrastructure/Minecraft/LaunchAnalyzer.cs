using System.IO;
using System.Text.RegularExpressions;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Minecraft;

/// <summary>What kind of start a server folder uses. Each kind is handled differently before launch.</summary>
public enum LaunchKind
{
    /// <summary>No start script or server jar found.</summary>
    NoLaunchFiles,

    /// <summary>A server jar the manager starts itself (Fabric, Quilt, old Forge, vanilla).</summary>
    Jar,

    /// <summary>A script that only runs Java with Forge/NeoForge's argument files (run.bat). Java is started directly.</summary>
    ForgeArgsFiles,

    /// <summary>A script that only runs <c>java ... -jar x.jar</c>. The jar is started directly with the manager's memory.</summary>
    SimpleJar,

    /// <summary>Scripts that read <c>XYZ_JAVA</c>/<c>XYZ_RESTART</c> environment variables (All the Mods and its forks).</summary>
    EnvironmentScript,

    /// <summary>ServerPackCreator: start.bat → start.ps1, settings in variables.txt.</summary>
    ServerPackCreator,

    /// <summary>ServerStarter: downloads the pack on first start, settings in server-setup-config.yaml.</summary>
    ServerStarter,

    /// <summary>Older FTB-style scripts with memory in settings.bat (SkyFactory 4).</summary>
    SettingsScript,

    /// <summary>A script the manager runs as it is.</summary>
    CustomScript,

    /// <summary>FTB server packs: only a downloader for FTB's installer, which must be run once by hand.</summary>
    FtbInstaller
}

/// <summary>Where the memory setting of a server lives.</summary>
public enum MemorySource
{
    /// <summary>The manager passes -Xms/-Xmx itself.</summary>
    Manager,
    UserJvmArgs,
    VariablesTxt,
    ServerStarterYaml,
    SettingsScript,

    /// <summary>Set inside a script the manager can't change safely.</summary>
    NotManaged
}

public enum RestartBehavior
{
    /// <summary>The script ends when Java exits (possibly after "pause").</summary>
    None,

    /// <summary>The script would restart Java, but the manager turns that off before starting.</summary>
    TurnedOff,

    /// <summary>The script restarts Java and has no setting for it. Stop/Restart still work (the script is paused first).</summary>
    Always
}

/// <summary>Runs a modloader installer once before the first start, when the script expects an installed loader.</summary>
public sealed record LaunchInstallStep(string InstallerJar, string Reason);

/// <summary>Start Java directly instead of the script. Arguments are relative to the server folder.</summary>
public sealed record DirectLaunch(IReadOnlyList<string> JvmArguments, IReadOnlyList<string> MainArguments, bool MemoryFromProfile);

public sealed class LaunchAnalysis
{
    public LaunchKind Kind { get; init; }

    /// <summary>One line for the UI, e.g. "ServerPackCreator start script (NeoForge 21.1.172)".</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Start script relative to the server folder, when one is used.</summary>
    public string? Script { get; init; }

    /// <summary>Server jar relative to the server folder (Jar kind).</summary>
    public string? Jar { get; init; }

    public MemorySource Memory { get; init; }

    /// <summary>File holding the memory setting, relative to the server folder.</summary>
    public string? MemoryFile { get; init; }

    public RestartBehavior Restart { get; init; }

    /// <summary>Environment variables to set when starting the script. "{java}" is replaced by the Java path.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    public DirectLaunch? Direct { get; init; }

    public LaunchInstallStep? Install { get; init; }

    /// <summary>The first start downloads things (loader, mods, Java) and needs internet; it can take several minutes.</summary>
    public bool DownloadsOnStart { get; init; }

    /// <summary>Questions the script may ask while starting.</summary>
    public IReadOnlyList<string> Questions { get; init; } = [];

    /// <summary>Answers the manager types for the script right after starting (e.g. "Yes").</summary>
    public IReadOnlyList<string> AutoAnswers { get; init; } = [];

    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool CanStart => Kind switch
    {
        LaunchKind.FtbInstaller => false,
        LaunchKind.NoLaunchFiles => Install is not null,
        _ => true
    };
}

/// <summary>
/// Reads a server folder's start files and works out how that pack starts. The kinds come from a survey of the server
/// packs of the most popular CurseForge modpacks: ServerPackCreator, All the Mods style, plain Forge run.bat, ServerStarter,
/// FTB installers, settings.bat scripts and simple "java -jar" scripts cover nearly all of them.
/// </summary>
public static partial class LaunchAnalyzer
{
    private static readonly string[] ScriptExtensions = [".bat", ".cmd"];

    // Helper scripts that are never the start script.
    private static readonly string[] HelperScripts = ["install", "settings", "install_java", "variables"];

    public static LaunchAnalysis Analyze(ServerProfile profile)
    {
        var root = profile.ServerRootFolder;
        if (!profile.UseStartupScript && !string.IsNullOrWhiteSpace(profile.ServerJarPath) &&
            File.Exists(ServerFolderInspector.Resolve(root, profile.ServerJarPath)))
        {
            return JarLaunch(root, profile.ServerJarPath);
        }

        return Analyze(root, profile.UseStartupScript ? profile.StartupScriptPath : null);
    }

    /// <summary>Analyzes <paramref name="root"/>, preferring <paramref name="preferredScript"/> when it exists.</summary>
    public static LaunchAnalysis Analyze(string root, string? preferredScript = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return new LaunchAnalysis { Kind = LaunchKind.NoLaunchFiles, Title = "The server folder does not exist." };
        }

        try
        {
            return AnalyzeCore(root, preferredScript);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LaunchAnalysis
            {
                Kind = LaunchKind.CustomScript,
                Title = "Start files could not be read.",
                Script = preferredScript,
                Warnings = [ex.Message]
            };
        }
    }

    /// <summary>The start script for a folder, relative to it, or null.</summary>
    public static string? FindStartScript(string root) => Analyze(root).Script;

    private static LaunchAnalysis AnalyzeCore(string root, string? preferredScript)
    {
        string File_(string name) => Path.Combine(root, name);

        // ServerPackCreator: variables.txt next to start.ps1 (start.bat only launches start.ps1).
        if (File.Exists(File_("variables.txt")) && File.Exists(File_("start.ps1")))
        {
            return ServerPackCreator(root);
        }

        // ServerStarter: the yaml holds memory, restart and the pack to download.
        if (File.Exists(File_("server-setup-config.yaml")))
        {
            return ServerStarter(root);
        }

        var scripts = Directory.EnumerateFiles(root)
            .Where(path => ScriptExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
            .Select(path => Path.GetFileName(path))
            .ToList();
        var preferred = preferredScript is not null && File.Exists(ServerFolderInspector.Resolve(root, preferredScript)) &&
                        ScriptExtensions.Contains(Path.GetExtension(preferredScript).ToLowerInvariant())
            ? Path.GetRelativePath(root, ServerFolderInspector.Resolve(root, preferredScript))
            : null;
        var startScripts = scripts
            .Where(name => !HelperScripts.Any(helper => Path.GetFileNameWithoutExtension(name).StartsWith(helper, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(ScriptRank)
            .ToList();

        var candidates = (preferred is null ? startScripts : [preferred, .. startScripts.Where(name => !name.Equals(preferred, StringComparison.OrdinalIgnoreCase))]).ToList();
        LaunchAnalysis? missingJar = null;
        foreach (var candidate in candidates)
        {
            var analysis = AnalyzeScript(root, candidate);
            if (analysis is not null)
            {
                return analysis;
            }

            missingJar ??= new LaunchAnalysis { Script = candidate };
        }

        var script = missingJar?.Script;
        if (script is not null && FindInstaller(root) is { } loaderInstaller)
        {
            // The scripts run a jar the modloader installer creates (or the installer writes run.bat): install, then look again.
            return new LaunchAnalysis
            {
                Kind = LaunchKind.NoLaunchFiles,
                Title = "Modloader not installed yet",
                Script = script,
                Memory = MemorySource.NotManaged,
                Install = new LaunchInstallStep(loaderInstaller, "the start script needs the installed modloader"),
                Notes = [$"Before the first start the manager runs {loaderInstaller}, then works out the start again."]
            };
        }

        if (script is not null)
        {
            return CustomScript(root, script, ReadText(File_(script)));
        }

        if (script is null)
        {
            if (scripts.FirstOrDefault(name => ReadText(File_(name)).Contains("FTB-Server-Installer", StringComparison.OrdinalIgnoreCase)) is { } ftb)
            {
                return new LaunchAnalysis
                {
                    Kind = LaunchKind.FtbInstaller,
                    Title = "FTB server installer",
                    Script = ftb,
                    Memory = MemorySource.NotManaged,
                    Warnings =
                    [
                        $"This pack only contains a downloader for FTB's server installer. Run {ftb} in the server folder, run the installer it downloads, then use Detect again."
                    ]
                };
            }

            var jar = ServerFolderInspector.FindServerJar(root);
            if (jar is not null)
            {
                return JarLaunch(root, jar);
            }

            var installer = FindInstaller(root);
            return new LaunchAnalysis
            {
                Kind = LaunchKind.NoLaunchFiles,
                Title = installer is not null ? "Modloader not installed yet" : "No start script or server jar",
                Memory = MemorySource.NotManaged,
                Install = installer is not null ? new LaunchInstallStep(installer, "there is no start script yet") : null,
                Notes = installer is not null ? [$"Before the first start the manager runs {installer}, then works out the start again."] : [],
                Warnings = installer is not null
                    ? []
                    : ["This folder has no start script and no server jar. Install the pack under Modpack Updates, which installs the modloader too."]
            };
        }

        return CustomScript(root, script, ReadText(File_(script)));
    }

    /// <summary>The analysis of one start script, or null when it runs a jar that doesn't exist (yet).</summary>
    private static LaunchAnalysis? AnalyzeScript(string root, string script)
    {
        string File_(string name) => Path.Combine(root, name);
        var text = ReadText(File_(script));

        // All the Mods and its forks: "To disable automatic restarts, set an environment variable named ATM10_RESTART to false."
        var javaVariable = JavaVariable().Match(text);
        var restartVariable = RestartVariable().Match(text);
        if (javaVariable.Success || restartVariable.Success)
        {
            return EnvironmentScript(root, script, text, javaVariable, restartVariable);
        }

        // SkyFactory 4 style: "call settings.bat" with MIN_RAM/MAX_RAM.
        if (CallsSettings().IsMatch(text) && File.Exists(File_("settings.bat")))
        {
            return SettingsScript(root, script, text);
        }

        if (ParseSimpleScript(text) is { } simple)
        {
            if (simple.ArgsFiles)
            {
                return ForgeArgsFiles(root, script, text, simple);
            }

            if (simple.Jar is not null)
            {
                return File.Exists(File_(simple.Jar)) ? SimpleJar(root, script, simple) : null;
            }
        }

        return CustomScript(root, script, text);
    }

    private static int ScriptRank(string name) => Path.GetFileNameWithoutExtension(name).ToLowerInvariant() switch
    {
        "startserver" or "start_server" or "serverstart" => 0,
        "start" => 1,
        "run" => 2,
        _ when name.Contains("setup", StringComparison.OrdinalIgnoreCase) => 3,
        _ => 4
    };

    private static LaunchAnalysis JarLaunch(string root, string jar) => new()
    {
        Kind = LaunchKind.Jar,
        Title = $"Server jar {Path.GetFileName(jar)}",
        Jar = jar,
        Memory = MemorySource.Manager,
        Restart = RestartBehavior.None,
        Notes = ["The manager starts Java itself with the memory and arguments from Server Settings."]
    };

    private static LaunchAnalysis ServerPackCreator(string root)
    {
        var variables = ReadVariables(Path.Combine(root, "variables.txt"));
        var loader = $"{variables.GetValueOrDefault("MODLOADER")} {variables.GetValueOrDefault("MODLOADER_VERSION")}".Trim();
        var script = File.Exists(Path.Combine(root, "start.bat")) ? "start.bat" : "start.ps1";
        var notes = new List<string>
        {
            "Settings live in variables.txt. Before each start the manager sets the memory (JAVA_ARGS), its Java (JAVA), and turns off the script's own restart (RESTART) and its \"press any key\" (WAIT_FOR_USER_INPUT)."
        };
        var answers = new List<string>();
        var questions = new List<string>();
        if (root.Contains(' '))
        {
            // start.ps1 asks "Are you sure you want to continue? (Yes/No)" when the path has spaces.
            answers.Add("Yes");
            notes.Add("The script asks whether to continue because the folder path contains spaces; the manager answers Yes.");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.ServerPackCreator,
            Title = $"ServerPackCreator start script{(loader.Length > 0 ? $" ({loader}, Minecraft {variables.GetValueOrDefault("MINECRAFT_VERSION")})" : string.Empty)}",
            Script = script,
            Memory = MemorySource.VariablesTxt,
            MemoryFile = "variables.txt",
            Restart = RestartBehavior.TurnedOff,
            DownloadsOnStart = true,
            AutoAnswers = answers,
            Questions = questions,
            Notes = notes
        };
    }

    private static LaunchAnalysis ServerStarter(string root)
    {
        var script = new[] { "startserver.bat", "start.bat", "startserver.cmd" }.FirstOrDefault(name => File.Exists(Path.Combine(root, name)));
        var warnings = new List<string>();
        if (script is null)
        {
            warnings.Add("server-setup-config.yaml was found, but no Windows start script for ServerStarter.");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.ServerStarter,
            Title = "ServerStarter (downloads the pack on first start)",
            Script = script,
            Memory = MemorySource.ServerStarterYaml,
            MemoryFile = "server-setup-config.yaml",
            Restart = RestartBehavior.TurnedOff,
            DownloadsOnStart = true,
            Notes =
            [
                "The first start downloads the modloader and every mod of the pack, which can take a while.",
                "Memory is set in server-setup-config.yaml (maxRam/minRam); the manager writes it there and turns off autoRestart."
            ],
            Warnings = warnings
        };
    }

    private static LaunchAnalysis EnvironmentScript(string root, string script, string text, Match javaVariable, Match restartVariable)
    {
        var environment = new Dictionary<string, string>();
        if (javaVariable.Success)
        {
            environment[javaVariable.Groups["name"].Value] = "{java}";
        }

        if (restartVariable.Success)
        {
            environment[restartVariable.Groups["name"].Value] = "false";
        }

        var argsFile = text.Contains("user_jvm_args.txt", StringComparison.OrdinalIgnoreCase);
        var notes = new List<string>();
        if (environment.Count > 0)
        {
            notes.Add($"The script reads {string.Join(" and ", environment.Keys)}; the manager sets {(restartVariable.Success ? "its Java and turns its own restart off" : "its Java")}.");
        }

        if (text.Contains("installer", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add("The first start installs the modloader.");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.EnvironmentScript,
            Title = $"{Path.GetFileName(script)} with settings in environment variables",
            Script = script,
            Memory = argsFile ? MemorySource.UserJvmArgs : MemorySource.NotManaged,
            MemoryFile = argsFile ? "user_jvm_args.txt" : null,
            Restart = restartVariable.Success ? RestartBehavior.TurnedOff : DetectRestart(text),
            Environment = environment,
            DownloadsOnStart = text.Contains("http", StringComparison.OrdinalIgnoreCase),
            Questions = FindQuestions(text),
            Notes = notes,
            Warnings = argsFile ? [] : ["Memory is set inside the script; change it there."]
        };
    }

    private static LaunchAnalysis SettingsScript(string root, string script, string text)
    {
        var settings = ReadVariables(Path.Combine(root, "settings.bat"), batchSet: true);
        LaunchInstallStep? install = null;
        if (settings.TryGetValue("SERVER_JAR", out var serverJar) && !File.Exists(Path.Combine(root, serverJar)) &&
            settings.TryGetValue("INSTALL_JAR", out var installJar) && File.Exists(Path.Combine(root, installJar)))
        {
            install = new LaunchInstallStep(installJar, $"{serverJar} is missing");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.SettingsScript,
            Title = $"{Path.GetFileName(script)} with settings.bat",
            Script = script,
            Memory = settings.ContainsKey("MAX_RAM") ? MemorySource.SettingsScript : MemorySource.NotManaged,
            MemoryFile = "settings.bat",
            Restart = DetectRestart(text),
            Install = install,
            Questions = FindQuestions(text),
            Notes = ["Memory is set in settings.bat (MIN_RAM/MAX_RAM); the manager writes it there."]
        };
    }

    private static LaunchAnalysis ForgeArgsFiles(string root, string script, string text, SimpleScript simple)
    {
        var argsFile = simple.MainArguments.FirstOrDefault(arg => arg.StartsWith("@libraries", StringComparison.OrdinalIgnoreCase));
        LaunchInstallStep? install = null;
        var warnings = new List<string>();
        if (argsFile is not null && !File.Exists(Path.Combine(root, argsFile[1..])))
        {
            if (FindInstaller(root) is { } installer)
            {
                install = new LaunchInstallStep(installer, "the modloader is not installed yet");
            }
            else
            {
                warnings.Add($"{argsFile[1..]} is missing and there is no installer jar: the modloader isn't installed.");
            }
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.ForgeArgsFiles,
            Title = $"Forge/NeoForge {Path.GetFileName(script)}",
            Script = script,
            Memory = MemorySource.UserJvmArgs,
            MemoryFile = "user_jvm_args.txt",
            Restart = RestartBehavior.None,
            Direct = new DirectLaunch(simple.JvmArguments, [.. simple.MainArguments, "nogui"], MemoryFromProfile: false),
            Install = install,
            Notes = DetectRestart(text) == RestartBehavior.Always
                ? ["The manager starts Java with the script's argument files itself, so the script's restart loop doesn't run."]
                : ["The manager starts Java with the script's argument files itself."],
            Warnings = warnings
        };
    }

    private static LaunchAnalysis SimpleJar(string root, string script, SimpleScript simple)
    {
        var notes = new List<string> { $"The script only runs {simple.Jar}, so the manager starts it itself with the memory from Server Settings." };
        if (simple.MisplacedArguments)
        {
            notes.Add("The script puts its memory flags after -jar, where Java ignores them; the manager passes memory correctly.");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.SimpleJar,
            Title = $"{Path.GetFileName(script)} running {simple.Jar}",
            Script = script,
            Jar = simple.Jar,
            Memory = MemorySource.Manager,
            Restart = RestartBehavior.None,
            Direct = new DirectLaunch(simple.JvmArguments, ["-jar", simple.Jar!, .. simple.ServerArguments.DefaultIfEmpty("nogui")], MemoryFromProfile: true),
            Notes = notes
        };
    }

    private static LaunchAnalysis CustomScript(string root, string script, string text)
    {
        var argsFile = text.Contains("user_jvm_args.txt", StringComparison.OrdinalIgnoreCase);
        var restart = DetectRestart(text);
        var notes = new List<string> { "The manager runs this script as it is." };
        var warnings = new List<string>();
        if (restart == RestartBehavior.Always)
        {
            notes.Add("It can restart Java when Java exits. Stop and Restart still work: the manager pauses the script first.");
        }

        if (!argsFile)
        {
            warnings.Add("Memory is set inside the script, so the setting in Server Settings has no effect. Change it in the script.");
        }

        if (JavaOverride().IsMatch(text))
        {
            notes.Add("The script can download or choose its own Java instead of the one set in Server Settings.");
        }

        return new LaunchAnalysis
        {
            Kind = LaunchKind.CustomScript,
            Title = $"Custom script {Path.GetFileName(script)}",
            Script = script,
            Memory = argsFile ? MemorySource.UserJvmArgs : MemorySource.NotManaged,
            MemoryFile = argsFile ? "user_jvm_args.txt" : null,
            Restart = restart,
            DownloadsOnStart = Downloads().IsMatch(text),
            Questions = FindQuestions(text),
            Notes = notes,
            Warnings = warnings
        };
    }

    private sealed record SimpleScript(
        IReadOnlyList<string> JvmArguments,
        IReadOnlyList<string> MainArguments,
        IReadOnlyList<string> ServerArguments,
        string? Jar,
        bool ArgsFiles,
        bool MisplacedArguments);

    /// <summary>
    /// A script whose only real work is one "java ..." line (plus echo, title, pause, timeout and a restart loop). Anything
    /// else (downloads, PowerShell, if/call, variables in the java line) makes it a custom script that must run as is.
    /// </summary>
    private static SimpleScript? ParseSimpleScript(string text)
    {
        string? javaLine = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('@');
            if (line.Length == 0 || line.StartsWith("::") || line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("rem", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lower = line.ToLowerInvariant();
            if (lower.StartsWith("java ") || lower.StartsWith("\"java\" ") || lower.StartsWith("java.exe "))
            {
                if (javaLine is not null)
                {
                    return null;
                }

                javaLine = line;
                continue;
            }

            if (Harmless().IsMatch(line))
            {
                continue;
            }

            return null;
        }

        if (javaLine is null || javaLine.Contains('%') && !javaLine.Contains("%*"))
        {
            return null;
        }

        var tokens = Tokenize(javaLine).Skip(1).Where(token => token != "%*").ToList();
        var jvm = new List<string>();
        var main = new List<string>();
        var server = new List<string>();
        string? jar = null;
        var misplaced = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (jar is not null)
            {
                // After -jar x.jar everything goes to the server; memory flags there are a mistake Java ignores.
                if (token.StartsWith("-Xm", StringComparison.Ordinal) || token.StartsWith("-XX", StringComparison.Ordinal) || token.StartsWith("-D", StringComparison.Ordinal))
                {
                    misplaced = true;
                    continue;
                }

                server.Add(token);
                continue;
            }

            if (token == "-jar" && i + 1 < tokens.Count)
            {
                jar = tokens[++i];
                continue;
            }

            if (token.StartsWith('@'))
            {
                main.Add(token);
                continue;
            }

            if (token.Equals("nogui", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Memory comes from the profile or user_jvm_args.txt; "-server" is a no-op on modern Java.
            if (token.StartsWith("-Xm", StringComparison.Ordinal) || token == "-server")
            {
                continue;
            }

            jvm.Add(token);
        }

        var argsFiles = main.Any(arg => arg.Contains("win_args.txt", StringComparison.OrdinalIgnoreCase) || arg.Contains("unix_args.txt", StringComparison.OrdinalIgnoreCase));
        if (argsFiles)
        {
            return new SimpleScript(jvm, main, server, null, true, misplaced);
        }

        return jar is null || main.Count > 0 ? null : new SimpleScript(jvm, [], server, jar, false, misplaced);
    }

    private static IEnumerable<string> Tokenize(string line)
    {
        foreach (Match match in Token().Matches(line))
        {
            yield return match.Value.Trim('"');
        }
    }

    private static RestartBehavior DetectRestart(string text)
    {
        // A "goto label" after the label it jumps to is a loop. Labels can't be resolved perfectly, but scripts that
        // restart Java always jump back to before the java line.
        var lines = text.Split('\n').Select(line => line.Trim()).ToList();
        var labels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var javaLine = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith(':') && !lines[i].StartsWith("::") && lines[i].Length > 1)
            {
                labels[lines[i][1..].Split(' ')[0]] = i;
            }

            if (javaLine < 0 && JavaRun().IsMatch(lines[i]))
            {
                javaLine = i;
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var match = Goto().Match(lines[i]);
            if (match.Success && labels.TryGetValue(match.Groups["label"].Value, out var target) &&
                target < i && javaLine > target && javaLine < i &&
                !lines.Skip(javaLine + 1).Take(i - javaLine - 1).Any(line => line.StartsWith("exit", StringComparison.OrdinalIgnoreCase)))
            {
                return RestartBehavior.Always;
            }
        }

        return text.Contains("while ($true)", StringComparison.OrdinalIgnoreCase) ? RestartBehavior.Always : RestartBehavior.None;
    }

    private static List<string> FindQuestions(string text)
    {
        var questions = new List<string>();
        foreach (Match match in Choice().Matches(text))
        {
            questions.Add(match.Groups["text"].Value.Trim());
        }

        foreach (Match match in SetPrompt().Matches(text))
        {
            questions.Add(match.Groups["text"].Value.Trim().Trim('"'));
        }

        return questions.Where(question => question.Length > 0).Distinct().ToList();
    }

    private static string? FindInstaller(string root) =>
        Directory.EnumerateFiles(root, "*installer*.jar")
            .Select(Path.GetFileName)
            .FirstOrDefault(name => name is not null && (name.StartsWith("forge", StringComparison.OrdinalIgnoreCase) || name.StartsWith("neoforge", StringComparison.OrdinalIgnoreCase)));

    /// <summary>KEY=value lines (variables.txt), or "set KEY=value" lines with <paramref name="batchSet"/>.</summary>
    public static Dictionary<string, string> ReadVariables(string path, bool batchSet = false)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return values;
        }

        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (batchSet)
            {
                if (!line.StartsWith("set ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                line = line[4..].Trim().Trim('"');
            }

            if (line.StartsWith('#') || !line.Contains('='))
            {
                continue;
            }

            var separator = line.IndexOf('=');
            values[line[..separator].Trim()] = line[(separator + 1)..].Trim().Trim('"');
        }

        return values;
    }

    private static string ReadText(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length < 512_000 ? File.ReadAllText(path) : string.Empty;
    }

    [GeneratedRegex(@"if\s+not\s+defined\s+(?<name>[A-Za-z0-9_]+_JAVA(?:_PATH)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex JavaVariable();

    [GeneratedRegex(@"%(?<name>[A-Za-z0-9_]+_(?:AUTO_)?RESTART)%", RegexOptions.IgnoreCase)]
    private static partial Regex RestartVariable();

    [GeneratedRegex(@"^\s*call\s+""?settings\.bat", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex CallsSettings();

    // Lines a simple script may contain besides the java line.
    [GeneratedRegex(@"^(echo\b.*|title\b.*|pause\b.*|timeout\b.*|cls|color\b.*|setlocal\b.*|endlocal|exit\b.*|goto\b.*|:[A-Za-z0-9_]+.*|set\s+/a\s.*|set\s+[A-Za-z0-9_]+=[^%]*|cd\s+/d\s+""?%~dp0""?|cd\s+""?%~dp0""?|pushd\s+""?%~dp0""?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Harmless();

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex Token();

    [GeneratedRegex(@"^goto\s+:?(?<label>[A-Za-z0-9_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Goto();

    [GeneratedRegex(@"(^|\s|"")(java|%[A-Za-z0-9_]*JAVA[A-Za-z0-9_]*%|!JAVAFILE!)(\.exe)?""?\s+.*(-jar|@)", RegexOptions.IgnoreCase)]
    private static partial Regex JavaRun();

    [GeneratedRegex(@"CHOICE\b[^\r\n]*?/M\s+""(?<text>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Choice();

    // "set /p ANSWER=Question?" but not "set /p JAVA=<java.txt" (reads a file).
    [GeneratedRegex(@"set\s+/p\s+""?[A-Za-z0-9_]+=(?<text>[^<\r\n][^\r\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex SetPrompt();

    [GeneratedRegex(@"set\s+""?JAVA=|java\.txt|graalvm|jabba|adoptium|install_java", RegexOptions.IgnoreCase)]
    private static partial Regex JavaOverride();

    [GeneratedRegex(@"curl|bitsadmin|Invoke-WebRequest|https?://", RegexOptions.IgnoreCase)]
    private static partial Regex Downloads();
}
