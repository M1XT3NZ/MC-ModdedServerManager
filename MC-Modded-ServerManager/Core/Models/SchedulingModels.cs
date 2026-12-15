namespace MC_Modded_ServerManager.Core.Models;

public sealed class RestartSchedule
{
    public bool Enabled { get; set; }
    public List<string> DailyRestartTimes { get; set; } = new() { "04:00" };
    public bool RestartEveryXHoursEnabled { get; set; }
    public int RestartEveryHours { get; set; } = 6;
    public bool RestartOnlyIfOnline { get; set; } = true;
    public bool BackupBeforeRestart { get; set; } = true;
    public bool CheckForUpdatesBeforeRestart { get; set; }
    public List<RestartWarning> Warnings { get; set; } = RestartWarning.Defaults();
}

public sealed class RestartWarning
{
    public int SecondsBeforeRestart { get; set; }
    public string MessageTemplate { get; set; } = "Server restart in {time}.";

    public static List<RestartWarning> Defaults() =>
    [
        new() { SecondsBeforeRestart = 1800, MessageTemplate = "Server restart in 30 minutes." },
        new() { SecondsBeforeRestart = 900, MessageTemplate = "Server restart in 15 minutes." },
        new() { SecondsBeforeRestart = 600, MessageTemplate = "Server restart in 10 minutes." },
        new() { SecondsBeforeRestart = 300, MessageTemplate = "Server restart in 5 minutes." },
        new() { SecondsBeforeRestart = 60, MessageTemplate = "Server restart in 1 minute." },
        new() { SecondsBeforeRestart = 30, MessageTemplate = "Server restart in 30 seconds." }
    ];
}

public sealed class AdminMessageSettings
{
    public bool Enabled { get; set; }
    public bool ScheduledMessagesEnabled { get; set; }
    public bool RandomMessagesEnabled { get; set; }
    public int RandomIntervalMinMinutes { get; set; } = 20;
    public int RandomIntervalMaxMinutes { get; set; } = 60;
    public bool QuietHoursEnabled { get; set; }
    public string QuietHoursStart { get; set; } = "23:00";
    public string QuietHoursEnd { get; set; } = "08:00";
    public int CooldownMinutes { get; set; } = 120;
    public List<AdminMessageTemplate> Templates { get; set; } = AdminMessageTemplate.Defaults();
}

/// <summary>Announces <see cref="LastSentAt"/> changes, which happen in the background while the list is on screen.</summary>
public sealed class AdminMessageTemplate : System.ComponentModel.INotifyPropertyChanged
{
    private DateTimeOffset? _lastSentAt;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Category { get; set; } = "General";
    public string Message { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastSentAt
    {
        get => _lastSentAt;
        set
        {
            if (_lastSentAt != value)
            {
                _lastSentAt = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(LastSentAt)));
            }
        }
    }

    public static List<AdminMessageTemplate> Defaults() =>
    [
        new() { Message = "Remember to claim your base." },
        new() { Message = "Server restart is scheduled at {nextRestart}." },
        new() { Message = "Join our Discord for updates." },
        new() { Message = "Report bugs to staff." },
        new() { Message = "Do not build too close to spawn." },
        new() { Message = "Backups are created automatically." }
    ];
}
