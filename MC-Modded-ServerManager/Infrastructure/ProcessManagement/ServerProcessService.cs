using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

public sealed partial class ServerProcessService : IServerProcessService
{
    private readonly ConcurrentDictionary<Guid, ManagedServerProcess> _processes = new();
    private readonly ConcurrentDictionary<Guid, ServerRuntimeState> _states = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _starting = new();
    private readonly ILogService _logService;
    private readonly IJavaRuntimeService _javaRuntimeService;
    private readonly IRconService _rconService;
    private readonly IServerProfileRepository _profileRepository;
    private readonly RunningServerStore _runningServers;
    private readonly ILogger<ServerProcessService> _logger;

    public ServerProcessService(
        ILogService logService,
        IJavaRuntimeService javaRuntimeService,
        IRconService rconService,
        IServerProfileRepository profileRepository,
        RunningServerStore runningServers,
        ILogger<ServerProcessService> logger)
    {
        _logService = logService;
        _javaRuntimeService = javaRuntimeService;
        _rconService = rconService;
        _profileRepository = profileRepository;
        _runningServers = runningServers;
        _logger = logger;
    }

    public event EventHandler<ServerRuntimeState>? StateChanged;

    public IReadOnlyList<ServerRuntimeState> GetRuntimeStates() => _states.Values.OrderBy(state => state.ServerName).ToList();

    public ServerRuntimeState GetRuntimeState(ServerProfile profile) =>
        _states.GetOrAdd(profile.Id, _ => new ServerRuntimeState
        {
            ServerId = profile.Id,
            ServerName = profile.ServerName,
            Status = ServerStatus.Offline,
            StatusMessage = "Offline"
        });

    public async Task<OperationResult> StartAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_starting.TryAdd(profile.Id, started))
        {
            return OperationResult.Fail("Server is already starting.");
        }

        try
        {
            return await StartCoreAsync(profile, cancellationToken, quiet: false);
        }
        finally
        {
            _starting.TryRemove(profile.Id, out _);
            started.TrySetResult();
        }
    }

    /// <param name="quiet">The manager retrying behind the scenes: state changes are not news for Discord.</param>
    private async Task<OperationResult> StartCoreAsync(ServerProfile profile, CancellationToken cancellationToken, bool quiet)
    {
        if (_processes.TryGetValue(profile.Id, out var existing) && !existing.Process.HasExited)
        {
            return OperationResult.Fail("Server is already running.");
        }

        var validation = ValidateProfile(profile);
        if (!validation.Success)
        {
            return validation;
        }

        try
        {
            SetState(profile, ServerStatus.Starting, "Starting", quiet: quiet);
            await EnsureRconAsync(profile, cancellationToken);
            var useStartupScript = ShouldUseStartupScript(profile);
            var javaRuntime = await _javaRuntimeService.ResolveAsync(profile, cancellationToken);
            var resolvedJava = javaRuntime.Success ? javaRuntime.Value : null;
            var recorded = useStartupScript ? await CheckRecordedLaunchAsync(profile, cancellationToken) : null;
            if (resolvedJava is null && recorded is null)
            {
                if (!useStartupScript)
                {
                    SetState(profile, ServerStatus.Offline, "Start failed", quiet: quiet);
                    return OperationResult.Fail(javaRuntime.Message);
                }

                _logger.LogWarning(
                    "Java resolution failed for {ServerName}; launching startup script without Java environment overrides: {Message}",
                    profile.ServerName,
                    javaRuntime.Message);
                AppendActivity(profile, $"Java runtime could not be resolved ({javaRuntime.Message}). Starting the script with its own Java detection.");
            }

            ProcessStartInfo startInfo;
            LaunchAnalysis? launch = null;
            if (recorded is not null)
            {
                // After the first start, the pack's script is no longer needed: Java runs directly with what it used.
                startInfo = CreateRecordedStartInfo(profile, recorded, resolvedJava);
                AppendActivity(profile, $"Starting Java directly with the command recorded from {recorded.Script}.");
            }
            else
            {
                var analysis = await PrepareLaunchAsync(profile, resolvedJava, cancellationToken);
                if (!analysis.Success || analysis.Value is null)
                {
                    SetState(profile, ServerStatus.Offline, "Start failed", quiet: quiet);
                    return OperationResult.Fail(analysis.Message);
                }

                launch = analysis.Value;
                startInfo = launch.Direct is not null && resolvedJava is not null
                    ? CreateDirectStartInfo(profile, launch, launch.Direct, resolvedJava)
                    : CreateStartInfo(profile, resolvedJava, launch);
            }

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                SetState(profile, ServerStatus.Offline, "Failed to start", quiet: quiet);
                return OperationResult.Fail("Process failed to start.");
            }

            foreach (var answer in launch?.AutoAnswers ?? [])
            {
                // Read by the script's question when it comes; harmless if it doesn't.
                try
                {
                    await process.StandardInput.WriteLineAsync(answer);
                }
                catch (IOException) when (process.HasExited)
                {
                    break;
                }
            }

            // A restart after a crash (and the quiet retry of a start) keeps the restart schedule on its times.
            var startedAt = DateTimeOffset.UtcNow;
            var crashRestart = _crashRestarts.TryRemove(profile.Id, out _);
            if (!crashRestart && !quiet)
            {
                _startupCrashes.TryRemove(profile.Id, out _);
            }

            var keepScheduleAnchor = crashRestart || quiet;
            var scheduleAnchor = keepScheduleAnchor && GetRuntimeState(profile).ScheduleAnchor is { } anchor ? anchor : startedAt;
            var managed = new ManagedServerProcess(process, profile)
            {
                RecordedStart = recorded is not null,
                // A script run: once the server is ready, copy the Java command it used for later starts.
                RecordWhenReady = recorded is null && useStartupScript && ProcessTree.IsScriptWrapper(process)
            };
            _processes[profile.Id] = managed;
            RememberRunning(profile, process, startedAt, scheduleAnchor);
            ResetPlayers(profile, MinecraftOutputParser.ReadMaxPlayers(profile.ServerRootFolder));

            process.OutputDataReceived += (_, e) => AppendProcessOutput(profile, "stdout", e.Data);
            process.ErrorDataReceived += (_, e) => AppendProcessOutput(profile, "stderr", e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            StartScriptWatch(profile, managed);

            SetState(profile, ServerStatus.Online, $"Loading (PID {process.Id})", process.Id, startedAt: startedAt, quiet: quiet,
                keepScheduleAnchor: keepScheduleAnchor);
            AppendActivity(profile, "Server process started.");
            var launchFinished = _starting[profile.Id].Task;
            process.Exited += async (_, _) =>
            {
                await launchFinished;
                await OnProcessExitedAsync(profile, managed);
            };
            process.EnableRaisingEvents = true;
            return OperationResult.Ok("Server started.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start server {ServerName}", profile.ServerName);
            SetState(profile, ServerStatus.Offline, "Start failed", quiet: quiet);
            return OperationResult.Fail($"Failed to start server: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult> StopAsync(ServerProfile profile, ServerStopOptions? options, CancellationToken cancellationToken)
    {
        options ??= new ServerStopOptions
        {
            ForceKillOnTimeout = profile.ForceKillOnStopTimeout,
            Timeout = TimeSpan.FromSeconds(profile.StopTimeoutSeconds)
        };

        if (!_processes.TryGetValue(profile.Id, out var managed) || managed.Process.HasExited)
        {
            SetState(profile, ServerStatus.Offline, "Offline");
            return OperationResult.Ok("Server is already stopped.");
        }

        // A start script that restarts Java when it exits would undo the stop. Freeze the script first,
        // let Java save and exit, then end the script. Java keeps running while the script is frozen.
        var javaProcesses = ProcessTree.IsScriptWrapper(managed.Process)
            ? ProcessTree.FindJavaDescendants(managed.Process)
            : Array.Empty<Process>();
        var scriptSuspended = false;
        try
        {
            managed.ExpectedStop = true;
            SetState(profile, ServerStatus.Stopping, "Stopping");
            if (javaProcesses.Count > 0)
            {
                scriptSuspended = ProcessTree.Suspend(managed.Process);
                if (!scriptSuspended)
                {
                    _logger.LogWarning("Could not pause the start script of {ServerName}; it may restart Java once", profile.ServerName);
                }
            }

            if (options.BroadcastWarning && !string.IsNullOrWhiteSpace(options.WarningMessage))
            {
                await SendCommandAsync(profile, $"say {options.WarningMessage}", cancellationToken);
            }

            if (options.SaveAll)
            {
                await SendCommandAsync(profile, "save-all", cancellationToken);
            }

            var timeout = options.Timeout;
            if (!managed.ServerReady && !managed.Reconnected)
            {
                if (!managed.SawGameOutput)
                {
                    // Minecraft hasn't started yet (a modloader install, the script's own checks): no world to save.
                    AppendActivity(profile, "The server had not started loading yet; ending it.");
                    foreach (var java in javaProcesses)
                    {
                        java.Dispose();
                    }

                    managed.Process.Kill(entireProcessTree: true);
                    await managed.Process.WaitForExitAsync(cancellationToken);
                    SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
                    return OperationResult.Ok("Server stopped.");
                }

                // Minecraft only reads "stop" once it has finished loading, which for a big modpack takes minutes.
                // It then saves and exits by itself, so wait for that instead of giving up after the usual timeout.
                timeout += StillLoadingStopAllowance;
                AppendActivity(profile, "The server is still loading; it stops as soon as it has finished.");
            }

            var stopCommand = await SendCommandAsync(profile, "stop", cancellationToken);
            if (!stopCommand.Success && options.WaitForGracefulExit && !options.ForceKillOnTimeout && !managed.Process.HasExited)
            {
                if (scriptSuspended) ProcessTree.Resume(managed.Process);
                managed.ExpectedStop = false;
                foreach (var java in javaProcesses) java.Dispose();
                return stopCommand;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!options.WaitForGracefulExit || options.ForceKillOnTimeout)
            {
                timeoutCts.CancelAfter(timeout);
            }
            try
            {
                if (javaProcesses.Count > 0)
                {
                    await Task.WhenAll(javaProcesses.Select(java => java.WaitForExitAsync(timeoutCts.Token)));
                    // Java has saved and exited; what is left is the script's restart loop.
                    managed.Process.Kill(entireProcessTree: true);
                }

                await managed.Process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (!options.ForceKillOnTimeout)
                {
                    // The server keeps running: give the script its crash protection back.
                    if (scriptSuspended)
                    {
                        ProcessTree.Resume(managed.Process);
                    }

                    managed.ExpectedStop = false;
                    SetState(profile, ServerStatus.Stopping, "Stop timed out; waiting for user action");
                    return OperationResult.Fail("Graceful stop timed out. Force kill is disabled.");
                }

                managed.Process.Kill(entireProcessTree: true);
                await managed.Process.WaitForExitAsync(cancellationToken);
            }
            finally
            {
                foreach (var java in javaProcesses)
                {
                    java.Dispose();
                }
            }

            SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
            AppendActivity(profile, "Server process stopped.");
            return OperationResult.Ok("Server stopped.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop server {ServerName}", profile.ServerName);
            return OperationResult.Fail($"Failed to stop server: {ex.Message}", ex);
        }
    }

    /// <summary>Extra time a stop gets while the server is still loading (it reads "stop" only once it is done).</summary>
    private static readonly TimeSpan StillLoadingStopAllowance = TimeSpan.FromMinutes(15);

    public async Task<OperationResult> RestartAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        SetState(profile, ServerStatus.Restarting, "Restarting");
        var stop = await StopAsync(profile, new ServerStopOptions
        {
            ForceKillOnTimeout = profile.ForceKillOnStopTimeout,
            Timeout = TimeSpan.FromSeconds(profile.StopTimeoutSeconds)
        }, cancellationToken);
        if (!stop.Success)
        {
            return stop;
        }

        return await StartAsync(profile, cancellationToken);
    }

    public async Task<OperationResult> KillAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_processes.TryGetValue(profile.Id, out var managed) || managed.Process.HasExited)
        {
            SetState(profile, ServerStatus.Offline, "Offline");
            return OperationResult.Ok("Server is already stopped.");
        }

        try
        {
            managed.ExpectedStop = true;
            managed.Process.Kill(entireProcessTree: true);
            await managed.Process.WaitForExitAsync(cancellationToken);
            SetState(profile, ServerStatus.Offline, "Killed", lastStoppedAt: DateTimeOffset.UtcNow);
            AppendActivity(profile, "Server process killed.");
            return OperationResult.Ok("Server killed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult.Fail($"Failed to kill server: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult> SendCommandAsync(ServerProfile profile, string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (profile.Rcon.Enabled)
        {
            var rconResult = await _rconService.SendCommandAsync(profile, command, cancellationToken);
            if (rconResult.Success)
            {
                AppendActivity(profile, $"> {command}");
                return OperationResult.Ok(rconResult.Message);
            }
        }

        if (!_processes.TryGetValue(profile.Id, out var managed) || managed.Process.HasExited)
        {
            return OperationResult.Fail("Server process is not running and RCON did not handle the command.");
        }

        if (managed.Reconnected)
        {
            return OperationResult.Fail(profile.Rcon.Enabled
                ? "RCON did not answer. The server may still be starting; try again in a moment."
                : "This server was started before the manager last restarted, so commands need RCON. Turn on RCON and restart the server once.");
        }

        try
        {
            await managed.Process.StandardInput.WriteLineAsync(command.AsMemory(), cancellationToken);
            await managed.Process.StandardInput.FlushAsync(cancellationToken);
            AppendActivity(profile, $"> {command}");
            return OperationResult.Ok("Command sent to server stdin.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OperationResult.Fail($"Failed to send command: {ex.Message}", ex);
        }
    }

    public async Task<OperationResult> RefreshPlayersAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (!_processes.TryGetValue(profile.Id, out var managed) || managed.Process.HasExited)
        {
            return OperationResult.Fail("Server is not running.");
        }

        if (profile.Rcon.Enabled)
        {
            var rcon = await _rconService.SendCommandAsync(profile, "list", cancellationToken);
            if (rcon.Success && rcon.Value is not null && ApplyPlayerList(profile, rcon.Value))
            {
                return OperationResult.Ok("Player list refreshed over RCON.");
            }
        }

        if (managed.Reconnected)
        {
            return OperationResult.Fail("RCON did not answer the list command.");
        }

        // Fall back to stdin; the reply arrives on stdout and is picked up by AppendProcessOutput.
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        managed.PendingPlayerList = pending;
        try
        {
            await managed.Process.StandardInput.WriteLineAsync("list".AsMemory(), cancellationToken);
            await managed.Process.StandardInput.FlushAsync(cancellationToken);
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            return OperationResult.Ok("Player list refreshed.");
        }
        catch (TimeoutException)
        {
            return OperationResult.Fail("The server did not answer the list command in time.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return OperationResult.Fail($"Failed to request the player list: {ex.Message}", ex);
        }
        finally
        {
            if (ReferenceEquals(managed.PendingPlayerList, pending))
            {
                managed.PendingPlayerList = null;
            }
        }
    }

    private void TrackPlayers(ServerProfile profile, string line)
    {
        if (ApplyPlayerList(profile, line))
        {
            if (_processes.TryGetValue(profile.Id, out var managed))
            {
                managed.PendingPlayerList?.TrySetResult();
            }

            return;
        }

        var state = GetRuntimeState(profile);
        if (MinecraftOutputParser.IsServerReady(line))
        {
            lock (state.Players)
            {
                state.Players.Clear();
                state.OnlinePlayers = 0;
            }
        }
        else if (MinecraftOutputParser.TryParseJoin(line, out var joined))
        {
            lock (state.Players)
            {
                if (!state.Players.Contains(joined, StringComparer.OrdinalIgnoreCase))
                {
                    state.Players.Add(joined);
                }

                state.OnlinePlayers = state.Players.Count;
            }
        }
        else if (MinecraftOutputParser.TryParseLeave(line, out var left))
        {
            lock (state.Players)
            {
                state.Players.RemoveAll(name => string.Equals(name, left, StringComparison.OrdinalIgnoreCase));
                state.OnlinePlayers = state.Players.Count;
            }
        }
        else
        {
            return;
        }

        StateChanged?.Invoke(this, state);
    }

    private bool ApplyPlayerList(ServerProfile profile, string text)
    {
        if (!MinecraftOutputParser.TryParsePlayerList(text, out var online, out var max, out var names))
        {
            return false;
        }

        var state = GetRuntimeState(profile);
        lock (state.Players)
        {
            state.OnlinePlayers = online;
            state.MaxPlayers = max;
            state.Players.Clear();
            state.Players.AddRange(names);
        }

        StateChanged?.Invoke(this, state);
        return true;
    }

    private void ResetPlayers(ServerProfile profile, int? maxPlayers)
    {
        var state = GetRuntimeState(profile);
        lock (state.Players)
        {
            state.Players.Clear();
            state.OnlinePlayers = null;
            state.MaxPlayers = maxPlayers;
        }
    }

    private OperationResult ValidateProfile(ServerProfile profile)
    {
        if (JavaMemory.Validate(profile.JavaMemoryMin, profile.JavaMemoryMax) is { } memoryProblem)
        {
            return OperationResult.Fail(memoryProblem);
        }

        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder) || !Directory.Exists(profile.ServerRootFolder))
        {
            return OperationResult.Fail("Server root folder does not exist.");
        }

        // A folder with only a modloader installer: the start files appear when the manager runs it before starting.
        if (!ServerFolderInspector.HasLaunchTarget(profile) || LaunchAnalyzer.Analyze(profile).Install is not null)
        {
            return ServerFolderInspector.HasLaunchTarget(profile)
                ? OperationResult.Ok()
                : OperationResult.Fail("Nothing to start: no start script or server jar is set. Use Detect under Server Settings.");
        }

        var useStartupScript = ShouldUseStartupScript(profile);
        var workingDirectory = ResolveWorkingDirectory(profile, useStartupScript);
        if (!Directory.Exists(workingDirectory))
        {
            return OperationResult.Fail("Working directory does not exist.");
        }

        if (useStartupScript)
        {
            var scriptPath = ResolveStartupScriptPath(profile);
            if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
            {
                return OperationResult.Fail("Startup script path does not exist.");
            }
        }
        else
        {
            var jarPath = ResolvePath(profile.ServerJarPath, profile.ServerRootFolder);
            if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath))
            {
                return OperationResult.Fail("Server jar path does not exist.");
            }
        }

        return OperationResult.Ok();
    }

    private static ProcessStartInfo CreateStartInfo(ServerProfile profile, JavaRuntimeResolution? javaRuntime, LaunchAnalysis? launch = null)
    {
        var useStartupScript = ShouldUseStartupScript(profile);
        var workingDirectory = ResolveWorkingDirectory(profile, useStartupScript);
        if (useStartupScript)
        {
            var scriptPath = ResolveStartupScriptPath(profile);
            if (string.IsNullOrWhiteSpace(scriptPath))
            {
                throw new InvalidOperationException("Startup script path does not exist.");
            }

            var extension = Path.GetExtension(scriptPath).ToLowerInvariant();
            if (extension is ".bat" or ".cmd")
            {
                var commandStartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{scriptPath}\"",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                ApplyJavaEnvironment(commandStartInfo, javaRuntime);
                ApplyLaunchEnvironment(commandStartInfo, launch, javaRuntime);
                return commandStartInfo;
            }

            if (extension == ".ps1")
            {
                var powerShellStartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                ApplyJavaEnvironment(powerShellStartInfo, javaRuntime);
                ApplyLaunchEnvironment(powerShellStartInfo, launch, javaRuntime);
                return powerShellStartInfo;
            }

            var scriptStartInfo = new ProcessStartInfo
            {
                FileName = scriptPath,
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            ApplyJavaEnvironment(scriptStartInfo, javaRuntime);
            ApplyLaunchEnvironment(scriptStartInfo, launch, javaRuntime);
            return scriptStartInfo;
        }

        if (javaRuntime is null)
        {
            throw new InvalidOperationException("A Java runtime is required to launch a server jar.");
        }

        var jarPath = ResolvePath(profile.ServerJarPath, profile.ServerRootFolder);
        var args = new List<string>
        {
            $"-Xms{profile.JavaMemoryMin}",
            $"-Xmx{profile.JavaMemoryMax}"
        };

        // Older profiles defaulted "nogui" into the JVM arguments, where Java reads it as the main class.
        // It is a server argument, so move it after the jar.
        var jvmTokens = profile.AdditionalJvmArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var noGuiMisplaced = jvmTokens.RemoveAll(token => token.Equals("nogui", StringComparison.OrdinalIgnoreCase)) > 0;
        if (jvmTokens.Count > 0)
        {
            args.Add(string.Join(' ', jvmTokens));
        }

        args.Add("-jar");
        args.Add($"\"{jarPath}\"");

        if (!string.IsNullOrWhiteSpace(profile.AdditionalServerArguments))
        {
            args.Add(profile.AdditionalServerArguments);
        }

        if (noGuiMisplaced && !profile.AdditionalServerArguments.Contains("nogui", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("nogui");
        }

        var javaStartInfo = new ProcessStartInfo
        {
            FileName = javaRuntime.ExecutablePath,
            Arguments = string.Join(' ', args),
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ApplyJavaEnvironment(javaStartInfo, javaRuntime);
        return javaStartInfo;
    }

    private async Task OnProcessExitedAsync(ServerProfile profile, ManagedServerProcess managed)
    {
        if (!_processes.TryRemove(new KeyValuePair<Guid, ManagedServerProcess>(profile.Id, managed))) return;
        _runningServers.Remove(profile.Id);
        managed.Tailer?.Dispose();
        managed.ScriptWatch?.Dispose();
        // For a start script, what counts is how its Java ended, not how the script did (a script that ends with
        // "pause" or "goto:EOF" says little about whether the server crashed).
        var javaExitCode = managed.JavaProcess is { } java && java.HasExited ? TryGetExitCode(java) : managed.LastJavaExitCode;
        managed.JavaProcess?.Dispose();
        int? exitCode;
        lock (managed.StopLock)
        {
            // Holding the lock also keeps the script's Java exit handler from acting on this process any more.
            if (managed.ExpectedStop)
            {
                SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
                return;
            }

            managed.ExpectedStop = true;
            exitCode = managed.ScriptWatch is not null && javaExitCode is not null ? javaExitCode : TryGetExitCode(managed.Process);
        }

        if (managed.RecordedStart && !managed.SawGameOutput)
        {
            // Java quit before Minecraft wrote a single log line: the recorded command no longer fits the files
            // (a missing library, an args file the script would have written). Not a crash of the server: start it
            // the way the pack does, which records the command again, without telling Discord about any of it.
            AppendActivity(profile, $"The recorded Java command did not start the server (exit code {exitCode?.ToString() ?? "unknown"}). Starting with the start script instead; the command is recorded again once the server is ready.");
            await _profileRepository.UpdateAsync(profile, p => p.RecordedLaunch = null, CancellationToken.None);
            var retry = await StartWithoutNoticeAsync(profile);
            if (!retry.Success)
            {
                SetState(profile, ServerStatus.Crashed, $"Crashed: {retry.Message}", lastCrashAt: DateTimeOffset.UtcNow,
                    crashReason: retry.Message, crashFollowUp: "The start script could not start it either.");
                AppendLog(profile, "activity", $"The server could not be started with its start script either: {retry.Message}");
            }

            return;
        }

        if (exitCode == 0)
        {
            // Java exits with 0 after "/stop" (an op in game, or the console): a normal stop, not a crash.
            AppendActivity(profile, "The server was stopped from in game or its console.");
            SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
            return;
        }

        var exit = exitCode is { } code ? $"exit code {code}" : "an unknown exit code";
        var crashedAt = DateTimeOffset.UtcNow;

        // A big modpack takes minutes to load, so a pack that crashes while loading never reaches the time-window
        // limit below. Crashes in a row before the server finished starting are counted on their own.
        var wasReady = GetRuntimeState(profile).ReadyAt is not null;
        var startupCrashes = wasReady ? 0 : _startupCrashes.AddOrUpdate(profile.Id, 1, (_, count) => count + 1);
        if (wasReady)
        {
            _startupCrashes.TryRemove(profile.Id, out _);
        }

        // Decide what happens next before reporting the crash, so the report (and Discord) can say it.
        string status;
        string followUp;
        var restart = false;
        if (!profile.AutoRestartOnCrash)
        {
            status = $"Crashed with {exit}";
            followUp = "\"Restart after a crash\" is off, so it stays offline.";
        }
        else
        {
            // A server that crashes on every start (a broken mod, a bad config) would otherwise restart forever.
            var recent = _crashTimes.GetOrAdd(profile.Id, _ => new Queue<DateTimeOffset>());
            lock (recent)
            {
                recent.Enqueue(crashedAt);
                while (recent.Count > 0 && crashedAt - recent.Peek() > CrashLoopWindow)
                {
                    recent.Dequeue();
                }

                if (startupCrashes >= MaxStartupCrashes)
                {
                    recent.Clear();
                    _startupCrashes.TryRemove(profile.Id, out _);
                    status = $"Crashed {MaxStartupCrashes} times in a row while starting; not restarting it again. Check the log for the cause.";
                    followUp = $"It crashed {MaxStartupCrashes} times in a row before it finished starting, so it is not restarted again. Check the log for the cause.";
                }
                else if (recent.Count > MaxCrashRestarts)
                {
                    recent.Clear();
                    _startupCrashes.TryRemove(profile.Id, out _);
                    status = $"Crashed {MaxCrashRestarts + 1} times within {CrashLoopWindow.TotalMinutes:0} minutes; not restarting it again. Check the log for the cause.";
                    followUp = $"It crashed {MaxCrashRestarts + 1} times within {CrashLoopWindow.TotalMinutes:0} minutes, so it is not restarted again. Check the log for the cause.";
                }
                else
                {
                    status = $"Crashed with {exit}; restarting in {CrashRestartDelay.TotalSeconds:0} seconds";
                    followUp = $"Restarting it in {CrashRestartDelay.TotalSeconds:0} seconds.";
                    restart = true;
                }
            }
        }

        SetState(profile, ServerStatus.Crashed, status, lastCrashAt: crashedAt, crashReason: exit, crashFollowUp: followUp);
        AppendLog(profile, "activity", $"Server crashed with {exit}. {followUp}");
        if (!restart)
        {
            return;
        }

        await Task.Delay(CrashRestartDelay);
        // Someone may have started (or deleted) it during the delay.
        if (!_processes.ContainsKey(profile.Id) && GetRuntimeState(profile).Status == ServerStatus.Crashed)
        {
            _crashRestarts[profile.Id] = 0;
            var restarted = await StartAsync(profile, CancellationToken.None);
            _crashRestarts.TryRemove(profile.Id, out _);
            if (!restarted.Success && GetRuntimeState(profile).Status != ServerStatus.Online)
            {
                // Otherwise it would just sit there Offline, and Discord would never hear that it is down for good.
                AppendLog(profile, "activity", $"Restarting the server after the crash failed: {restarted.Message}");
                SetState(profile, ServerStatus.Crashed, $"Restart after the crash failed: {restarted.Message}", lastCrashAt: DateTimeOffset.UtcNow,
                    crashReason: "the restart after the crash failed", crashFollowUp: $"{restarted.Message} It stays offline.");
            }
        }
    }

    private const int MaxCrashRestarts = 3;
    private const int MaxStartupCrashes = 3;
    private readonly ConcurrentDictionary<Guid, int> _startupCrashes = new();
    private static readonly TimeSpan CrashRestartDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CrashLoopWindow = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _crashTimes = new();
    private readonly ConcurrentDictionary<Guid, byte> _crashRestarts = new();

    private void SetState(
        ServerProfile profile,
        ServerStatus status,
        string message,
        int? processId = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? lastStoppedAt = null,
        DateTimeOffset? lastCrashAt = null,
        bool quiet = false,
        string? crashReason = null,
        string? crashFollowUp = null,
        bool keepScheduleAnchor = false,
        DateTimeOffset? readyAt = null)
    {
        var state = GetRuntimeState(profile);
        state.ServerName = profile.ServerName;
        state.Quiet = quiet;
        state.Status = status;
        state.StatusMessage = message;
        if (processId.HasValue)
        {
            state.ProcessId = processId;
        }

        if (startedAt.HasValue)
        {
            // A new run: it has not finished starting yet.
            state.StartedAt = startedAt;
            state.ReadyAt = readyAt;
            if (!keepScheduleAnchor || state.ScheduleAnchor is null)
            {
                state.ScheduleAnchor = startedAt;
            }
        }

        if (lastStoppedAt.HasValue || lastCrashAt.HasValue)
        {
            lock (state.Players)
            {
                state.Players.Clear();
                state.OnlinePlayers = null;
            }
        }

        if (lastStoppedAt.HasValue)
        {
            state.LastStoppedAt = lastStoppedAt;
            state.ProcessId = null;
            state.StartedAt = null;
        }

        if (lastCrashAt.HasValue)
        {
            state.LastCrashAt = lastCrashAt;
            state.CrashReason = crashReason;
            state.CrashFollowUp = crashFollowUp;
            state.ProcessId = null;
            state.StartedAt = null;
        }

        StateChanged?.Invoke(this, state);
    }

    private void AppendLog(ServerProfile profile, string source, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _logService.Append(new ServerLogEntry
        {
            ServerId = profile.Id,
            ServerName = profile.ServerName,
            Source = source,
            Message = message
        });
    }

    private void AppendActivity(ServerProfile profile, string message)
    {
        _logService.Append(new ServerLogEntry
        {
            ServerId = profile.Id,
            ServerName = profile.ServerName,
            Source = "activity",
            Kind = LogEntryKind.Activity,
            Message = message
        });
    }

    private void AppendProcessOutput(ServerProfile profile, string source, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _logService.Append(new ServerLogEntry
        {
            ServerId = profile.Id,
            ServerName = profile.ServerName,
            Source = source,
            Message = message
        });

        if (_processes.TryGetValue(profile.Id, out var managed))
        {
            if (!managed.SawGameOutput && GameLogLine().IsMatch(message))
            {
                managed.SawGameOutput = true;
            }

            if (!managed.ServerReady && MinecraftOutputParser.IsServerReady(message))
            {
                managed.ServerReady = true;
                // Still Online, but now ready for players: news for Discord ("is online") and the dashboard.
                var state = GetRuntimeState(profile);
                state.ReadyAt = DateTimeOffset.UtcNow;
                state.StatusMessage = state.ProcessId is { } pid ? $"Online (PID {pid})" : "Online";
                state.Quiet = false;
                _startupCrashes.TryRemove(profile.Id, out _);
                StateChanged?.Invoke(this, state);
                if (managed.RecordWhenReady)
                {
                    managed.RecordWhenReady = false;
                    _ = Task.Run(() => RecordLaunchAsync(profile, managed));
                }
            }
        }

        TrackPlayers(profile, message);
    }

    private static string ResolveWorkingDirectory(ServerProfile profile, bool useStartupScript)
    {
        if (!string.IsNullOrWhiteSpace(profile.WorkingDirectory))
        {
            return ResolvePath(profile.WorkingDirectory, profile.ServerRootFolder);
        }

        if (useStartupScript)
        {
            var scriptPath = ResolveStartupScriptPath(profile);
            var scriptDirectory = string.IsNullOrWhiteSpace(scriptPath) ? null : Path.GetDirectoryName(scriptPath);
            if (!string.IsNullOrWhiteSpace(scriptDirectory))
            {
                return scriptDirectory;
            }
        }

        return profile.ServerRootFolder;
    }

    private static string ResolvePath(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(root, path));
    }

    private static bool ShouldUseStartupScript(ServerProfile profile)
    {
        var scriptPath = ResolveStartupScriptPath(profile);
        if (string.IsNullOrWhiteSpace(scriptPath))
        {
            return false;
        }

        if (profile.UseStartupScript)
        {
            return true;
        }

        var jarPath = ResolvePath(profile.ServerJarPath, profile.ServerRootFolder);
        return string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath);
    }

    private static string? ResolveStartupScriptPath(ServerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.StartupScriptPath))
        {
            return null;
        }

        var path = ResolvePath(profile.StartupScriptPath, profile.ServerRootFolder);
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    /// <summary>
    /// Works out how the pack starts, installs the modloader when the start files need it, takes over the pack's memory on
    /// the first start and writes the manager's settings (memory, no script restart loop) into the pack's files.
    /// </summary>
    private async Task<OperationResult<LaunchAnalysis>> PrepareLaunchAsync(ServerProfile profile, JavaRuntimeResolution? java, CancellationToken cancellationToken)
    {
        var analysis = LaunchAnalyzer.Analyze(profile);
        if (analysis.Install is { } install)
        {
            if (java is null)
            {
                return OperationResult<LaunchAnalysis>.Fail($"The modloader has to be installed first ({install.Reason}), which needs Java. Set Java under Server Settings.");
            }

            var installed = await RunModLoaderInstallerAsync(profile, install, java, cancellationToken);
            if (!installed.Success)
            {
                return OperationResult<LaunchAnalysis>.Fail(installed.Message);
            }

            analysis = LaunchAnalyzer.Analyze(profile.ServerRootFolder, profile.UseStartupScript ? profile.StartupScriptPath : null);
        }

        if (!analysis.CanStart)
        {
            return OperationResult<LaunchAnalysis>.Fail(analysis.Warnings.FirstOrDefault() ?? analysis.Title);
        }

        // The analysis may pick a different start script than the profile had (e.g. run.bat the installer just wrote).
        if (analysis.Script is { } chosen && analysis.Kind != LaunchKind.Jar &&
            !string.Equals(Path.GetFullPath(Path.Combine(profile.ServerRootFolder, chosen)), ResolveStartupScriptPath(profile), StringComparison.OrdinalIgnoreCase))
        {
            AppendActivity(profile, $"Starting with {chosen}.");
            await _profileRepository.UpdateAsync(profile, p =>
            {
                p.UseStartupScript = true;
                p.StartupScriptPath = chosen;
            }, cancellationToken);
        }

        AppendActivity(profile, $"Start: {analysis.Title}.");
        try
        {
            if (!profile.MemoryManagedInArgsFile && analysis.Memory != MemorySource.NotManaged && analysis.Kind != LaunchKind.Jar)
            {
                // First start under the manager: keep the memory the pack's files already set.
                var (fileMin, fileMax) = LaunchPreparer.ReadMemory(profile.ServerRootFolder, analysis);
                if (fileMax is not null && JavaMemory.ToMegabytes(fileMax) >= 512)
                {
                    profile.JavaMemoryMax = fileMax;
                    profile.JavaMemoryMin = fileMin is not null && JavaMemory.Validate(fileMin, fileMax) is null
                        ? fileMin
                        : JavaMemory.ToMegabytes(profile.JavaMemoryMin) <= JavaMemory.ToMegabytes(fileMax) ? profile.JavaMemoryMin : fileMax;
                    AppendActivity(profile, $"Using the pack's memory setting ({profile.JavaMemoryMin}–{profile.JavaMemoryMax}). Change it under Server Settings from now on.");
                }

                var (min, max) = (profile.JavaMemoryMin, profile.JavaMemoryMax);
                await _profileRepository.UpdateAsync(profile, p =>
                {
                    p.JavaMemoryMin = min;
                    p.JavaMemoryMax = max;
                    p.MemoryManagedInArgsFile = true;
                }, cancellationToken);
            }

            foreach (var change in LaunchPreparer.Prepare(profile.ServerRootFolder, analysis, profile))
            {
                AppendActivity(profile, change);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the start settings of {ServerName}", profile.ServerName);
            AppendActivity(profile, $"Could not write the start settings: {ex.Message}");
        }

        if (analysis.Memory == MemorySource.NotManaged)
        {
            AppendActivity(profile, "Memory is set inside the start script, so the memory in Server Settings is not used.");
        }

        return OperationResult<LaunchAnalysis>.Ok(analysis);
    }

    /// <summary>Starts again after a failed recorded start, without anything that would reach Discord.</summary>
    private async Task<OperationResult> StartWithoutNoticeAsync(ServerProfile profile)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_starting.TryAdd(profile.Id, started))
        {
            return OperationResult.Fail("Server is already starting.");
        }

        try
        {
            return await StartCoreAsync(profile, CancellationToken.None, quiet: true);
        }
        finally
        {
            _starting.TryRemove(profile.Id, out _);
            started.TrySetResult();
        }
    }

    /// <summary>The recorded Java command if it still fits the server's files; otherwise clears it and returns null.</summary>
    private async Task<RecordedLaunch?> CheckRecordedLaunchAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        if (profile.RecordedLaunch is not { } recorded)
        {
            return null;
        }

        string? problem = null;
        if (string.IsNullOrWhiteSpace(recorded.JavaPath) || recorded.Arguments is not { Count: > 0 } ||
            recorded.Arguments.Any(a => a is null))
        {
            problem = "the recorded Java command is incomplete";
        }
        else if (!string.Equals(NormalizeScript(recorded.Script), NormalizeScript(profile.StartupScriptPath), StringComparison.OrdinalIgnoreCase))
        {
            problem = "the start script was changed";
        }
        else if (!Directory.Exists(recorded.WorkingDirectory))
        {
            problem = "its folder is gone";
        }
        else if (FindMissingFile(recorded.Arguments, recorded.WorkingDirectory) is { } missing)
        {
            problem = $"{missing} is missing";
        }
        else if (IsInside(recorded.JavaPath, profile.ServerRootFolder) && !File.Exists(recorded.JavaPath))
        {
            problem = "the pack's own Java is gone";
        }

        if (problem is null)
        {
            return recorded;
        }

        AppendActivity(profile, $"The recorded Java command no longer fits ({problem}). Starting with {profile.StartupScriptPath} again; the command is recorded again once the server is ready.");
        await _profileRepository.UpdateAsync(profile, p => p.RecordedLaunch = null, cancellationToken);
        return null;

        static string NormalizeScript(string? path) => (path ?? string.Empty).Replace('/', '\\').Trim();
    }

    /// <summary>
    /// Copies the Java command line the start script used, once the server is ready, so later starts can run it
    /// directly. Nothing is recorded when it can't be read or doesn't look like a server start.
    /// </summary>
    private async Task RecordLaunchAsync(ServerProfile profile, ManagedServerProcess managed)
    {
        try
        {
            using var java = ProcessTree.FindServerJava(managed.Process);
            var commandLine = java is null ? null : ProcessCommandLine.Read(java);
            if (commandLine is not { Count: > 1 })
            {
                _logger.LogInformation("Could not read the Java command of {ServerName}", profile.ServerName);
                return;
            }

            var arguments = commandLine.Skip(1).ToList();
            var workingDirectory = ResolveWorkingDirectory(profile, useStartupScript: true);
            var startsServer = arguments.Any(a => a is "-jar" or "-cp" or "-classpath" or "--class-path" || a.StartsWith('@')) &&
                               !arguments.Any(a => a.Contains("installServer", StringComparison.OrdinalIgnoreCase));
            if (!startsServer || FindMissingFile(arguments, workingDirectory) is not null)
            {
                _logger.LogInformation("The Java command of {ServerName} was not recorded: {Command}", profile.ServerName, string.Join(' ', commandLine));
                return;
            }

            var recorded = new RecordedLaunch
            {
                Script = profile.StartupScriptPath,
                JavaPath = commandLine[0],
                Arguments = arguments,
                WorkingDirectory = workingDirectory
            };
            var (min, max) = profile.MemoryManagedInArgsFile ? (null, null) : ReadMemory(arguments, workingDirectory);
            await _profileRepository.UpdateAsync(profile, p =>
            {
                p.RecordedLaunch = recorded;
                if (max is not null && JavaMemory.ToMegabytes(max) >= 512)
                {
                    p.JavaMemoryMax = max;
                    p.JavaMemoryMin = min is not null && JavaMemory.Validate(min, max) is null ? min : max;
                }

                p.MemoryManagedInArgsFile = true;
            }, CancellationToken.None);
            AppendActivity(profile, $"Recorded how {profile.StartupScriptPath} starts Java. From the next start, the manager starts Java directly with it instead of running the script.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Recording the Java command of {ServerName} failed", profile.ServerName);
        }
    }

    /// <summary>Starts Java with the recorded command, with the memory and extra arguments from Server Settings.</summary>
    private ProcessStartInfo CreateRecordedStartInfo(ServerProfile profile, RecordedLaunch recorded, JavaRuntimeResolution? java)
    {
        // A Java the pack brought along (Better MC downloads its own) stays; otherwise the one matched for the server.
        var javaPath = IsInside(recorded.JavaPath, profile.ServerRootFolder) && File.Exists(recorded.JavaPath)
            ? recorded.JavaPath
            : java?.ExecutablePath ?? recorded.JavaPath;

        // Args files are read in order, and a later -Xmx wins: keep user_jvm_args.txt in step with Server Settings.
        foreach (var argsFile in recorded.Arguments.Where(a => a.StartsWith('@') &&
                     Path.GetFileName(a[1..]).Equals("user_jvm_args.txt", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var directory = Path.GetDirectoryName(Path.Combine(recorded.WorkingDirectory, argsFile[1..])) ?? recorded.WorkingDirectory;
                if (JavaMemory.SyncUserJvmArgs(profile, directory))
                {
                    AppendActivity(profile, $"Memory set to {profile.JavaMemoryMin}–{profile.JavaMemoryMax} in user_jvm_args.txt.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendActivity(profile, $"Could not write the memory into user_jvm_args.txt: {ex.Message}");
            }
        }

        var arguments = new List<string> { $"-Xms{profile.JavaMemoryMin.Trim()}", $"-Xmx{profile.JavaMemoryMax.Trim()}" };
        arguments.AddRange(profile.AdditionalJvmArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !token.Equals("nogui", StringComparison.OrdinalIgnoreCase)));
        arguments.AddRange(recorded.Arguments.Where(a => !a.StartsWith("-Xms", StringComparison.Ordinal) && !a.StartsWith("-Xmx", StringComparison.Ordinal)));
        foreach (var token in profile.AdditionalServerArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!recorded.Arguments.Any(a => a.TrimStart('-').Equals(token.TrimStart('-'), StringComparison.OrdinalIgnoreCase)))
            {
                arguments.Add(token);
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = javaPath,
            Arguments = ProcessCommandLine.Join(arguments),
            WorkingDirectory = recorded.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ApplyJavaEnvironment(startInfo, java);
        return startInfo;
    }

    /// <summary>The first args file (@file) or -jar jar of a Java command that doesn't exist, or null.</summary>
    private static string? FindMissingFile(IReadOnlyList<string> arguments, string workingDirectory)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var file = arguments[i].StartsWith('@') ? arguments[i][1..]
                : arguments[i] == "-jar" && i + 1 < arguments.Count ? arguments[i + 1]
                : null;
            if (file is not null && !File.Exists(Path.Combine(workingDirectory, file)))
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>The -Xms/-Xmx a Java command ends up with, including those in its args files (the last one wins).</summary>
    private static (string? Min, string? Max) ReadMemory(IReadOnlyList<string> arguments, string workingDirectory)
    {
        string? min = null;
        string? max = null;
        foreach (var argument in arguments)
        {
            IEnumerable<string> tokens = [argument];
            if (argument.StartsWith('@') && File.Exists(Path.Combine(workingDirectory, argument[1..])))
            {
                tokens = File.ReadLines(Path.Combine(workingDirectory, argument[1..]))
                    .Where(line => !line.TrimStart().StartsWith('#'))
                    .SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }

            foreach (var token in tokens)
            {
                if (token.StartsWith("-Xms", StringComparison.Ordinal) && JavaMemory.ToMegabytes(token[4..]) is > 0)
                {
                    min = token[4..];
                }
                else if (token.StartsWith("-Xmx", StringComparison.Ordinal) && JavaMemory.ToMegabytes(token[4..]) is > 0)
                {
                    max = token[4..];
                }
            }
        }

        return (min, max);
    }

    private static bool IsInside(string path, string folder)
    {
        if (!Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs "java -jar installer.jar --installServer" in the server folder and waits for it.</summary>
    private async Task<OperationResult> RunModLoaderInstallerAsync(ServerProfile profile, LaunchInstallStep install, JavaRuntimeResolution java, CancellationToken cancellationToken)
    {
        SetState(profile, ServerStatus.Starting, "Installing the modloader");
        AppendActivity(profile, $"Installing the modloader with {install.InstallerJar} ({install.Reason}). This downloads Minecraft and can take a few minutes.");
        var startInfo = new ProcessStartInfo
        {
            FileName = java.ExecutablePath,
            Arguments = $"-jar \"{install.InstallerJar}\" --installServer",
            WorkingDirectory = profile.ServerRootFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var installer = new Process { StartInfo = startInfo };
        installer.OutputDataReceived += (_, e) => AppendProcessOutput(profile, "installer", e.Data);
        installer.ErrorDataReceived += (_, e) => AppendProcessOutput(profile, "installer", e.Data);
        installer.Start();
        installer.BeginOutputReadLine();
        installer.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            await installer.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { installer.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return OperationResult.Fail("The modloader installer did not finish within 20 minutes.");
        }

        if (installer.ExitCode != 0)
        {
            return OperationResult.Fail($"The modloader installer failed (exit code {installer.ExitCode}). See the log for details.");
        }

        AppendActivity(profile, "Modloader installed.");
        SetState(profile, ServerStatus.Starting, "Starting");
        return OperationResult.Ok();
    }

    /// <summary>Starts Java directly with the arguments a simple start script would have used.</summary>
    private static ProcessStartInfo CreateDirectStartInfo(ServerProfile profile, LaunchAnalysis launch, DirectLaunch direct, JavaRuntimeResolution java)
    {
        var args = new List<string>();
        if (direct.MemoryFromProfile)
        {
            args.Add($"-Xms{profile.JavaMemoryMin}");
            args.Add($"-Xmx{profile.JavaMemoryMax}");
        }

        args.AddRange(direct.JvmArguments.Select(Quote));
        args.AddRange(profile.AdditionalJvmArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !token.Equals("nogui", StringComparison.OrdinalIgnoreCase)));
        args.AddRange(direct.MainArguments.Select(Quote));
        if (!string.IsNullOrWhiteSpace(profile.AdditionalServerArguments))
        {
            args.Add(profile.AdditionalServerArguments);
        }

        var scriptDirectory = launch.Script is not null
            ? Path.GetDirectoryName(Path.Combine(profile.ServerRootFolder, launch.Script))
            : null;
        var startInfo = new ProcessStartInfo
        {
            FileName = java.ExecutablePath,
            Arguments = string.Join(' ', args),
            WorkingDirectory = !string.IsNullOrWhiteSpace(profile.WorkingDirectory)
                ? ResolvePath(profile.WorkingDirectory, profile.ServerRootFolder)
                : scriptDirectory ?? profile.ServerRootFolder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ApplyJavaEnvironment(startInfo, java);
        return startInfo;

        static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;
    }

    /// <summary>Environment variables the pack's script reads (e.g. ATM10_RESTART=false), with "{java}" replaced.</summary>
    private static void ApplyLaunchEnvironment(ProcessStartInfo startInfo, LaunchAnalysis? launch, JavaRuntimeResolution? java)
    {
        if (launch is null)
        {
            return;
        }

        foreach (var (name, value) in launch.Environment)
        {
            if (value == "{java}")
            {
                if (java is not null)
                {
                    startInfo.Environment[name] = java.ExecutablePath;
                }

                continue;
            }

            startInfo.Environment[name] = value;
        }
    }

    private static void ApplyJavaEnvironment(ProcessStartInfo startInfo, JavaRuntimeResolution? javaRuntime)
    {
        if (javaRuntime is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(javaRuntime.JavaHome))
        {
            return;
        }

        startInfo.Environment["JAVA_HOME"] = javaRuntime.JavaHome;
        if (!string.IsNullOrWhiteSpace(javaRuntime.JavaBinDirectory))
        {
            var existingPath = startInfo.Environment.TryGetValue("PATH", out var path)
                ? path
                : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            startInfo.Environment["PATH"] = string.IsNullOrWhiteSpace(existingPath)
                ? javaRuntime.JavaBinDirectory
                : string.Join(Path.PathSeparator, javaRuntime.JavaBinDirectory, existingPath);
        }
    }

    public IReadOnlyList<string> ReconnectRunningServers(IEnumerable<ServerProfile> profiles)
    {
        var records = _runningServers.Load();
        var reconnected = new List<string>();
        foreach (var profile in profiles)
        {
            if (!records.TryGetValue(profile.Id, out var record) || _processes.ContainsKey(profile.Id))
            {
                continue;
            }

            var process = TryOpenProcess(record);
            if (process is null)
            {
                _runningServers.Remove(profile.Id);
                AppendActivity(profile, "The server stopped while the manager was closed.");
                continue;
            }

            var managed = new ManagedServerProcess(process, profile) { Reconnected = true };
            _processes[profile.Id] = managed;
            ResetPlayers(profile, MinecraftOutputParser.ReadMaxPlayers(profile.ServerRootFolder));

            // The console pipes ended with the previous manager; follow the server's own log file instead.
            var logFile = Path.Combine(ServerFolderInspector.GetServerDirectory(profile), "logs", "latest.log");
            managed.Tailer = new LogFileTailer(logFile, line => AppendProcessOutput(profile, "log", line));

            // It may still be loading (the manager restarted for an update during a long start): its log says.
            // Up for a long time without a "Done" line in its log (rotated, or an unusual log setup): no pack takes
            // that long to load, so treat it as up rather than block its backups and restarts.
            var ready = LogShowsReady(logFile) || DateTimeOffset.UtcNow - record.StartedAt > TimeSpan.FromMinutes(20);
            managed.ServerReady = ready;
            managed.SawGameOutput = true;
            StartScriptWatch(profile, managed);

            SetState(profile, ServerStatus.Online, $"{(ready ? "Online" : "Loading")} (PID {process.Id})", process.Id, startedAt: record.StartedAt,
                readyAt: ready ? record.StartedAt : null);
            GetRuntimeState(profile).ScheduleAnchor = record.ScheduleAnchor ?? record.StartedAt;
            AppendActivity(profile, $"Reconnected to the running server (PID {process.Id}).");
            reconnected.Add(profile.ServerName);
            _ = RefreshPlayersAsync(profile, CancellationToken.None);

            process.Exited += async (_, _) => await OnProcessExitedAsync(profile, managed);
            process.EnableRaisingEvents = true;
        }

        return reconnected;
    }

    /// <summary>
    /// For servers started through a script: notices when Java exits without the manager stopping it and the
    /// script's own restart loop starts it again, which the manager would otherwise never see.
    /// </summary>
    /// <summary>How long a start script gets to start Java again after it exits (ATM10 waits 10 seconds).</summary>
    private static readonly TimeSpan ScriptRestartGrace = TimeSpan.FromSeconds(30);

    private void WatchScriptJavaExit(ServerProfile profile, ManagedServerProcess managed, Process java)
    {
        try
        {
            java.EnableRaisingEvents = true;
            java.Exited += (_, _) => OnScriptJavaExited(profile, managed, java);
            if (java.HasExited)
            {
                OnScriptJavaExited(profile, managed, java);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Cannot watch the Java of {ServerName} for its exit", profile.ServerName);
        }
    }

    private void OnScriptJavaExited(ServerProfile profile, ManagedServerProcess managed, Process java)
    {
        lock (managed.StopLock)
        {
            // Java exits with 0 after "/stop" (an op in game, or the console). The script would start it again (its
            // own loop, or a pack restart setting the manager could not turn off): end the script, so stop means stop.
            // Crashes (any other exit code) are left to the script and "Restart after a crash".
            if (managed.ExpectedStop || !managed.ServerReady || managed.Process.HasExited || TryGetExitCode(java) != 0)
            {
                return;
            }

            managed.ExpectedStop = true;
        }

        ProcessTree.Suspend(managed.Process);
        AppendActivity(profile, "The server was stopped from in game or its console; ending its start script so it does not start again.");
        try
        {
            managed.Process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Ending the start script of {ServerName} failed", profile.ServerName);
        }
    }

    private void StartScriptWatch(ServerProfile profile, ManagedServerProcess managed)
    {
        if (ProcessTree.IsScriptWrapper(managed.Process))
        {
            managed.ScriptWatch = new Timer(_ => CheckScriptJava(profile, managed), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }
    }

    private void CheckScriptJava(ServerProfile profile, ManagedServerProcess managed)
    {
        if (!Monitor.TryEnter(managed))
        {
            return;
        }

        try
        {
            if (managed.ExpectedStop || managed.Process.HasExited)
            {
                return;
            }

            var java = ProcessTree.FindJavaDescendants(managed.Process);
            var current = java.FirstOrDefault();
            foreach (var other in java.Skip(1))
            {
                other.Dispose();
            }

            var previous = managed.JavaProcess;
            if (previous is not null && previous.Id == current?.Id)
            {
                current.Dispose();
                return;
            }

            managed.JavaProcess = current;
            if (current is not null)
            {
                WatchScriptJavaExit(profile, managed, current);
            }

            if (previous is null)
            {
                if (current is not null && managed.WaitingForScriptRestart)
                {
                    managed.WaitingForScriptRestart = false;
                    SetState(profile, ServerStatus.Online, $"Loading (PID {managed.Process.Id})", managed.Process.Id, startedAt: DateTimeOffset.UtcNow,
                        keepScheduleAnchor: true);
                }
                else if (current is null && managed.WaitingForScriptRestart &&
                         DateTimeOffset.UtcNow - managed.JavaGoneSince > ScriptRestartGrace)
                {
                    // The script is not starting Java again (run.bat, for example, waits at "pause" for a key
                    // that never comes). End it, so the exit is handled like any other: a clean exit counts as
                    // stopped, anything else as a crash (with "Restart on crash" if enabled).
                    managed.WaitingForScriptRestart = false;
                    managed.ExpectedStop = managed.LastJavaExitCode == 0;
                    AppendActivity(profile, "The start script did not restart the server; ending the script.");
                    managed.Process.Kill(entireProcessTree: true);
                }

                return;
            }

            // The Java the manager knew has exited. If it never finished starting, it was a step of the script
            // (e.g. a modloader installer run) rather than the server.
            var wasReady = managed.ServerReady;
            managed.ServerReady = false;
            var exitCode = TryGetExitCode(previous);
            previous.Dispose();
            if (!wasReady)
            {
                return;
            }

            ResetPlayers(profile, MinecraftOutputParser.ReadMaxPlayers(profile.ServerRootFolder));
            if (exitCode == 0)
            {
                AppendActivity(profile, current is not null
                    ? "The server stopped and its start script started it again."
                    : "The server stopped by itself (exit code 0).");
            }
            else
            {
                var exit = exitCode is { } code ? $"exit code {code}" : "an unknown exit code";
                SetState(profile, ServerStatus.Crashed, $"Crashed with {exit}; the start script is restarting it", lastCrashAt: DateTimeOffset.UtcNow,
                    crashReason: exit, crashFollowUp: "Its start script is restarting it.");
                AppendLog(profile, "activity", $"Server crashed with {exit}. Its start script is restarting it.");
            }

            if (current is not null)
            {
                // The script started Java again by itself: the restart schedule stays on its times.
                SetState(profile, ServerStatus.Online, $"Loading (PID {managed.Process.Id})", managed.Process.Id, startedAt: DateTimeOffset.UtcNow,
                    keepScheduleAnchor: true);
            }
            else
            {
                managed.WaitingForScriptRestart = true;
                managed.JavaGoneSince = DateTimeOffset.UtcNow;
                managed.LastJavaExitCode = exitCode;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Script watch for {ServerName} failed", profile.ServerName);
        }
        finally
        {
            Monitor.Exit(managed);
        }
    }

    private Process? TryOpenProcess(RunningServerRecord record)
    {
        try
        {
            var process = Process.GetProcessById(record.ProcessId);
            // A matching start time means it is still the same process, not a reused PID.
            if (!process.HasExited &&
                Math.Abs((process.StartTime.ToUniversalTime() - record.ProcessStartTimeUtc).TotalSeconds) < 2)
            {
                return process;
            }

            process.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Process {ProcessId} is no longer running", record.ProcessId);
        }

        return null;
    }

    /// <summary>True when the server's current log has its "Done (...)!" line.</summary>
    private static bool LogShowsReady(string logFile)
    {
        try
        {
            using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (MinecraftOutputParser.IsServerReady(line))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No log to go by: assume it is up, as before.
            return true;
        }
    }

    private void RememberRunning(ServerProfile profile, Process process, DateTimeOffset startedAt, DateTimeOffset scheduleAnchor)
    {
        try
        {
            _runningServers.Set(profile.Id, new RunningServerRecord(process.Id, process.StartTime.ToUniversalTime(), startedAt, scheduleAnchor));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Could not record the process of {ServerName}; it cannot be reconnected after a restart", profile.ServerName);
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes sure RCON is on and matches the profile, so the manager can still send commands to the server
    /// after the manager itself restarts (the console pipe does not survive that).
    /// </summary>
    private async Task EnsureRconAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        try
        {
            var properties = ServerFolderInspector.ReadProperties(ServerFolderInspector.GetServerDirectory(profile));
            if (profile.Rcon.Enabled &&
                properties.TryGetValue("enable-rcon", out var enabled) && enabled.Equals("true", StringComparison.OrdinalIgnoreCase) &&
                properties.TryGetValue("rcon.password", out var password) && password == profile.Rcon.Password &&
                properties.TryGetValue("rcon.port", out var port) && port == profile.Rcon.Port.ToString())
            {
                return;
            }

            var wasEnabled = profile.Rcon.Enabled;
            if (!wasEnabled && ServerFolderInspector.ImportRcon(profile, properties))
            {
                AppendActivity(profile, "Using the RCON settings from server.properties.");
            }
            else
            {
                ServerFolderInspector.EnableRcon(profile, await _profileRepository.GetAllAsync(cancellationToken));
                AppendActivity(profile, wasEnabled
                    ? "RCON settings were missing from server.properties and have been restored."
                    : "RCON turned on, so the manager can reconnect to this server after the manager restarts.");
            }

            var rcon = (profile.Rcon.Enabled, profile.Rcon.Host, profile.Rcon.Port, profile.Rcon.Password);
            await _profileRepository.UpdateAsync(profile, p =>
            {
                (p.Rcon.Enabled, p.Rcon.Host, p.Rcon.Port, p.Rcon.Password) = rcon;
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not set up RCON for {ServerName}", profile.ServerName);
        }
    }

    /// <summary>A line Minecraft's logger wrote ("[12:00:00] [main/INFO] ..."), as opposed to Java's own errors.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\[[^\]]*/(INFO|WARN|ERROR|DEBUG|FATAL)\]")]
    private static partial System.Text.RegularExpressions.Regex GameLogLine();

    private sealed class ManagedServerProcess
    {
        public ManagedServerProcess(Process process, ServerProfile profile)
        {
            Process = process;
            Profile = profile;
        }

        public Process Process { get; }
        public ServerProfile Profile { get; }
        public bool ExpectedStop { get; set; }

        public object StopLock { get; } = new();
        public TaskCompletionSource? PendingPlayerList { get; set; }

        /// <summary>Started by an earlier run of the manager: no console pipes, commands go over RCON.</summary>
        public bool Reconnected { get; init; }

        public LogFileTailer? Tailer { get; set; }

        /// <summary>Watches the Java process under a start script; null when Java was launched directly.</summary>
        public Timer? ScriptWatch { get; set; }

        public Process? JavaProcess { get; set; }

        /// <summary>The current Java process printed its "Done (...)! For help" line.</summary>
        public bool ServerReady { get; set; }

        public bool WaitingForScriptRestart { get; set; }

        public DateTimeOffset JavaGoneSince { get; set; }

        public int? LastJavaExitCode { get; set; }

        /// <summary>Started with the recorded Java command rather than the pack's script.</summary>
        public bool RecordedStart { get; init; }

        /// <summary>A script run whose Java command is still to be recorded once the server is ready.</summary>
        public bool RecordWhenReady { get; set; }

        /// <summary>Minecraft has written at least one log line, so Java got as far as starting the game.</summary>
        public bool SawGameOutput { get; set; }
    }
}
