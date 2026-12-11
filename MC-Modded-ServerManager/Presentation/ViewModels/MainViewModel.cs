using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Presentation.Dialogs;
using MC_Modded_ServerManager.Presentation.Views;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IServerProfileRepository _profileRepository;
    private readonly ISettingsService _settingsService;
    private readonly IStartupRegistrationService _startupRegistration;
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

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRestartWarningCommand))]
    private RestartWarning? selectedRestartWarning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveAdminMessageTemplateCommand))]
    private AdminMessageTemplate? selectedAdminMessageTemplate;

    /// <summary>Editable views of the selected profile's lists; items are shared, adds/removes are mirrored.</summary>
    public ObservableCollection<RestartWarning> RestartWarnings { get; } = new();
    public ObservableCollection<AdminMessageTemplate> AdminMessageTemplates { get; } = new();

    /// <summary>The selected profile's daily restart times as "04:00, 16:00".</summary>
    public string DailyRestartTimesText
    {
        get => SelectedProfile is null ? string.Empty : string.Join(", ", SelectedProfile.RestartSchedule.DailyRestartTimes);
        set
        {
            if (SelectedProfile is null)
            {
                return;
            }

            SelectedProfile.RestartSchedule.DailyRestartTimes = (value ?? string.Empty)
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            OnPropertyChanged();
        }
    }

    public ObservableCollection<ServerProfile> Profiles { get; } = new();

    /// <summary>Sidebar rows mirroring <see cref="Profiles"/> with live status.</summary>
    public ObservableCollection<ServerListItem> ServerItems { get; } = new();

    [ObservableProperty]
    private ServerListItem? selectedServerItem;

    public string AppVersion { get; } = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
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
        IStartupRegistrationService startupRegistration,
        AppDataPaths paths,
        ILogger<MainViewModel> logger)
    {
        _startupRegistration = startupRegistration;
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
        Profiles.CollectionChanged += (_, _) => SyncServerItems();
    }

    private async Task ShowEulaNoticeOnceAsync()
    {
        if (Settings.EulaNoticeShown)
        {
            return;
        }

        await DialogService.InfoAsync(
            "Minecraft EULA",
            "Minecraft servers require acceptance of the Minecraft End User License Agreement (EULA).\n\n" +
            "When this app installs or updates a server, it writes eula=true to eula.txt. " +
            "By running servers with this app, you agree to the Minecraft EULA.",
            "Read the Minecraft EULA",
            "https://aka.ms/MinecraftEULA");

        Settings.EulaNoticeShown = true;
        await _settingsService.SaveAsync(Settings, CancellationToken.None);
    }

    public async Task LoadAsync()
    {
        Settings = await _settingsService.GetAsync(CancellationToken.None);
        await ShowEulaNoticeOnceAsync();
        var profiles = await _profileRepository.GetAllAsync(CancellationToken.None);
        Profiles.Clear();
        var needsMetadata = new List<ServerProfile>();
        foreach (var profile in profiles)
        {
            if (profile.CurseForge.Enabled && !string.IsNullOrWhiteSpace(profile.CurseForge.ModpackReference))
            {
                if (profile.CurseForge.ProjectId.HasValue)
                {
                    // Stored metadata already belongs to this reference; don't treat it as changed on startup.
                    _lastAutofilledCurseForgeReferences[profile.Id] = profile.CurseForge.ModpackReference.Trim();
                }

                needsMetadata.Add(profile);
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
        _startupRegistration.Apply(Settings.StartWithWindows);
        _ = FillMissingCurseForgeMetadataAsync(needsMetadata);
        _ = StartAutoStartProfilesAsync();
    }

    private async Task StartAutoStartProfilesAsync()
    {
        foreach (var profile in Profiles.Where(profile => profile.AutoStart).ToList())
        {
            var state = _serverProcessService.GetRuntimeState(profile);
            if (state.Status is ServerStatus.Online or ServerStatus.Starting)
            {
                continue;
            }

            try
            {
                var result = await _serverProcessService.StartAsync(profile, CancellationToken.None);
                if (!result.Success)
                {
                    _logger.LogWarning("Auto-start failed for {ServerName}: {Message}", profile.ServerName, result.Message);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-start failed for {ServerName}", profile.ServerName);
            }
        }
    }

    private async Task FillMissingCurseForgeMetadataAsync(IReadOnlyList<ServerProfile> profiles)
    {
        // Sequential on purpose: each call cancels a pending autofill started before it.
        foreach (var profile in profiles)
        {
            try
            {
                await EnsureCurseForgeMetadataAsync(profile, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background CurseForge metadata fill failed for {ServerName}", profile.ServerName);
            }
        }
    }

    partial void OnSelectedServerItemChanged(ServerListItem? value)
    {
        if (value is not null && !ReferenceEquals(value.Profile, SelectedProfile))
        {
            SelectedProfile = value.Profile;
        }
    }

    private void SyncServerItems()
    {
        ServerItems.Clear();
        foreach (var profile in Profiles)
        {
            ServerItems.Add(new ServerListItem(profile, _serverProcessService.GetRuntimeState(profile)));
        }

        SelectedServerItem = ServerItems.FirstOrDefault(item => ReferenceEquals(item.Profile, SelectedProfile));
    }

    private void RefreshServerItem(ServerProfile profile)
    {
        ServerItems.FirstOrDefault(item => ReferenceEquals(item.Profile, profile))
            ?.Refresh(_serverProcessService.GetRuntimeState(profile));
    }

    partial void OnSelectedProfileChanged(ServerProfile? value)
    {
        SelectedServerItem = ServerItems.FirstOrDefault(item => ReferenceEquals(item.Profile, value));
        Logs.Clear();
        ActivityFeed.Clear();
        Backups.Clear();
        UpdatePreview.Clear();
        RestartWarnings.Clear();
        AdminMessageTemplates.Clear();
        OnPropertyChanged(nameof(DailyRestartTimesText));
        AddRestartWarningCommand.NotifyCanExecuteChanged();
        AddAdminMessageTemplateCommand.NotifyCanExecuteChanged();
        if (value is not null)
        {
            foreach (var warning in value.RestartSchedule.Warnings)
            {
                RestartWarnings.Add(warning);
            }

            foreach (var template in value.AdminMessages.Templates)
            {
                AdminMessageTemplates.Add(template);
            }
        }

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
        var profileName = await DialogService.ShowAsync<string>(new NewProfileDialogWindow(baseDirectory));
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return;
        }

        var profile = CreateProfile(profileName);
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
        RefreshServerItem(SelectedProfile);
        await RefreshNextRestartAsync();
        StatusMessage = "Profile saved.";
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private void AddRestartWarning()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var warning = new RestartWarning { SecondsBeforeRestart = 60, MessageTemplate = "Server restart in 1 minute." };
        SelectedProfile.RestartSchedule.Warnings.Add(warning);
        RestartWarnings.Add(warning);
        SelectedRestartWarning = warning;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveRestartWarning))]
    private void RemoveRestartWarning()
    {
        if (SelectedProfile is null || SelectedRestartWarning is null)
        {
            return;
        }

        SelectedProfile.RestartSchedule.Warnings.Remove(SelectedRestartWarning);
        RestartWarnings.Remove(SelectedRestartWarning);
        SelectedRestartWarning = null;
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private void AddAdminMessageTemplate()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var template = new AdminMessageTemplate { Message = "Welcome to {serverName}!" };
        SelectedProfile.AdminMessages.Templates.Add(template);
        AdminMessageTemplates.Add(template);
        SelectedAdminMessageTemplate = template;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveAdminMessageTemplate))]
    private void RemoveAdminMessageTemplate()
    {
        if (SelectedProfile is null || SelectedAdminMessageTemplate is null)
        {
            return;
        }

        SelectedProfile.AdminMessages.Templates.Remove(SelectedAdminMessageTemplate);
        AdminMessageTemplates.Remove(SelectedAdminMessageTemplate);
        SelectedAdminMessageTemplate = null;
    }

    private bool CanRemoveRestartWarning() => SelectedProfile is not null && SelectedRestartWarning is not null;
    private bool CanRemoveAdminMessageTemplate() => SelectedProfile is not null && SelectedAdminMessageTemplate is not null;

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (!await DialogService.ConfirmAsync(
                "Delete profile",
                $"Delete profile '{SelectedProfile.ServerName}'? Server files are not deleted.",
                "Delete profile",
                destructive: true))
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
            !await DialogService.ConfirmAsync(
                "Force kill",
                "Force kill the server process? Unsaved world changes since the last save are lost.",
                "Kill server",
                destructive: true))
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

        if (!await DialogService.ConfirmAsync(
                "Restore backup",
                $"Restore backup '{Path.GetFileName(SelectedBackup.FilePath)}'? Files in the server folder that are also in the backup will be overwritten.",
                "Restore backup",
                destructive: true))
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
            !await DialogService.ConfirmAsync(
                "Update server",
                "Update this server now? A staged update will be applied and protected files will be preserved.",
                "Update now"))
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
        _startupRegistration.Apply(Settings.StartWithWindows);
        StatusMessage = "Settings saved.";
    }

    [RelayCommand]
    private async Task SaveApiKeyAsync()
    {
        try
        {
            await _settingsService.SetCurseForgeApiKeyAsync(CurseForgeApiKeyInput, CancellationToken.None);
        }
        catch (PlatformNotSupportedException ex)
        {
            StatusMessage = ex.Message;
            return;
        }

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

            // Only overwrite a user-set version when the modpack reference itself changed.
            if (!string.IsNullOrWhiteSpace(minecraftVersion) &&
                (referenceChanged || string.IsNullOrWhiteSpace(profile.CurseForge.MinecraftVersion)))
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
        OpenFolder(SelectedProfile.ServerRootFolder);
    }

    [RelayCommand]
    private void ShowLogs() => SelectedTabIndex = 2;

    [RelayCommand]
    private void OpenManualDownloadsFolder()
    {
        Directory.CreateDirectory(ManualDownloadsDirectory);
        OpenFolder(ManualDownloadsDirectory);
    }

    /// <summary>Opens a folder in the platform's file manager (Explorer, Finder, ...).</summary>
    private void OpenFolder(string path)
    {
        var launcher = DialogService.MainWindow?.Launcher;
        if (launcher is null)
        {
            return;
        }

        _ = launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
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
        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedProfile?.Id == entry.ServerId)
            {
                AddLogEntry(entry);
            }
        });
    }

    private void OnStateChanged(object? sender, ServerRuntimeState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ServerItems.FirstOrDefault(item => item.Profile.Id == state.ServerId)?.Refresh(state);
            if (SelectedProfile?.Id == state.ServerId)
            {
                SelectedRuntimeState = state;
                // The service mutates one state object, so the setter alone would not notify bindings.
                OnPropertyChanged(nameof(SelectedRuntimeState));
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
        var baseName = SanitizeProfileFolderName(profileName);
        var displayBaseName = string.IsNullOrWhiteSpace(profileName) ? baseName : profileName.Trim();
        var serverRootBase = GetDefaultServerBaseDirectory();

        // Each profile needs its own server and backup folder; add " (2)", " (3)", ... when a name is taken.
        var cleanName = baseName;
        var displayName = displayBaseName;
        for (var suffix = 2; IsProfileFolderInUse(Path.Combine(serverRootBase, cleanName), Path.Combine(_paths.Backups, cleanName)); suffix++)
        {
            cleanName = $"{baseName} ({suffix})";
            displayName = $"{displayBaseName} ({suffix})";
        }

        var serverRoot = Path.Combine(serverRootBase, cleanName);
        var backupDirectory = Path.Combine(_paths.Backups, cleanName);
        Directory.CreateDirectory(serverRoot);
        Directory.CreateDirectory(backupDirectory);

        return new ServerProfile
        {
            ServerName = displayName,
            ServerRootFolder = serverRoot,
            WorkingDirectory = serverRoot,
            JavaExecutablePath = string.IsNullOrWhiteSpace(Settings.DefaultJavaPath) ? "java" : Settings.DefaultJavaPath,
            Backup = new BackupSettings
            {
                BackupDirectory = backupDirectory
            }
        };
    }

    private bool IsProfileFolderInUse(string serverRoot, string backupDirectory)
    {
        return Profiles.Any(profile =>
            PathsEqual(profile.ServerRootFolder, serverRoot) ||
            PathsEqual(profile.Backup.BackupDirectory, backupDirectory));
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string GetDefaultServerBaseDirectory()
    {
        var configured = Settings.DefaultServerDirectory;
        return string.IsNullOrWhiteSpace(configured) ? _paths.Servers : configured;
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
