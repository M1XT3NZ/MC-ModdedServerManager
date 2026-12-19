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
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using MC_Modded_ServerManager.Infrastructure.Networking;
using MC_Modded_ServerManager.Infrastructure.Scheduling;
using MC_Modded_ServerManager.Infrastructure.Storage;
using MC_Modded_ServerManager.Infrastructure.Updates;
using MC_Modded_ServerManager.Infrastructure.Windows;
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
    private readonly List<string> _commandHistory = new();
    private int _commandHistoryIndex;
    private readonly DispatcherTimer _uptimeTimer;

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
    [NotifyCanExecuteChangedFor(nameof(InstallModpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(DetectLaunchCommand))]
    [NotifyCanExecuteChangedFor(nameof(AcceptEulaCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetUpRconCommand))]
    [NotifyCanExecuteChangedFor(nameof(AllowFirewallCommand))]
    [NotifyCanExecuteChangedFor(nameof(DismissSetupCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenServerFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenBackupFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshBackupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshLogsCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshNextRestartCommand))]
    private ServerProfile? selectedProfile;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartCommand))]
    [NotifyCanExecuteChangedFor(nameof(KillCommand))]
    private ServerRuntimeState? selectedRuntimeState;

    /// <summary>"Up 2h 14m" while the server runs, otherwise empty.</summary>
    [ObservableProperty]
    private string uptimeText = string.Empty;

    /// <summary>Names of online players, or a hint when none or unknown.</summary>
    [ObservableProperty]
    private string playersText = string.Empty;

    [ObservableProperty]
    private bool hasCurseForgeApiKey;

    [ObservableProperty]
    private bool showSetupChecklist;

    public ObservableCollection<SetupStep> SetupSteps { get; } = new();

    public bool HasServers => Profiles.Count > 0;

    /// <summary>Profiles have been read from the database; until then neither the welcome screen nor the pages show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWelcome))]
    private bool isLoaded;

    /// <summary>True while the "Add a server" page is open on top of existing servers.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWelcome))]
    [NotifyPropertyChangedFor(nameof(ShowServerPages))]
    private bool isAddingServer;

    public bool ShowWelcome => IsLoaded && (!HasServers || IsAddingServer);

    public bool ShowServerPages => HasServers && !IsAddingServer;

    public string DefaultServerBaseDirectory => GetDefaultServerBaseDirectory();

    /// <summary>Log page filter by kind: All, Problems, Players or Activity.</summary>
    [ObservableProperty]
    private string logKindFilter = "All";

    public string[] LogKindFilters { get; } = ["All", "Problems", "Players", "Activity"];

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
    [NotifyCanExecuteChangedFor(nameof(InstallModpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestCurseForgeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshBackupsCommand))]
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
    private string latestUpdateMessage = string.Empty;

    /// <summary>The last check for this server found a newer modpack version; highlights "Update now".</summary>
    [ObservableProperty]
    private bool isModpackUpdateAvailable;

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
    /// <summary>What the user typed in "Daily at", kept as typed so separators don't vanish mid-edit.</summary>
    private string? _dailyRestartTimesInput;

    public string DailyRestartTimesText
    {
        get => _dailyRestartTimesInput ??
               (SelectedProfile is null ? string.Empty : string.Join(", ", SelectedProfile.RestartSchedule.DailyRestartTimes));
        set
        {
            if (SelectedProfile is null)
            {
                return;
            }

            // No change notification for this property here: re-formatting while typing would eat the comma.
            _dailyRestartTimesInput = value ?? string.Empty;
            var parts = _dailyRestartTimesInput.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var valid = new List<string>();
            var invalid = new List<string>();
            foreach (var part in parts)
            {
                if (ScheduleTime.TryParse(part, out var time))
                {
                    valid.Add(ScheduleTime.Format(time));
                }
                else
                {
                    invalid.Add(part);
                }
            }

            SelectedProfile.RestartSchedule.DailyRestartTimes = valid.Distinct().Order().ToList();
            DailyRestartTimesError = invalid.Count == 0
                ? string.Empty
                : $"Not a time of day: {string.Join(", ", invalid)}. Use 24-hour times like 04:00 or 16:30.";
            _ = RefreshNextRestartAsync();
        }
    }

    [ObservableProperty]
    private string dailyRestartTimesError = string.Empty;

    public ObservableCollection<ServerProfile> Profiles { get; } = new();

    /// <summary>Sidebar rows mirroring <see cref="Profiles"/> with live status.</summary>
    public ObservableCollection<ServerListItem> ServerItems { get; } = new();

    [ObservableProperty]
    private ServerListItem? selectedServerItem;

    public string AppVersion { get; } = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public ObservableCollection<ServerLogEntry> Logs { get; } = new();
    public ObservableCollection<ServerLogEntry> ActivityFeed { get; } = new();

    /// <summary>The dashboard console: every line, independent of the Logs page's search and kind filter.</summary>
    public ObservableCollection<ServerLogEntry> ConsoleLines { get; } = new();
    public ObservableCollection<BackupEntry> Backups { get; } = new();
    public ObservableCollection<FileChangePreview> UpdatePreview { get; } = new();
    public string ManualDownloadsDirectory => _paths.ManualDownloads;
    public Array ServerStatuses { get; } = Enum.GetValues<ServerStatus>();
    public Array ReleaseTypes { get; } = Enum.GetValues<CurseForgeReleaseType>();
    public Array ModLoaders { get; } = Enum.GetValues<ModLoaderType>();
    public Array UpdateModes { get; } = Enum.GetValues<ModpackUpdateMode>();
    // StagingPreview is what "Preview Changes" uses; as the saved strategy, "Update now" would never apply anything.
    public UpdateStrategy[] UpdateStrategies { get; } = [UpdateStrategy.SafeUpdate, UpdateStrategy.FullUpdate];

    private readonly INotificationService _notifications;
    private readonly AppUpdateService _appUpdates;
    private DispatcherTimer? _appUpdateTimer;

    /// <summary>A newer release of the manager, once a check has found one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAppUpdate))]
    [NotifyPropertyChangedFor(nameof(AppUpdateButtonText))]
    [NotifyCanExecuteChangedFor(nameof(InstallAppUpdateCommand))]
    private AppUpdateInfo? availableAppUpdate;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallAppUpdateCommand))]
    private bool isUpdatingApp;

    /// <summary>Result of the last update check, for App Settings.</summary>
    [ObservableProperty]
    private string appUpdateStatus = string.Empty;

    public bool HasAppUpdate => AvailableAppUpdate is not null;

    public string AppUpdateButtonText => AvailableAppUpdate is { } update ? $"Update to {update.Version}" : string.Empty;

    // ---- Server address (subdomain) ----
    private ServerAddressPlan? _addressPlan;
    private bool _loadingAddress;

    /// <summary>The app-wide domain, mirrored into Settings.BaseDomain.</summary>
    [ObservableProperty]
    private string addressDomain = string.Empty;

    [ObservableProperty]
    private string addressSubdomain = string.Empty;

    /// <summary>Why no records can be shown (bad domain or name); null when fine.</summary>
    [ObservableProperty]
    private string? addressError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAddressCommand))]
    private bool hasAddressPlan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAddressCommand))]
    private bool isCheckingAddress;

    /// <summary>Verified address of the selected server for the header; empty until checked.</summary>
    [ObservableProperty]
    private string playerAddress = string.Empty;

    public ObservableCollection<DnsRecordPlan> AddressRecords { get; } = new();

    public ObservableCollection<AddressCheckLine> AddressChecks { get; } = new();

    /// <summary>Firewall rule state per port; asking netsh on every checklist refresh would be slow.</summary>
    private readonly Dictionary<int, bool?> _firewallCache = new();

    private readonly IExtraModService _extraMods;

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
        INotificationService notifications,
        AppUpdateService appUpdates,
        IExtraModService extraMods,
        AppDataPaths paths,
        ILogger<MainViewModel> logger)
    {
        _extraMods = extraMods;
        _appUpdates = appUpdates;
        _startupRegistration = startupRegistration;
        _notifications = notifications;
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
        _profileRepository.ProfileUpdated += OnProfileUpdated;
        _serverProcessService.StateChanged += OnStateChanged;
        Profiles.CollectionChanged += (_, _) =>
        {
            SyncServerItems();
            OnPropertyChanged(nameof(HasServers));
            OnPropertyChanged(nameof(ShowWelcome));
            OnPropertyChanged(nameof(ShowServerPages));
        };

        _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _uptimeTimer.Tick += (_, _) =>
        {
            UpdateRuntimeTexts();
            // Move on to the following restart once the shown one has passed.
            if (NextRestart is { } next && next <= DateTimeOffset.Now)
            {
                _ = RefreshNextRestartAsync();
            }
        };
        _uptimeTimer.Start();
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
        var keepDays = Math.Max(1, Settings.LogRetentionDays);
        _ = Task.Run(() => DeleteOldAppLogs(_paths.Logs, keepDays));
        var profiles = (await _profileRepository.GetAllAsync(CancellationToken.None)).ToList();
        await RemoveLegacyPlaceholderProfileAsync(profiles);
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

        await RefreshApiKeyStateAsync();
        // Servers keep running when the manager closes; reconnect before auto-start so they are not started twice.
        var reconnected = _serverProcessService.ReconnectRunningServers(Profiles);
        SelectedProfile = Profiles.FirstOrDefault();
        IsLoaded = true;
        StatusMessage = Profiles.Count == 0
            ? "Welcome! Set up your first server to get started."
            : reconnected.Count > 0
                ? $"Reconnected to {string.Join(", ", reconnected)}."
                : "Loaded profiles.";
        // After loading, so the popup sits over the real first screen instead of an empty one.
        await ShowEulaNoticeOnceAsync();
        _startupRegistration.Apply(Settings.StartWithWindows);
        _ = FillMissingCurseForgeMetadataAsync(needsMetadata);
        StartAppUpdateChecks();
        _ = StartAutoStartProfilesAsync();
    }

    /// <summary>
    /// Older versions saved an empty "New Server" profile on first start. If that untouched placeholder is the only
    /// profile, remove it once so the welcome screen can guide setup instead. Never runs again afterwards.
    /// </summary>
    private async Task RemoveLegacyPlaceholderProfileAsync(List<ServerProfile> profiles)
    {
        if (Settings.LegacyPlaceholderProfileChecked)
        {
            return;
        }

        Settings.LegacyPlaceholderProfileChecked = true;
        await _settingsService.SaveAsync(Settings, CancellationToken.None);

        if (profiles.Count != 1 || !IsUntouchedPlaceholder(profiles[0]))
        {
            return;
        }

        var placeholder = profiles[0];
        await _profileRepository.DeleteAsync(placeholder.Id, CancellationToken.None);
        profiles.Clear();
        TryDeleteEmptyFolder(placeholder.ServerRootFolder);
        TryDeleteEmptyFolder(placeholder.Backup.BackupDirectory);
        _logger.LogInformation("Removed the unused placeholder profile created by an older version.");
    }

    private static bool IsUntouchedPlaceholder(ServerProfile profile)
    {
        return profile.ServerName == "New Server" &&
               string.IsNullOrWhiteSpace(profile.CurseForge.ModpackReference) &&
               profile.CurseForge.ProjectId is null &&
               profile.InstalledModpack is null &&
               string.IsNullOrWhiteSpace(profile.ServerJarPath) &&
               string.IsNullOrWhiteSpace(profile.StartupScriptPath) &&
               !profile.AutoStart &&
               !profile.Rcon.Enabled &&
               IsMissingOrEmpty(profile.ServerRootFolder) &&
               IsMissingOrEmpty(profile.Backup.BackupDirectory);
    }

    private static bool IsMissingOrEmpty(string? folder)
    {
        try
        {
            return string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteEmptyFolder(string? folder)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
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
        ConsoleLines.Clear();
        ActivityFeed.Clear();
        // The last update check belonged to the previous server.
        LatestUpdateMessage = string.Empty;
        IsModpackUpdateAvailable = false;
        Backups.Clear();
        UpdatePreview.Clear();
        ModSearchResults.Clear();
        ModsMessage = string.Empty;
        RefreshExtraMods();
        RefreshLaunchInfo();
        RestartWarnings.Clear();
        AdminMessageTemplates.Clear();
        _dailyRestartTimesInput = null;
        DailyRestartTimesError = string.Empty;
        OnPropertyChanged(nameof(DailyRestartTimesText));
        AddRestartWarningCommand.NotifyCanExecuteChanged();
        AddAdminMessageTemplateCommand.NotifyCanExecuteChanged();
        LoadAddressFields();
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
            UpdateRuntimeTexts();
            RefreshSetupSteps();
            return;
        }

        SelectedRuntimeState = _serverProcessService.GetRuntimeState(value);
        foreach (var entry in _logService.GetRecent(value.Id, 500))
        {
            AddLogEntry(entry);
        }

        UpdateRuntimeTexts();
        RefreshSetupSteps();

        _ = RefreshBackupsAsync();
        _ = RefreshNextRestartAsync();
    }

    /// <summary>Opens the "Add a server" page (the same page as the first-run welcome).</summary>
    [RelayCommand]
    private async Task NewProfileAsync()
    {
        await RefreshApiKeyStateAsync();
        IsAddingServer = true;
    }

    [RelayCommand]
    private void CancelAddServer() => IsAddingServer = false;

    /// <summary>Creates the server described by the welcome page's form.</summary>
    public async Task CreateServerAsync(NewServerRequest request)
    {
        IsAddingServer = false;
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            try
            {
                await _settingsService.SetCurseForgeApiKeyAsync(request.ApiKey, CancellationToken.None);
                await RefreshApiKeyStateAsync();
            }
            catch (PlatformNotSupportedException ex)
            {
                StatusMessage = ex.Message;
            }
        }

        var profile = request.Source == NewServerSource.ExistingFolder
            ? CreateProfileForExistingFolder(request.Name, request.ExistingFolder)
            : CreateProfile(request.Name);
        profile.JavaMemoryMax = request.MemoryMax;
        profile.JavaMemoryMin = request.MemoryMin;

        if (request.Source == NewServerSource.CurseForgeModpack)
        {
            profile.CurseForge.Enabled = true;
            profile.CurseForge.ModpackReference = request.ModpackReference;
        }

        await _profileRepository.SaveAsync(profile, CancellationToken.None);
        Profiles.Add(profile);
        SelectedProfile = profile;
        SelectedTabIndex = 0;

        switch (request.Source)
        {
            case NewServerSource.CurseForgeModpack:
                await RunBusyAsync("Installing modpack", token => InstallModpackCoreAsync(profile, token));
                break;
            case NewServerSource.ExistingFolder:
                StatusMessage = ServerFolderInspector.HasLaunchTarget(profile)
                    ? $"Added {profile.ServerName}."
                    : $"Added {profile.ServerName}. No start script or server jar was found; see the setup checklist.";
                break;
            default:
                StatusMessage = $"Created {profile.ServerName}. Put your server files in its folder, then use Detect.";
                break;
        }

        RefreshSetupSteps();
        // StartAsync asks for the EULA if the folder hasn't accepted it.
        if (request.StartWhenReady && ServerFolderInspector.HasLaunchTarget(profile))
        {
            await StartAsync();
        }
    }

    /// <summary>Installs the profile's modpack for the first time (no confirmation, nothing running to stop).</summary>
    private async Task<OperationResult> InstallModpackCoreAsync(ServerProfile profile, CancellationToken token)
    {
        await EnsureCurseForgeMetadataAsync(profile, token);
        var result = await _modpackUpdateService.UpdateServerAsync(profile, new ModpackUpdateRequest(), CreateProgress(), token);
        await _profileRepository.SaveAsync(profile, CancellationToken.None);
        RefreshSelectedProfileBindings();
        LatestUpdateMessage = result.Message;
        return result.Success ? OperationResult.Ok(result.Message) : OperationResult.Fail(result.Message, result.Exception);
    }

    [RelayCommand(CanExecute = nameof(CanRunProfileCommand))]
    private async Task InstallModpackAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (!HasCurseForgeApiKey)
        {
            SelectedTabIndex = 7;
            StatusMessage = "Add your CurseForge API key first.";
            return;
        }

        await RunBusyAsync("Installing modpack", token => InstallModpackCoreAsync(SelectedProfile, token));
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task DetectLaunchAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var detection = ServerFolderInspector.DetectLaunch(SelectedProfile.ServerRootFolder);
        if (ServerFolderInspector.ApplyLaunch(SelectedProfile, detection))
        {
            await _profileRepository.SaveAsync(SelectedProfile, CancellationToken.None);
            RefreshSelectedProfileBindings();
        }

        StatusMessage = detection.Describe();
        RefreshSetupSteps();
        RefreshLaunchInfo();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task AcceptEulaAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (!await DialogService.ConfirmAsync(
                "Minecraft EULA",
                "Minecraft servers only run after you accept the Minecraft End User License Agreement " +
                "(https://aka.ms/MinecraftEULA). Accept it for this server?",
                "I accept"))
        {
            return;
        }

        try
        {
            ServerFolderInspector.AcceptEula(ServerFolderInspector.GetServerDirectory(SelectedProfile));
            StatusMessage = "EULA accepted.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not write eula.txt: {ex.Message}";
        }

        RefreshSetupSteps();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task SetUpRconAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        try
        {
            ServerFolderInspector.EnableRcon(SelectedProfile, Profiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not update server.properties: {ex.Message}";
            return;
        }

        await _profileRepository.SaveAsync(SelectedProfile, CancellationToken.None);
        RefreshSelectedProfileBindings();
        var running = SelectedRuntimeState?.Status is ServerStatus.Online or ServerStatus.Starting;
        StatusMessage = running
            ? $"RCON enabled on port {SelectedProfile.Rcon.Port}. Restart the server to apply it."
            : $"RCON enabled on port {SelectedProfile.Rcon.Port}.";
        RefreshSetupSteps();
    }

    /// <summary>Adds an inbound Windows Firewall rule for the server's port (shows the admin prompt).</summary>
    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task AllowFirewallAsync()
    {
        if (SelectedProfile is null || !OperatingSystem.IsWindows())
        {
            return;
        }

        var port = WindowsFirewall.GetServerPort(SelectedProfile);
        var result = await WindowsFirewall.AllowPortAsync(port);
        _firewallCache.Remove(port);
        StatusMessage = result.Message;
        RefreshSetupSteps();
    }

    partial void OnAddressDomainChanged(string value)
    {
        if (_loadingAddress)
        {
            return;
        }

        Settings.BaseDomain = value.Trim();
        AddressChecks.Clear();
        RebuildAddressPlan();
    }

    partial void OnAddressSubdomainChanged(string value)
    {
        if (_loadingAddress)
        {
            return;
        }

        if (SelectedProfile is not null)
        {
            SelectedProfile.Subdomain = value.Trim().ToLowerInvariant();
        }

        AddressChecks.Clear();
        RebuildAddressPlan();
    }

    private void LoadAddressFields()
    {
        _loadingAddress = true;
        AddressDomain = Settings.BaseDomain;
        AddressSubdomain = SelectedProfile is null
            ? string.Empty
            : string.IsNullOrWhiteSpace(SelectedProfile.Subdomain)
                ? ServerAddress.SuggestSubdomain(SelectedProfile.ServerName)
                : SelectedProfile.Subdomain;
        _loadingAddress = false;
        AddressChecks.Clear();
        RebuildAddressPlan();
    }

    /// <summary>Works out the records for the current domain, name and server port.</summary>
    private void RebuildAddressPlan()
    {
        _addressPlan = null;
        AddressRecords.Clear();
        HasAddressPlan = false;
        AddressError = null;
        var profile = SelectedProfile;
        if (profile is null || string.IsNullOrWhiteSpace(AddressDomain))
        {
            UpdatePlayerAddress();
            return;
        }

        var domain = ServerAddress.NormalizeDomain(AddressDomain);
        var subdomain = AddressSubdomain.Trim().ToLowerInvariant();
        var taken = Profiles.FirstOrDefault(other => !ReferenceEquals(other, profile) &&
                                                     string.Equals(other.Subdomain, subdomain, StringComparison.OrdinalIgnoreCase));
        AddressError = domain is null
            ? "Enter the domain that points at this server, like example.com."
            : !ServerAddress.IsValidLabel(subdomain)
                ? "Use letters, numbers and hyphens, like atm10."
                : taken is not null
                    ? $"{taken.ServerName} already uses {subdomain}. Pick another name."
                    : null;
        if (AddressError is null && domain is not null)
        {
            _addressPlan = ServerAddress.CreatePlan(domain, subdomain, WindowsFirewall.GetServerPort(profile));
            foreach (var record in _addressPlan.Records)
            {
                AddressRecords.Add(record);
            }

            HasAddressPlan = true;
        }

        UpdatePlayerAddress();
    }

    private static bool IsAddressVerified(ServerProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.VerifiedAddress) && profile.VerifiedAddressPort == WindowsFirewall.GetServerPort(profile);

    private void UpdatePlayerAddress() =>
        PlayerAddress = SelectedProfile is { } profile && IsAddressVerified(profile) ? profile.VerifiedAddress : string.Empty;

    private bool CanCheckAddress() => HasAddressPlan && !IsCheckingAddress;

    /// <summary>Looks the records up and remembers the address once everything resolves correctly.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckAddress))]
    private async Task CheckAddressAsync()
    {
        var profile = SelectedProfile;
        var plan = _addressPlan;
        if (profile is null || plan is null)
        {
            return;
        }

        IsCheckingAddress = true;
        AddressChecks.Clear();
        try
        {
            var result = await ServerAddress.CheckAsync(plan, CancellationToken.None);
            foreach (var line in result.Lines)
            {
                AddressChecks.Add(line);
            }

            profile.Subdomain = plan.Subdomain;
            profile.VerifiedAddress = result.Success ? plan.PlayerAddress : string.Empty;
            profile.VerifiedAddressPort = result.Success ? plan.Port : 0;
            await _profileRepository.SaveAsync(profile, CancellationToken.None);
            await _settingsService.SaveAsync(Settings, CancellationToken.None);
            StatusMessage = result.Success
                ? $"{plan.PlayerAddress} works."
                : $"{plan.PlayerAddress} isn't ready yet; see the checks under Server address.";
        }
        catch (Exception ex) when (ex is DnsClient.DnsResponseException or System.Net.Sockets.SocketException or TimeoutException)
        {
            AddressChecks.Add(new AddressCheckLine(false, $"The DNS lookup failed: {ex.Message}"));
        }
        finally
        {
            IsCheckingAddress = false;
            UpdatePlayerAddress();
            RefreshSetupSteps();
        }
    }

    [RelayCommand]
    private async Task CopyTextAsync(string? text)
    {
        var clipboard = DialogService.MainWindow?.Clipboard;
        if (clipboard is null || string.IsNullOrEmpty(text))
        {
            return;
        }

        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
        StatusMessage = $"Copied {text}";
    }

    /// <summary>Applies "Keep logs for (days)" to the manager's own log files.</summary>
    private static void DeleteOldAppLogs(string folder, int keepDays)
    {
        var cutoff = DateTime.Now.AddDays(-keepDays);
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("app-*.log").Where(file => file.LastWriteTime < cutoff))
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or locked; next start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Folder unavailable; nothing to clean.
        }
    }

    private void StartAppUpdateChecks()
    {
        if (_appUpdates is null)
        {
            return;
        }

        _appUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        _appUpdateTimer.Tick += async (_, _) => await CheckAppUpdateCoreAsync(quiet: true);
        _appUpdateTimer.Start();
        _ = CheckAppUpdateCoreAsync(quiet: true);
    }

    private bool CanCheckAppUpdate() => !IsUpdatingApp;

    [RelayCommand(CanExecute = nameof(CanCheckAppUpdate))]
    private Task CheckAppUpdateAsync() => CheckAppUpdateCoreAsync(quiet: false);

    /// <param name="quiet">Automatic checks honor the setting and don't report "no update" or network errors.</param>
    private async Task CheckAppUpdateCoreAsync(bool quiet)
    {
        if (quiet && !Settings.CheckForAppUpdates)
        {
            return;
        }

        var result = await _appUpdates.CheckAsync(CancellationToken.None);
        if (result.Success)
        {
            AvailableAppUpdate = result.Value;
        }

        AppUpdateStatus = result.Message;
        if (!quiet || result.Value is not null)
        {
            StatusMessage = result.Message;
        }
    }

    private bool CanInstallAppUpdate() => HasAppUpdate && !IsUpdatingApp;

    /// <summary>Installs the newer version and restarts the manager. Servers keep running and are reconnected.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallAppUpdate))]
    private async Task InstallAppUpdateAsync()
    {
        if (AvailableAppUpdate is not { } update)
        {
            return;
        }

        if (!AppUpdateService.CanInstallInPlace || update.DownloadUrl is null)
        {
            OpenUrl(update.PageUrl);
            StatusMessage = "This copy can't update itself; the release page is open in your browser.";
            return;
        }

        var confirmed = await DialogService.ConfirmAsync(
            "Update the manager",
            $"Install version {update.Version} and restart the manager?\n\nYour servers keep running; the new version reconnects to them.",
            "Install and restart");
        if (!confirmed)
        {
            return;
        }

        IsUpdatingApp = true;
        var installed = false;
        try
        {
            await RunBusyAsync("Updating app", async token =>
            {
                var result = await _appUpdates.DownloadAndInstallAsync(update, CreateProgress(), token);
                installed = result.Success;
                return result;
            });
        }
        finally
        {
            IsUpdatingApp = false;
        }

        if (!installed)
        {
            AppUpdateStatus = StatusMessage;
            return;
        }

        AppUpdateService.StartNewVersion();
        (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    [RelayCommand]
    private void OpenAppReleaseNotes() => OpenUrl(AvailableAppUpdate?.PageUrl ?? AppUpdateService.ReleasesPage);

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusMessage = $"Could not open {url}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task TestDiscordAsync()
    {
        var result = await _notifications.SendTestAsync(Settings.DiscordWebhookUrl, CancellationToken.None);
        StatusMessage = result.Message;
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task DismissSetupAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        SelectedProfile.SetupChecklistDismissed = true;
        await _profileRepository.SaveAsync(SelectedProfile, CancellationToken.None);
        RefreshSetupSteps();
    }

    [RelayCommand]
    private void GoTo(string? page)
    {
        if (int.TryParse(page, out var index))
        {
            SelectedTabIndex = index;
        }
    }

    /// <summary>Picks a folder for a path field. Target: ServerRoot, WorkingDirectory, BackupDirectory, DefaultServerDirectory, DefaultBackupDirectory.</summary>
    [RelayCommand]
    private async Task BrowseFolderAsync(string? target)
    {
        var storage = DialogService.MainWindow?.StorageProvider;
        if (storage is null || target is null)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder", AllowMultiple = false });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path is null)
        {
            return;
        }

        switch (target)
        {
            case "DefaultServerDirectory":
                Settings.DefaultServerDirectory = path;
                RefreshSettingsBindings();
                return;
            case "DefaultBackupDirectory":
                Settings.DefaultBackupDirectory = path;
                RefreshSettingsBindings();
                return;
        }

        if (SelectedProfile is null)
        {
            return;
        }

        switch (target)
        {
            case "ServerRoot":
                SelectedProfile.ServerRootFolder = path;
                break;
            case "WorkingDirectory":
                SelectedProfile.WorkingDirectory = path;
                break;
            case "BackupDirectory":
                SelectedProfile.Backup.BackupDirectory = path;
                break;
            case "BackupCopyDirectory":
                SelectedProfile.Backup.CopyToDirectory = path;
                break;
        }

        RefreshSelectedProfileBindings();
    }

    /// <summary>Picks a file for a path field. Target: Java, ServerJar, StartupScript, DefaultJava.</summary>
    [RelayCommand]
    private async Task BrowseFileAsync(string? target)
    {
        var storage = DialogService.MainWindow?.StorageProvider;
        if (storage is null || target is null)
        {
            return;
        }

        var filter = target switch
        {
            "ServerJar" => new FilePickerFileType("Server jar") { Patterns = ["*.jar"] },
            "StartupScript" => new FilePickerFileType("Startup script") { Patterns = ["*.bat", "*.cmd", "*.sh"] },
            _ => new FilePickerFileType("Java") { Patterns = OperatingSystem.IsWindows() ? ["java.exe", "javaw.exe"] : ["java"] }
        };

        IStorageFolder? start = null;
        if (SelectedProfile is not null && target is "ServerJar" or "StartupScript" && Directory.Exists(SelectedProfile.ServerRootFolder))
        {
            start = await storage.TryGetFolderFromPathAsync(SelectedProfile.ServerRootFolder);
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a file",
            AllowMultiple = false,
            FileTypeFilter = [filter],
            SuggestedStartLocation = start
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is null)
        {
            return;
        }

        if (target == "DefaultJava")
        {
            Settings.DefaultJavaPath = path;
            RefreshSettingsBindings();
            return;
        }

        if (SelectedProfile is null)
        {
            return;
        }

        switch (target)
        {
            case "Java":
                SelectedProfile.JavaExecutablePath = path;
                break;
            case "ServerJar":
                SelectedProfile.ServerJarPath = RelativeToRoot(SelectedProfile, path);
                SelectedProfile.UseStartupScript = false;
                break;
            case "StartupScript":
                SelectedProfile.StartupScriptPath = RelativeToRoot(SelectedProfile, path);
                SelectedProfile.UseStartupScript = true;
                break;
        }

        RefreshSelectedProfileBindings();
    }

    private static string RelativeToRoot(ServerProfile profile, string path)
    {
        if (string.IsNullOrWhiteSpace(profile.ServerRootFolder))
        {
            return path;
        }

        var relative = Path.GetRelativePath(profile.ServerRootFolder, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private void OpenBackupFolder()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(SelectedProfile.Backup.BackupDirectory))
        {
            return;
        }

        Directory.CreateDirectory(SelectedProfile.Backup.BackupDirectory);
        OpenFolder(SelectedProfile.Backup.BackupDirectory);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task SaveProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var problem = ValidateForSave(SelectedProfile);
        if (problem is not null)
        {
            StatusMessage = $"Not saved: {problem}";
            await DialogService.InfoAsync("Can't save yet", problem);
            return;
        }

        SelectedProfile.ServerName = SelectedProfile.ServerName.Trim();
        await _profileRepository.SaveAsync(SelectedProfile, CancellationToken.None);
        RefreshServerItem(SelectedProfile);
        await RefreshNextRestartAsync();
        RefreshSetupSteps();
        StatusMessage = "Profile saved.";
    }

    /// <summary>Null when the profile can be saved, otherwise what to fix.</summary>
    private string? ValidateForSave(ServerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.ServerName))
        {
            return "Give the server a name.";
        }

        if (Profiles.Any(other => other != profile && string.Equals(other.ServerName.Trim(), profile.ServerName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return $"Another server is already called \"{profile.ServerName.Trim()}\".";
        }

        return JavaMemory.Validate(profile.JavaMemoryMin, profile.JavaMemoryMax)
               ?? (profile == SelectedProfile && DailyRestartTimesError.Length > 0 ? DailyRestartTimesError : null);
    }

    /// <summary>Servers whose settings were edited but not saved (compared with the database).</summary>
    public async Task<IReadOnlyList<ServerProfile>> GetUnsavedProfilesAsync()
    {
        var unsaved = new List<ServerProfile>();
        foreach (var profile in Profiles)
        {
            if (await _profileRepository.HasUnsavedChangesAsync(profile, CancellationToken.None))
            {
                unsaved.Add(profile);
            }
        }

        return unsaved;
    }

    /// <summary>Saves the given servers; returns the problems of those that could not be saved.</summary>
    public async Task<IReadOnlyList<string>> SaveProfilesAsync(IEnumerable<ServerProfile> profiles)
    {
        var problems = new List<string>();
        foreach (var profile in profiles)
        {
            if (ValidateForSave(profile) is { } problem)
            {
                problems.Add($"{profile.ServerName}: {problem}");
                continue;
            }

            profile.ServerName = profile.ServerName.Trim();
            await _profileRepository.SaveAsync(profile, CancellationToken.None);
        }

        return problems;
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
        // The manager's copy of the server's added mods; the server folder itself is left alone.
        try
        {
            var extraModStore = Path.Combine(_paths.ExtraMods, id.ToString("N"));
            if (Directory.Exists(extraModStore))
            {
                Directory.Delete(extraModStore, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the added-mods copy of {ServerId}", id);
        }

        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.FirstOrDefault();
        StatusMessage = "Profile deleted.";
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (SelectedProfile is null || !await EnsureReadyToStartAsync(SelectedProfile))
        {
            return;
        }

        await RunBusyAsync("Starting server", token => _serverProcessService.StartAsync(SelectedProfile, token));
    }

    /// <summary>Catches the two first-start problems (no server files, EULA not accepted) before launching.</summary>
    private async Task<bool> EnsureReadyToStartAsync(ServerProfile profile)
    {
        if (!ServerFolderInspector.HasLaunchTarget(profile))
        {
            profile.SetupChecklistDismissed = false;
            SelectedTabIndex = 0;
            RefreshSetupSteps();
            StatusMessage = profile.CurseForge.Enabled && profile.InstalledModpack is null
                ? "Nothing to start yet: install the modpack first (see the setup checklist)."
                : "Nothing to start yet: no start script or server jar is set. Use Detect, or set one in Server Settings.";
            return false;
        }

        var serverDirectory = ServerFolderInspector.GetServerDirectory(profile);
        if (ServerFolderInspector.IsEulaAccepted(serverDirectory))
        {
            return true;
        }

        if (!await DialogService.ConfirmAsync(
                "Minecraft EULA",
                "This server hasn't accepted the Minecraft End User License Agreement yet, so it would stop right after starting. " +
                "Accept the EULA (https://aka.ms/MinecraftEULA) and start?",
                "Accept and start"))
        {
            return false;
        }

        try
        {
            ServerFolderInspector.AcceptEula(serverDirectory);
            RefreshSetupSteps();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not write eula.txt: {ex.Message}";
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync() => await RunBusyAsync("Stopping server", token => _serverProcessService.StopAsync(SelectedProfile!, null, token));

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task RestartAsync() => await RunBusyAsync("Restarting server", token => _serverProcessService.RestartAsync(SelectedProfile!, token));

    [RelayCommand(CanExecute = nameof(CanKill))]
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

    // Not blocked by IsBusy: talking to the server during a long backup or update is fine.
    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task SendConsoleCommandAsync()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(ConsoleCommandText))
        {
            return;
        }

        var command = ConsoleCommandText.Trim();
        if (_commandHistory.Count == 0 || _commandHistory[^1] != command)
        {
            _commandHistory.Add(command);
            if (_commandHistory.Count > 50)
            {
                _commandHistory.RemoveAt(0);
            }
        }

        _commandHistoryIndex = _commandHistory.Count;
        var result = await _serverProcessService.SendCommandAsync(SelectedProfile, command, CancellationToken.None);
        StatusMessage = result.Success ? "Command sent." : result.Message;
        // Keep a command that didn't go through (e.g. server offline) so it can be sent again.
        if (result.Success && ConsoleCommandText.Trim() == command)
        {
            ConsoleCommandText = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedProfile))]
    private async Task SendBroadcastAsync()
    {
        if (SelectedProfile is null || string.IsNullOrWhiteSpace(BroadcastMessageText))
        {
            return;
        }

        var result = await _adminMessageService.BroadcastAsync(SelectedProfile, BroadcastMessageText, CancellationToken.None);
        StatusMessage = result.Success ? "Broadcast sent." : result.Message;
        if (result.Success)
        {
            BroadcastMessageText = string.Empty;
        }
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
                $"Restore backup '{Path.GetFileName(SelectedBackup.FilePath)}'? The world is replaced by the one in the backup and its other files overwrite the current ones. A backup of the current state is made first.",
                "Restore backup",
                destructive: true))
        {
            return;
        }

        if (_serverProcessService.GetRuntimeState(SelectedProfile).Status is not (ServerStatus.Offline or ServerStatus.Crashed))
        {
            await DialogService.InfoAsync("Stop the server first", "A backup can only be restored while the server is stopped.");
            return;
        }

        var backup = SelectedBackup;
        await RunBusyAsync("Restoring backup", token => _backupService.RestoreBackupAsync(SelectedProfile, backup, CreateProgress(), token));
        await RefreshBackupsAsync();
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
        ConsoleLines.Clear();
        ActivityFeed.Clear();
        foreach (var entry in _logService.GetRecent(SelectedProfile.Id, 1000))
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
            IsModpackUpdateAvailable = result.Success && result.Value?.UpdateAvailable == true;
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
            LatestUpdateMessage = result.Message;
            if (result.Success)
            {
                IsModpackUpdateAvailable = false;
            }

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

        // The installed modpack and version changed.
        RefreshSelectedProfileBindings();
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
        await RefreshApiKeyStateAsync();
        RefreshSetupSteps();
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
                RefreshSelectedProfileBindings();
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
            ShowRuntimeState(SelectedProfile is null ? null : _serverProcessService.GetRuntimeState(SelectedProfile));
            NotifyLifecycleCommands();
            UpdateRuntimeTexts();
            RefreshSetupSteps();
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
                ShowRuntimeState(state);
                StatusMessage = state.StatusMessage;
                NotifyLifecycleCommands();
                UpdateRuntimeTexts();
                if (state.Status is ServerStatus.Online or ServerStatus.Offline or ServerStatus.Crashed)
                {
                    // The server may have written eula.txt or server.properties, or installed its modloader.
                    RefreshSetupSteps();
                    RefreshLaunchInfo();
                }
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

        ConsoleLines.Add(entry);
        while (ConsoleLines.Count > 1000)
        {
            ConsoleLines.RemoveAt(0);
        }

        // Modded servers print hundreds of warnings; those stay in the console and on the Logs page
        // ("Problems"), so the feed keeps what it promises: starts, stops, crashes, commands and players.
        if (entry.Kind is LogEntryKind.Activity or LogEntryKind.Crash or LogEntryKind.PlayerJoined or LogEntryKind.PlayerLeft)
        {
            ActivityFeed.Insert(0, entry);
            while (ActivityFeed.Count > 200)
            {
                ActivityFeed.RemoveAt(ActivityFeed.Count - 1);
            }
        }
    }

    partial void OnLogKindFilterChanged(string value) => OnLogFilterChanged(LogFilter);

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 0)
        {
            // Profiles are plain objects: memory, modpack and schedule edits made on other pages are not
            // announced, so re-read them when the dashboard is shown again.
            RefreshSelectedProfileBindings();
            _ = RefreshNextRestartAsync();
            _ = RefreshApiKeyStateAsync();
            // Pick up firewall changes made outside the app.
            _firewallCache.Clear();
            RefreshSetupSteps();
        }
        else if (value == 1)
        {
            // The port may have changed in server.properties, and the start files after an install.
            RebuildAddressPlan();
            RefreshLaunchInfo();
        }
        else if (value == ModsTabIndex)
        {
            // The target version follows the installed pack, which an update may have changed.
            RefreshExtraMods();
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
        var kindMatches = LogKindFilter switch
        {
            "Problems" => entry.Kind is LogEntryKind.Warning or LogEntryKind.Error or LogEntryKind.Crash,
            "Players" => entry.Kind is LogEntryKind.PlayerJoined or LogEntryKind.PlayerLeft,
            "Activity" => entry.Kind is LogEntryKind.Activity or LogEntryKind.Crash,
            _ => true
        };
        if (!kindMatches)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(LogFilter) ||
               entry.Message.Contains(LogFilter, StringComparison.OrdinalIgnoreCase) ||
               entry.Source.Contains(LogFilter, StringComparison.OrdinalIgnoreCase) ||
               entry.Kind.ToString().Contains(LogFilter, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasSelectedProfile() => SelectedProfile is not null;
    private bool CanRunProfileCommand() => SelectedProfile is not null && !IsBusy;

    private ServerStatus CurrentStatus => SelectedRuntimeState?.Status ?? ServerStatus.Offline;
    private bool CanStart() => CanRunProfileCommand() && CurrentStatus is ServerStatus.Offline or ServerStatus.Crashed;
    private bool CanStop() => CanRunProfileCommand() && CurrentStatus is ServerStatus.Online or ServerStatus.Starting or ServerStatus.Restarting;
    private bool CanKill() => CanRunProfileCommand() && CurrentStatus is not (ServerStatus.Offline or ServerStatus.Crashed);

    private void NotifyLifecycleCommands()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        KillCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Steps back through sent console commands (Up arrow). Returns the command to show.</summary>
    public string? PreviousCommand()
    {
        if (_commandHistory.Count == 0)
        {
            return null;
        }

        _commandHistoryIndex = Math.Max(0, _commandHistoryIndex - 1);
        return _commandHistory[_commandHistoryIndex];
    }

    /// <summary>Steps forward through sent console commands (Down arrow); empty past the newest.</summary>
    public string NextCommand()
    {
        _commandHistoryIndex = Math.Min(_commandHistory.Count, _commandHistoryIndex + 1);
        return _commandHistoryIndex < _commandHistory.Count ? _commandHistory[_commandHistoryIndex] : string.Empty;
    }

    private async Task RefreshApiKeyStateAsync()
    {
        try
        {
            HasCurseForgeApiKey = !string.IsNullOrWhiteSpace(await _settingsService.GetCurseForgeApiKeyAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the CurseForge API key");
            HasCurseForgeApiKey = false;
        }
    }

    /// <summary>Re-reads every SelectedProfile.* binding after code changed the profile's plain properties.</summary>
    /// <summary>Settings is a plain object too: re-read it after a Browse button changed a path in it.</summary>
    private void RefreshSettingsBindings()
    {
#pragma warning disable MVVMTK0034
        var current = settings;
        settings = null!;
        OnPropertyChanged(nameof(Settings));
        settings = current;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(Settings));
    }

    /// <summary>
    /// Background work (scheduled restarts, update installs, RCON setup, admin messages) changes its own copy of a
    /// profile. Apply the same change to the copy shown here, so it is visible and a later Save doesn't undo it.
    /// </summary>
    private void OnProfileUpdated(object? sender, ProfileUpdatedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        var shown = Profiles.FirstOrDefault(profile => profile.Id == e.ProfileId);
        if (shown is null)
        {
            return;
        }

        if (!ReferenceEquals(shown, e.Source))
        {
            e.Change(shown);
        }

        // Not shown anywhere, or shown through objects that announce their own changes (admin message send times).
        if (!e.AffectsDisplay)
        {
            return;
        }

        RefreshServerItem(shown);
        if (ReferenceEquals(shown, SelectedProfile))
        {
            RefreshSelectedProfileBindings();
            RefreshExtraMods();
            // The start may have recorded (or dropped) the Java command.
            RefreshLaunchInfo();
        }
    });

    private void RefreshSelectedProfileBindings()
    {
        // Profiles are plain objects, and re-announcing the same instance does not make Avalonia re-read
        // nested paths. Swap the field to null and back without running the selection-change logic.
#pragma warning disable MVVMTK0034
        var profile = selectedProfile;
        selectedProfile = null;
        OnPropertyChanged(nameof(SelectedProfile));
        selectedProfile = profile;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(SelectedProfile));
        OnPropertyChanged(nameof(DailyRestartTimesText));
        if (SelectedProfile is not null)
        {
            RefreshServerItem(SelectedProfile);
        }
    }

    /// <summary>
    /// The process service mutates one state object per server. Bindings such as
    /// SelectedRuntimeState.PlayerSummary ignore a change notification that carries the same object,
    /// so clear it first to make every binding read the new values.
    /// </summary>
    private void ShowRuntimeState(ServerRuntimeState? state)
    {
        if (ReferenceEquals(SelectedRuntimeState, state))
        {
            SelectedRuntimeState = null;
        }

        SelectedRuntimeState = state;
    }

    private void UpdateRuntimeTexts()
    {
        var state = SelectedRuntimeState;
        UptimeText = state?.Status == ServerStatus.Online && state.StartedAt is not null
            ? $"Up {FormatDuration(state.Uptime)}"
            : string.Empty;
        PlayersText = state is null || state.OnlinePlayers is null
            ? (state?.Status == ServerStatus.Online ? (state.ReadyAt is null ? "Still loading" : "Waiting for the player list") : "Server offline")
            : state.Players.Count > 0
                ? string.Join(", ", state.Players)
                : "Nobody online";
    }

    private static string FormatDuration(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays}d {span.Hours}h"
        : span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes}m"
            : $"{Math.Max(1, span.Minutes)}m";

    /// <summary>Rebuilds the dashboard setup checklist from the profile and its server folder.</summary>
    private void RefreshSetupSteps()
    {
        SetupSteps.Clear();
        var profile = SelectedProfile;
        if (profile is null)
        {
            ShowSetupChecklist = false;
            return;
        }

        var serverDirectory = ServerFolderInspector.GetServerDirectory(profile);
        var hasLaunch = ServerFolderInspector.HasLaunchTarget(profile);
        var usesCurseForge = profile.CurseForge.Enabled && !string.IsNullOrWhiteSpace(profile.CurseForge.ModpackReference);

        if (usesCurseForge)
        {
            SetupSteps.Add(new SetupStep(
                "CurseForge API key",
                HasCurseForgeApiKey ? "Saved for all servers." : "Needed to download modpacks. It's free from the CurseForge console.",
                HasCurseForgeApiKey, false, "Add key", GoToCommand, "7"));
        }

        if (usesCurseForge && profile.InstalledModpack is null)
        {
            SetupSteps.Add(new SetupStep(
                "Install the modpack",
                "Downloads the server pack and its modloader into the server folder.",
                false, false, "Install now", InstallModpackCommand));
        }
        else
        {
            var launch = profile.UseStartupScript ? profile.StartupScriptPath : profile.ServerJarPath;
            SetupSteps.Add(new SetupStep(
                "Server launch files",
                hasLaunch
                    ? $"Starts with {launch}."
                    : "Put a server jar or start script in the server folder, then detect it.",
                hasLaunch, false, "Detect", DetectLaunchCommand));
        }

        // A modpack install writes eula.txt itself, so only ask once the server files exist.
        if (!usesCurseForge || profile.InstalledModpack is not null)
        {
            var eulaAccepted = ServerFolderInspector.IsEulaAccepted(serverDirectory);
            SetupSteps.Add(new SetupStep(
                "Minecraft EULA",
                eulaAccepted ? "Accepted." : "Minecraft servers won't start until the EULA is accepted.",
                eulaAccepted, false, "Accept", AcceptEulaCommand));
        }

        var rconReady = profile.Rcon.Enabled && !string.IsNullOrWhiteSpace(profile.Rcon.Password);
        SetupSteps.Add(new SetupStep(
            "Remote console (RCON)",
            rconReady
                ? $"Enabled on port {profile.Rcon.Port}."
                : "Turned on automatically at the next start. It lets the manager reconnect to the server after the manager restarts.",
            rconReady, true, "Set up now", SetUpRconCommand));

        var addressVerified = IsAddressVerified(profile);
        SetupSteps.Add(new SetupStep(
            "Server address",
            addressVerified
                ? $"Players join with {profile.VerifiedAddress}."
                : "Give players an address like atm10.yourdomain.com instead of an IP. The app shows the DNS records to add.",
            addressVerified, true, "Set up", GoToCommand, "1"));

        if (OperatingSystem.IsWindows())
        {
            var port = WindowsFirewall.GetServerPort(profile);
            if (!_firewallCache.TryGetValue(port, out var allowed))
            {
                allowed = WindowsFirewall.IsPortAllowed(port);
                _firewallCache[port] = allowed;
            }

            if (allowed is not null)
            {
                SetupSteps.Add(new SetupStep(
                    "Windows Firewall",
                    allowed.Value
                        ? $"Players can connect on port {port}."
                        : $"Windows blocks incoming connections by default. Allow port {port} so players outside this PC can join.",
                    allowed.Value, true, $"Allow port {port}", AllowFirewallCommand));
            }
        }

        ShowSetupChecklist = !profile.SetupChecklistDismissed && SetupSteps.Any(step => !step.IsDone);
    }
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

    /// <summary>A profile for server files the user already has; launch files and RCON are read from the folder.</summary>
    private ServerProfile CreateProfileForExistingFolder(string profileName, string folder)
    {
        var name = string.IsNullOrWhiteSpace(profileName) ? Path.GetFileName(folder.TrimEnd('\\', '/')) : profileName.Trim();
        var backupName = SanitizeProfileFolderName(name);
        var backupDirectory = Path.Combine(_paths.Backups, backupName);
        for (var suffix = 2; IsProfileFolderInUse(string.Empty, backupDirectory); suffix++)
        {
            backupDirectory = Path.Combine(_paths.Backups, $"{backupName} ({suffix})");
        }

        Directory.CreateDirectory(backupDirectory);
        var profile = new ServerProfile
        {
            ServerName = name,
            ServerRootFolder = folder,
            JavaExecutablePath = string.IsNullOrWhiteSpace(Settings.DefaultJavaPath) ? "java" : Settings.DefaultJavaPath,
            Backup = new BackupSettings { BackupDirectory = backupDirectory }
        };

        ServerFolderInspector.ApplyLaunch(profile, ServerFolderInspector.DetectLaunch(folder));
        try
        {
            ServerFolderInspector.ImportRcon(profile, ServerFolderInspector.ReadProperties(ServerFolderInspector.GetServerDirectory(profile)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read server.properties in {Folder}", folder);
        }

        return profile;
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
