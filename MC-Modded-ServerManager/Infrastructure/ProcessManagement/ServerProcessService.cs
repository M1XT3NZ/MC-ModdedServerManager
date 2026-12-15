using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

public sealed class ServerProcessService : IServerProcessService
{
    private readonly ConcurrentDictionary<Guid, ManagedServerProcess> _processes = new();
    private readonly ConcurrentDictionary<Guid, ServerRuntimeState> _states = new();
    private readonly ConcurrentDictionary<Guid, byte> _starting = new();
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
        if (!_starting.TryAdd(profile.Id, 0))
        {
            return OperationResult.Fail("Server is already starting.");
        }

        try
        {
            return await StartCoreAsync(profile, cancellationToken);
        }
        finally
        {
            _starting.TryRemove(profile.Id, out _);
        }
    }

    private async Task<OperationResult> StartCoreAsync(ServerProfile profile, CancellationToken cancellationToken)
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
            SetState(profile, ServerStatus.Starting, "Starting");
            await EnsureRconAsync(profile, cancellationToken);
            var useStartupScript = ShouldUseStartupScript(profile);
            var javaRuntime = await _javaRuntimeService.ResolveAsync(profile, cancellationToken);
            var resolvedJava = javaRuntime.Success ? javaRuntime.Value : null;
            if (resolvedJava is null)
            {
                if (!useStartupScript)
                {
                    SetState(profile, ServerStatus.Offline, "Start failed");
                    return OperationResult.Fail(javaRuntime.Message);
                }

                _logger.LogWarning(
                    "Java resolution failed for {ServerName}; launching startup script without Java environment overrides: {Message}",
                    profile.ServerName,
                    javaRuntime.Message);
                AppendActivity(profile, $"Java runtime could not be resolved ({javaRuntime.Message}). Starting the script with its own Java detection.");
            }

            if (ShouldUseStartupScript(profile) && ResolveStartupScriptPath(profile) is { Length: > 0 } script &&
                Path.GetDirectoryName(script) is { } scriptDirectory)
            {
                try
                {
                    if (!profile.MemoryManagedInArgsFile)
                    {
                        // First start under the manager: keep memory someone already set in the file.
                        var (fileMin, fileMax) = JavaMemory.ReadUserJvmArgs(scriptDirectory);
                        if (fileMax is not null)
                        {
                            profile.JavaMemoryMax = fileMax;
                            profile.JavaMemoryMin = fileMin is not null && JavaMemory.Validate(fileMin, fileMax) is null
                                ? fileMin
                                : JavaMemory.ToMegabytes(profile.JavaMemoryMin) <= JavaMemory.ToMegabytes(fileMax) ? profile.JavaMemoryMin : fileMax;
                            AppendActivity(profile, $"Using the memory from user_jvm_args.txt ({profile.JavaMemoryMin}–{profile.JavaMemoryMax}). Change it under Server Settings from now on.");
                        }

                        profile.MemoryManagedInArgsFile = true;
                        var (min, max) = (profile.JavaMemoryMin, profile.JavaMemoryMax);
                        await _profileRepository.UpdateAsync(profile, p =>
                        {
                            p.JavaMemoryMin = min;
                            p.JavaMemoryMax = max;
                            p.MemoryManagedInArgsFile = true;
                        }, cancellationToken);
                    }

                    if (JavaMemory.SyncUserJvmArgs(profile, scriptDirectory))
                    {
                        AppendActivity(profile, $"Memory set to {profile.JavaMemoryMin}–{profile.JavaMemoryMax} in user_jvm_args.txt.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not update user_jvm_args.txt for {ServerName}", profile.ServerName);
                }
            }

            var startInfo = CreateStartInfo(profile, resolvedJava);
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!process.Start())
            {
                SetState(profile, ServerStatus.Offline, "Failed to start");
                return OperationResult.Fail("Process failed to start.");
            }

            var managed = new ManagedServerProcess(process, profile);
            _processes[profile.Id] = managed;
            RememberRunning(profile, process);
            ResetPlayers(profile, MinecraftOutputParser.ReadMaxPlayers(profile.ServerRootFolder));

            process.OutputDataReceived += (_, e) => AppendProcessOutput(profile, "stdout", e.Data);
            process.ErrorDataReceived += (_, e) => AppendProcessOutput(profile, "stderr", e.Data);
            process.Exited += async (_, _) => await OnProcessExitedAsync(profile, managed);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            StartScriptWatch(profile, managed);

            SetState(profile, ServerStatus.Online, $"Online (PID {process.Id})", process.Id, startedAt: DateTimeOffset.UtcNow);
            AppendActivity(profile, "Server process started.");
            return OperationResult.Ok("Server started.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start server {ServerName}", profile.ServerName);
            SetState(profile, ServerStatus.Offline, "Start failed");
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

            await SendCommandAsync(profile, "stop", cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(options.Timeout);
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

    private static ProcessStartInfo CreateStartInfo(ServerProfile profile, JavaRuntimeResolution? javaRuntime)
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
                return commandStartInfo;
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
        _processes.TryRemove(new KeyValuePair<Guid, ManagedServerProcess>(profile.Id, managed));
        _runningServers.Remove(profile.Id);
        managed.Tailer?.Dispose();
        managed.ScriptWatch?.Dispose();
        managed.JavaProcess?.Dispose();
        if (managed.ExpectedStop)
        {
            SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
            return;
        }

        var exitCode = TryGetExitCode(managed.Process);
        if (exitCode == 0 && !ProcessTree.IsScriptWrapper(managed.Process))
        {
            // Java exits with 0 after "/stop" (an op in game, or the console): a normal stop, not a crash.
            AppendActivity(profile, "The server was stopped from in game or its console.");
            SetState(profile, ServerStatus.Offline, "Offline", lastStoppedAt: DateTimeOffset.UtcNow);
            return;
        }

        var exit = exitCode is { } code ? $"exit code {code}" : "an unknown exit code";
        SetState(profile, ServerStatus.Crashed, $"Crashed with {exit}", lastCrashAt: DateTimeOffset.UtcNow);
        AppendLog(profile, "activity", $"Server crashed with {exit}.");

        if (!profile.AutoRestartOnCrash)
        {
            return;
        }

        // A server that crashes on every start (a broken mod, a bad config) would otherwise restart forever.
        var recent = _crashTimes.GetOrAdd(profile.Id, _ => new Queue<DateTimeOffset>());
        lock (recent)
        {
            var now = DateTimeOffset.UtcNow;
            recent.Enqueue(now);
            while (recent.Count > 0 && now - recent.Peek() > CrashLoopWindow)
            {
                recent.Dequeue();
            }

            if (recent.Count > MaxCrashRestarts)
            {
                recent.Clear();
                var message = $"Crashed {MaxCrashRestarts + 1} times within {CrashLoopWindow.TotalMinutes:0} minutes; not restarting it again. Check the log for the cause.";
                SetState(profile, ServerStatus.Crashed, message);
                AppendLog(profile, "activity", message);
                return;
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(5));
        // Someone may have started (or deleted) it during the delay.
        if (!_processes.ContainsKey(profile.Id) && GetRuntimeState(profile).Status == ServerStatus.Crashed)
        {
            await StartAsync(profile, CancellationToken.None);
        }
    }

    private const int MaxCrashRestarts = 3;
    private static readonly TimeSpan CrashLoopWindow = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _crashTimes = new();

    private void SetState(
        ServerProfile profile,
        ServerStatus status,
        string message,
        int? processId = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? lastStoppedAt = null,
        DateTimeOffset? lastCrashAt = null)
    {
        var state = GetRuntimeState(profile);
        state.ServerName = profile.ServerName;
        state.Status = status;
        state.StatusMessage = message;
        if (processId.HasValue)
        {
            state.ProcessId = processId;
        }

        if (startedAt.HasValue)
        {
            state.StartedAt = startedAt;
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

        if (MinecraftOutputParser.IsServerReady(message) && _processes.TryGetValue(profile.Id, out var managed))
        {
            managed.ServerReady = true;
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

    private static void ApplyJavaEnvironment(ProcessStartInfo startInfo, JavaRuntimeResolution? javaRuntime)
    {
        if (javaRuntime is null)
        {
            return;
        }

        startInfo.Environment["ATM10_JAVA"] = javaRuntime.ExecutablePath;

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

            process.EnableRaisingEvents = true;
            process.Exited += async (_, _) => await OnProcessExitedAsync(profile, managed);
            // It was already running, so assume it had finished starting.
            managed.ServerReady = true;
            StartScriptWatch(profile, managed);

            SetState(profile, ServerStatus.Online, $"Online (PID {process.Id})", process.Id, startedAt: record.StartedAt);
            AppendActivity(profile, $"Reconnected to the running server (PID {process.Id}).");
            reconnected.Add(profile.ServerName);
            _ = RefreshPlayersAsync(profile, CancellationToken.None);

            if (process.HasExited)
            {
                // Exited between opening and subscribing; Exited may not fire for it.
                _ = OnProcessExitedAsync(profile, managed);
            }
        }

        return reconnected;
    }

    /// <summary>
    /// For servers started through a script: notices when Java exits without the manager stopping it and the
    /// script's own restart loop starts it again, which the manager would otherwise never see.
    /// </summary>
    /// <summary>How long a start script gets to start Java again after it exits (ATM10 waits 10 seconds).</summary>
    private static readonly TimeSpan ScriptRestartGrace = TimeSpan.FromSeconds(30);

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
            if (previous is null)
            {
                if (current is not null && managed.WaitingForScriptRestart)
                {
                    managed.WaitingForScriptRestart = false;
                    SetState(profile, ServerStatus.Online, $"Online (PID {managed.Process.Id})", managed.Process.Id, startedAt: DateTimeOffset.UtcNow);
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
                SetState(profile, ServerStatus.Crashed, $"Crashed with {exit}; the start script is restarting it", lastCrashAt: DateTimeOffset.UtcNow);
                AppendLog(profile, "activity", $"Server crashed with {exit}. Its start script is restarting it.");
            }

            if (current is not null)
            {
                SetState(profile, ServerStatus.Online, $"Online (PID {managed.Process.Id})", managed.Process.Id, startedAt: DateTimeOffset.UtcNow);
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

    private void RememberRunning(ServerProfile profile, Process process)
    {
        try
        {
            _runningServers.Set(profile.Id, new RunningServerRecord(process.Id, process.StartTime.ToUniversalTime(), DateTimeOffset.UtcNow));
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
    }
}
