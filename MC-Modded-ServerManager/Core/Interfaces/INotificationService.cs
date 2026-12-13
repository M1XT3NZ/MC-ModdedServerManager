using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public enum NotificationKind
{
    Status,
    Crash,
    Players,
    Update,
    Backup
}

/// <summary>Sends server events to the Discord webhook set in App Settings.</summary>
public interface INotificationService
{
    /// <summary>Queues a message if the webhook is set and this kind is switched on. Never throws.</summary>
    void Notify(NotificationKind kind, string message);

    Task<OperationResult> SendTestAsync(string webhookUrl, CancellationToken cancellationToken);
}
