using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Presentation.Views;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IServerProfileRepository _profileRepository;
    private readonly ISettingsService _settingsService;
    private readonly IServerProcessService _serverProcessService;
    private readonly IBackupService _backupService;
    private readonly ICurseForgeService _curseForgeService;
    private readonly IModpackUpdateService _modpackUpdateService;
    private readonly IRestartSchedulerService _restartSchedulerService;
    private readonly IAdminMessageService _adminMessageService;
    private readonly ILogService _logService;
    private readonly AppDataPaths _paths;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Dictionary<Guid, string> _lastAutofilledCurseForgeReferences = new();
    private CancellationTokenSource? _curseForgeAutofillCancellation;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartCommand))]
    [NotifyCanExecuteChangedFor(nameof(KillCommand))]
    [NotifyCanExecuteChangedFor(nameof(BackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestCurseForgeCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviewUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendConsoleCommandCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendBroadcastCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteProfileCommand))]
    private ServerProfile? selectedProfile;

    [ObservableProperty]
    private ServerRuntimeState? selectedRuntimeState;

    [ObservableProperty]
    private BackupEntry? selectedBackup;

    [ObservableProperty]
    private AppSettings settings = new();

    [ObservableProperty]
    private string statusMessage = "Ready";

    [ObservableProperty]
    private string currentOperationText = "Idle";

    [ObservableProperty]
    private double currentProgressPercent;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartCommand))]
    [NotifyCanExecuteChangedFor(nameof(KillCommand))]
    [NotifyCanExecuteChangedFor(nameof(BackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviewUpdateCommand))]
    private bool isBusy;

    [ObservableProperty]
    private int selectedTabIndex;

    [ObservableProperty]
    private string consoleCommandText = string.Empty;

    [ObservableProperty]
    private string broadcastMessageText = string.Empty;

    [ObservableProperty]
    private string curseForgeApiKeyInput = string.Empty;

    [ObservableProperty]
    private string logFilter = string.Empty;

    [ObservableProperty]
    private string latestUpdateMessage = "No update check has run.";

    [ObservableProperty]
    private DateTimeOffset? nextRestart;

    public ObservableCollection<ServerProfile> Profiles { get; } = new();
    public ObservableCollection<ServerLogEntry> Logs { get; } = new();
    public ObservableCollection<ServerLogEntry> ActivityFeed { get; } = new();
    public ObservableCollection<BackupEntry> Backups { get; } = new();
    public ObservableCollection<FileChangePreview> UpdatePreview { get; } = new();
    public string ManualDownloadsDirectory => _paths.ManualDownloads;
    public Array ServerStatuses { get; } = Enum.GetValues<ServerStatus>();
    public Array ReleaseTypes { get; } = Enum.GetValues<CurseForgeReleaseType>();
    public Array ModLoaders { get; } = Enum.GetValues<ModLoaderType>();
    public Array UpdateModes { get; } = Enum.GetValues<ModpackUpdateMode>();
    public Array UpdateStrategies { get; } = Enum.GetValues<UpdateStrategy>();

    public MainViewModel(
        IServerProfileRepository profileRepository,
        ISettingsService settingsService,
        IServerProcessService serverProcessService,
        IBackupService backupService,
        ICurseForgeService curseForgeService,
        IModpackUpdateService modpackUpdateService,
        IRestartSchedulerService restartSchedulerService,
        IAdminMessageService adminMessageService,
        ILogService logService,
        AppDataPaths paths,
        ILogger<MainViewModel> logger)
    {
        _profileRepository = profileRepository;
        _settingsService = settingsService;
        _serverProcessService = serverProcessService;
        _backupService = backupService;
        _curseForgeService = curseForgeService;
        _modpackUpdateService = modpackUpdateService;
        _restartSchedulerService = restartSchedulerService;
        _adminMessageService = adminMessageService;
        _logService = logService;
        _paths = paths;
        _logger = logger;

        _logService.LogReceived += OnLogReceived;
        _serverProcessService.StateChanged += OnStateChanged;
    }

    public async Task LoadAsync()
    {
        Settings = await _settingsService.GetAsync(CancellationToken.None);
        var profiles = await _profileRepository.GetAllAsync(CancellationToken.None);
        Profiles.Clear();
        foreach (var profile in profiles)
        {
            if (profile.CurseForge.Enabled && !string.IsNullOrWhiteSpace(profile.CurseForge.ModpackReference))
            {
                await EnsureCurseForgeMetadataAsync(profile, CancellationToken.None);
            }

            if (MigrateProfilePaths(profile))
            {
                await _profileRepository.SaveAsync(profile, CancellationToken.None);
            }

            Profiles.Add(profile);
        }

        if (Profiles.Count == 0)
        {
            var profile = CreateProfile("New Server");
            await _profileRepository.SaveAsync(profile, CancellationToken.None);
            Profiles.Add(profile);
        }

        SelectedProfile = Profiles.FirstOrDefault();
        StatusMessage = "Loaded profiles.";
    }

    partial void OnSelectedProfileChanged(ServerProfile? value)
    {
        Logs.Clear();
        ActivityFeed.Clear();
        Backups.Clear();
        UpdatePreview.Clear();

        if (value is null)
        {
            SelectedRuntimeState = null;
            return;
        }

        SelectedRuntimeState = _serverProcessService.GetRuntimeState(value);
        foreach (var entry in _logService.GetRecent(value.Id, 500))
        {
            AddLogEntry(entry);
        }

        _ = RefreshBackupsAsync();
        _ = RefreshNextRestartAsync();
    }

    [RelayCommand]
    private async Task NewProfileAsync()
    {
        var baseDirectory = GetDefaultServerBaseDirectory();
        var dialog = new NewProfileDialogWindow(baseDirectory)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var profile = CreateProfile(dialog.ProfileName);
        await _profileRepository.SaveAsync(profile, CancellationToken.None);
        Profiles.Add(profile);
        SelectedProfile = profile;
        SelectedTabIndex = 1;
        StatusMessage = "Created a new server profile.";
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task SaveProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await _profileRepository.SaveAsync(SelectedProfile, CancellationToken.None);
        await RefreshNextRestartAsync();
        StatusMessage = "Profile saved.";
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (MessageBox.Show(
                $"Delete profile '{SelectedProfile.ServerName}'? Server files are not deleted.",
                "Delete Profile",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var id = SelectedProfile.Id;
        await _profileRepository.DeleteAsync(id, CancellationToken.None);
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        StatusMessage = "Profile deleted.";
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task StartAsync() => await RunBusyAsync("Starting server", token => _serverProcessService.StartAsync(SelectedProfile!, token));

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task StopAsync() => await RunBusyAsync("Stopping server", token => _serverProcessService.StopAsync(SelectedProfile!, null, token));

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task RestartAsync() => await RunBusyAsync("Restarting server", token => _serverProcessService.RestartAsync(SelectedProfile!, token));

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task KillAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (Settings.ConfirmBeforeDestructiveOperations &&
            MessageBox.Show("Force kill the server process?", "Force Kill", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync("Killing server", token => _serverProcessService.KillAsync(SelectedProfile, token));
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task SendConsoleCommandAsync()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(ConsoleCommandText))
        {
            return;
        }

        var command = ConsoleCommandText;
        ConsoleCommandText = string.Empty;
        var result = await _serverProcessService.SendCommandAsync(SelectedProfile, command, CancellationToken.None);
        StatusMessage = result.Success ? "Command sent." : result.Message;
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task SendBroadcastAsync()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(BroadcastMessageText))
        {
            return;
        }

        var result = await _adminMessageService.BroadcastAsync(SelectedProfile, BroadcastMessageText, CancellationToken.None);
        StatusMessage = result.Success ? "Broadcast sent." : result.Message;
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task BackupAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await RunBusyAsync("Creating backup", async token =>
        {
            var result = await _backupService.CreateBackupAsync(SelectedProfile, "Manual", CreateProgress(), token);
            await RefreshBackupsAsync();
            return result.Success ? OperationResult.Ok(result.Message) : OperationResult.Fail(result.Message, result.Exception);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRestoreBackup))]
    private async Task RestoreBackupAsync()
    {
        if (SelectedProfile is null || SelectedBackup is null)
        {
            return;
        }

        if (MessageBox.Show(
                $"Restore backup '{Path.GetFileName(SelectedBackup.FilePath)}'? Existing files in the backup will be overwritten.",
                "Restore Backup",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync("Restoring backup", token => _backupService.RestoreBackupAsync(SelectedProfile, SelectedBackup, CreateProgress(), token));
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task RefreshBackupsAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var backups = await _backupService.GetBackupsAsync(SelectedProfile.Id, CancellationToken.None);
        Backups.Clear();
        foreach (var backup in backups)
        {
            Backups.Add(backup);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private void RefreshLogs()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        Logs.Clear();
        ActivityFeed.Clear();
        foreach (var entry in _logService.GetRecent(SelectedProfile.Id, 1000).Where(MatchesLogFilter))
        {
            AddLogEntry(entry);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task TestCurseForgeAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await RunBusyAsync("Testing CurseForge", async token =>
        {
            await EnsureCurseForgeMetadataAsync(token);

            var apiKey = await _curseForgeService.ValidateApiKeyAsync(token);
            if (!apiKey.Success)
            {
                LatestUpdateMessage = apiKey.Message;
                return apiKey;
            }

            if (string.IsNullOrWhiteSpace(SelectedProfile.CurseForge.ModpackReference) &&
                !SelectedProfile.CurseForge.ProjectId.HasValue)
            {
                LatestUpdateMessage = "CurseForge API key is valid. Add a modpack URL, slug, or project ID to test the pack.";
                return OperationResult.Ok(LatestUpdateMessage);
            }

            var modpack = await _curseForgeService.ResolveModpackAsync(SelectedProfile, token);
            if (!modpack.Success || modpack.Value is null)
            {
                LatestUpdateMessage = modpack.Message;
                return OperationResult.Fail(modpack.Message, modpack.Exception);
            }

            var files = await _curseForgeService.GetFilesAsync(SelectedProfile, token);
            if (!files.Success || files.Value is null)
            {
                LatestUpdateMessage = files.Message;
                return OperationResult.Fail(files.Message, files.Exception);
            }

            LatestUpdateMessage = $"Resolved '{modpack.Value.Name}' ({modpack.Value.ProjectId}). Found {files.Value.Count} file(s).";
            return OperationResult.Ok(LatestUpdateMessage);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task CheckForUpdatesAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await RunBusyAsync("Checking for updates", async token =>
        {
            await EnsureCurseForgeMetadataAsync(token);

            var result = await _modpackUpdateService.CheckForUpdateAsync(SelectedProfile, token);
            LatestUpdateMessage = result.Success && result.Value is not null ? result.Value.Message : result.Message;
            return result.Success ? OperationResult.Ok(LatestUpdateMessage) : OperationResult.Fail(result.Message, result.Exception);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task PreviewUpdateAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var previous = SelectedProfile.CurseForge.UpdateStrategy;
        SelectedProfile.CurseForge.UpdateStrategy = UpdateStrategy.StagingPreview;
        await RunBusyAsync("Preparing update preview", async token =>
        {
            await EnsureCurseForgeMetadataAsync(token);

            var result = await _modpackUpdateService.UpdateServerAsync(SelectedProfile, new ModpackUpdateRequest(), CreateProgress(), token);
            UpdatePreview.Clear();
            if (result.Value is not null)
            {
                foreach (var change in result.Value.Changes)
                {
                    UpdatePreview.Add(change);
                }
            }

            return result.Success ? OperationResult.Ok(result.Message) : OperationResult.Fail(result.Message, result.Exception);
        });
        SelectedProfile.CurseForge.UpdateStrategy = previous;
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task UpdateNowAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (Settings.ConfirmBeforeDestructiveOperations &&
            MessageBox.Show("Update this server now? A staged update will be applied and protected files will be preserved.",
                "Update Server",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync("Updating server", async token =>
        {
            await EnsureCurseForgeMetadataAsync(token);

            var result = await _modpackUpdateService.UpdateServerAsync(SelectedProfile, new ModpackUpdateRequest
            {
                RestartAfterUpdate = SelectedProfile.CurseForge.RestartAfterUpdate
            }, CreateProgress(), token);

            if (result.Value?.Changes is not null)
            {
                UpdatePreview.Clear();
                foreach (var change in result.Value.Changes)
                {
                    UpdatePreview.Add(change);
                }
            }

            return result.Success ? OperationResult.Ok(result.Message) : OperationResult.Fail(result.Message, result.Exception);
        });
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task RefreshNextRestartAsync()
    {
        if (SelectedProfile is null)
        {
            NextRestart = null;
            return;
        }

        NextRestart = await _restartSchedulerService.GetNextRestartAsync(SelectedProfile, CancellationToken.None);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        await _settingsService.SaveAsync(Settings, CancellationToken.None);
        StatusMessage = "Settings saved.";
    }

    [RelayCommand]
    private async Task SaveApiKeyAsync()
    {
        await _settingsService.SetCurseForgeApiKeyAsync(CurseForgeApiKeyInput, CancellationToken.None);
        CurseForgeApiKeyInput = string.Empty;
        StatusMessage = "CurseForge API key saved with Windows DPAPI protection.";
    }

    public async Task EnsureCurseForgeMetadataAsync(CancellationToken cancellationToken)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        await EnsureCurseForgeMetadataAsync(SelectedProfile, cancellationToken);
    }

    private async Task EnsureCurseForgeMetadataAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        var reference = profile.CurseForge.ModpackReference?.Trim();
        if (string.IsNullOrWhiteSpace(reference))
        {
            return;
        }

        var profileId = profile.Id;
        var referenceChanged = !_lastAutofilledCurseForgeReferences.TryGetValue(profileId, out var cachedReference) ||
                               !string.Equals(cachedReference, reference, StringComparison.OrdinalIgnoreCase);

        if (!referenceChanged &&
            profile.CurseForge.ProjectId.HasValue &&
            !string.IsNullOrWhiteSpace(profile.CurseForge.MinecraftVersion))
        {
            return;
        }

        _curseForgeAutofillCancellation?.Cancel();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _curseForgeAutofillCancellation = linkedCts;

        try
        {
            await Task.Delay(300, linkedCts.Token);

            var lookupProfile = new ServerProfile
            {
                CurseForge = new CurseForgeModpackSettings
                {
                    ModpackReference = reference
                }
            };

            var modpack = await _curseForgeService.ResolveModpackAsync(lookupProfile, linkedCts.Token);
            if (!modpack.Success || modpack.Value is null)
            {
                return;
            }

            if (!string.Equals(profile.CurseForge.ModpackReference?.Trim(), reference, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            profile.CurseForge.ProjectId = modpack.Value.ProjectId;

            var latestServerPack = await _curseForgeService.GetLatestServerPackFileAsync(
                modpack.Value.ProjectId,
                new CurseForgeModpackSettings
                {
                    PreferredReleaseType = profile.CurseForge.PreferredReleaseType,
                    ModLoader = ModLoaderType.Unknown
                },
                linkedCts.Token);

            var minecraftVersion = latestServerPack.Success && latestServerPack.Value is not null
                ? ExtractMinecraftVersion(latestServerPack.Value.GameVersions)
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(minecraftVersion))
            {
                profile.CurseForge.MinecraftVersion = minecraftVersion;
            }
            else if (referenceChanged)
            {
                profile.CurseForge.MinecraftVersion = string.Empty;
            }

            _lastAutofilledCurseForgeReferences[profileId] = reference;
            await _profileRepository.SaveAsync(profile, CancellationToken.None);
            if (SelectedProfile?.Id == profileId)
            {
                OnPropertyChanged(nameof(SelectedProfile));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CurseForge metadata autofill failed");
        }
        finally
        {
            if (ReferenceEquals(_curseForgeAutofillCancellation, linkedCts))
            {
                _curseForgeAutofillCancellation = null;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private void OpenServerFolder()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(SelectedProfile.ServerRootFolder))
        {
            return;
        }

        Directory.CreateDirectory(SelectedProfile.ServerRootFolder);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{SelectedProfile.ServerRootFolder}\"",
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private void OpenManualDownloadsFolder()
    {
        Directory.CreateDirectory(ManualDownloadsDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{ManualDownloadsDirectory}\"",
            UseShellExecute = true
        });
    }

    private async Task RunBusyAsync(string operation, Func<CancellationToken, Task<OperationResult>> action)
    {
        IsBusy = true;
        CurrentOperationText = operation;
        CurrentProgressPercent = 0;
        using var cts = new CancellationTokenSource();
        try
        {
            var result = await action(cts.Token);
            StatusMessage = string.IsNullOrWhiteSpace(result.Message)
                ? (result.Success ? "Operation completed." : "Operation failed.")
                : result.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Operation} failed", operation);
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            CurrentOperationText = "Idle";
            CurrentProgressPercent = 0;
            SelectedRuntimeState = SelectedProfile is null ? null : _serverProcessService.GetRuntimeState(SelectedProfile);
        }
    }

    private IProgress<OperationProgress> CreateProgress() => new Progress<OperationProgress>(progress =>
    {
        CurrentOperationText = string.IsNullOrWhiteSpace(progress.Detail)
            ? progress.Operation
            : $"{progress.Operation}: {progress.Detail}";
        CurrentProgressPercent = Math.Clamp(progress.Percent, 0, 100);
    });

    private void OnLogReceived(object? sender, ServerLogEntry entry)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            if (SelectedProfile?.Id == entry.ServerId)
            {
                AddLogEntry(entry);
            }
        });
    }

    private void OnStateChanged(object? sender, ServerRuntimeState state)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            if (SelectedProfile?.Id == state.ServerId)
            {
                SelectedRuntimeState = state;
                StatusMessage = state.StatusMessage;
            }
        });
    }

    private void AddLogEntry(ServerLogEntry entry)
    {
        if (MatchesLogFilter(entry))
        {
            Logs.Add(entry);
            while (Logs.Count > 1000)
            {
                Logs.RemoveAt(0);
            }
        }

        if (entry.Kind is LogEntryKind.Activity or LogEntryKind.Crash or LogEntryKind.Error or LogEntryKind.Warning or LogEntryKind.PlayerJoined or LogEntryKind.PlayerLeft)
        {
            ActivityFeed.Insert(0, entry);
            while (ActivityFeed.Count > 200)
            {
                ActivityFeed.RemoveAt(ActivityFeed.Count - 1);
            }
        }
    }

    partial void OnLogFilterChanged(string value)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        Logs.Clear();
        foreach (var entry in _logService.GetRecent(SelectedProfile.Id, 1000).Where(MatchesLogFilter))
        {
            Logs.Add(entry);
        }
    }

    partial void OnSelectedBackupChanged(BackupEntry? value)
    {
        RestoreBackupCommand.NotifyCanExecuteChanged();
    }

    private bool MatchesLogFilter(ServerLogEntry entry)
    {
        return string.IsNullOrWhiteSpace(LogFilter) ||
               entry.Message.Contains(LogFilter, StringComparison.OrdinalIgnoreCase) ||
               entry.Source.Contains(LogFilter, StringComparison.OrdinalIgnoreCase) ||
               entry.Kind.ToString().Contains(LogFilter, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasSelectedProfile() => SelectedProfile is not null;
    private bool CanRunProfileCommand() => SelectedProfile is not null && !IsBusy;
    private bool CanRestoreBackup() => SelectedProfile is not null && SelectedBackup is not null && !IsBusy;

    private ServerProfile CreateProfile(string profileName)
    {
        var cleanName = SanitizeProfileFolderName(profileName);
        var serverRootBase = GetDefaultServerBaseDirectory();
        var serverRoot = Path.Combine(serverRootBase, cleanName);
        var backupDirectory = Path.Combine(_paths.Backups, cleanName);
        Directory.CreateDirectory(serverRoot);
        Directory.CreateDirectory(backupDirectory);

        return new ServerProfile
        {
            ServerName = string.IsNullOrWhiteSpace(profileName) ? cleanName : profileName.Trim(),
            ServerRootFolder = serverRoot,
            WorkingDirectory = serverRoot,
            JavaExecutablePath = string.IsNullOrWhiteSpace(Settings.DefaultJavaPath) ? "java" : Settings.DefaultJavaPath,
            Backup = new BackupSettings
            {
                BackupDirectory = backupDirectory
            }
        };
    }

    private string GetDefaultServerBaseDirectory()
    {
        var configured = Settings.DefaultServerDirectory;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return _paths.Servers;
        }

        try
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var legacyDirectories = new[]
            {
                documents,
                Path.Combine(documents, "MinecraftServers")
            };

            var fullPath = Path.GetFullPath(configured);
            if (legacyDirectories.Any(candidate =>
                    string.Equals(fullPath, Path.GetFullPath(candidate), StringComparison.OrdinalIgnoreCase)))
            {
                return _paths.Servers;
            }
        }
        catch
        {
            return _paths.Servers;
        }

        return configured;
    }

    private bool MigrateProfilePaths(ServerProfile profile)
    {
        var migratedBackupDirectory = _paths.MigrateLegacyPath(profile.Backup.BackupDirectory);
        if (!string.Equals(migratedBackupDirectory, profile.Backup.BackupDirectory, StringComparison.OrdinalIgnoreCase))
        {
            profile.Backup.BackupDirectory = migratedBackupDirectory;
            if (!string.IsNullOrWhiteSpace(migratedBackupDirectory))
            {
                Directory.CreateDirectory(migratedBackupDirectory);
            }
            return true;
        }

        return false;
    }

    private static string SanitizeProfileFolderName(string profileName)
    {
        var fallback = "New Server";
        var candidate = string.IsNullOrWhiteSpace(profileName) ? fallback : profileName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(candidate.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        sanitized = sanitized.TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private static string? ExtractMinecraftVersion(IEnumerable<string> gameVersions)
    {
        foreach (var version in gameVersions)
        {
            var match = Regex.Match(version ?? string.Empty, @"\d+\.\d+(?:\.\d+)?");
            if (match.Success)
            {
                return match.Value;
            }
        }

        return null;
    }
}
