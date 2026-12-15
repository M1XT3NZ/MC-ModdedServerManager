using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface IServerProfileRepository
{
    Task<IReadOnlyList<ServerProfile>> GetAllAsync(CancellationToken cancellationToken);
    Task<ServerProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken);
    Task SaveAsync(ServerProfile profile, CancellationToken cancellationToken);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>True when the profile differs from its saved copy (ignoring fields background work updates).</summary>
    Task<bool> HasUnsavedChangesAsync(ServerProfile profile, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a change made by background work without saving anything else: <paramref name="change"/> is applied to
    /// <paramref name="working"/> and to the stored profile, which is then saved. Every copy of a profile (the UI's,
    /// a scheduler's) stays a separate object, so <see cref="ProfileUpdated"/> lets the others apply the same change.
    /// </summary>
    Task UpdateAsync(ServerProfile working, Action<ServerProfile> change, CancellationToken cancellationToken, bool affectsDisplay = true);

    /// <summary>Raised after <see cref="UpdateAsync"/>, on the caller's thread.</summary>
    event EventHandler<ProfileUpdatedEventArgs>? ProfileUpdated;
}

public sealed class ProfileUpdatedEventArgs(ServerProfile source, Action<ServerProfile> change, bool affectsDisplay) : EventArgs
{
    /// <summary>False for bookkeeping nobody sees (e.g. when an admin message was last sent): no screen refresh needed.</summary>
    public bool AffectsDisplay { get; } = affectsDisplay;

    /// <summary>The copy the change was made on; it already has the change.</summary>
    public ServerProfile Source { get; } = source;

    public Guid ProfileId => Source.Id;

    /// <summary>Apply this to another copy of the profile to bring it up to date.</summary>
    public Action<ServerProfile> Change { get; } = change;
}
