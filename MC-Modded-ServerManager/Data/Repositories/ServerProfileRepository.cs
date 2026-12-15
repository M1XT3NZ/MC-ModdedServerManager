using MC_Modded_ServerManager.Core.Interfaces;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Infrastructure.Storage;

namespace MC_Modded_ServerManager.Data.Repositories;

public sealed class ServerProfileRepository : IServerProfileRepository
{
    private readonly LiteDbContext _context;
    private readonly object _gate = new();

    public ServerProfileRepository(LiteDbContext context)
    {
        _context = context;
    }

    public Task<IReadOnlyList<ServerProfile>> GetAllAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<ServerProfile>>(
                _context.Profiles.FindAll().OrderBy(profile => profile.ServerName).ToList());
        }
    }

    public Task<ServerProfile?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ServerProfile? profile = _context.Profiles.FindById(id);
            return Task.FromResult<ServerProfile?>(profile);
        }
    }

    public Task<bool> HasUnsavedChangesAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ServerProfile? stored;
        lock (_gate)
        {
            stored = _context.Profiles.FindById(profile.Id);
        }

        // Both sides go through the database mapping, so stored precision (e.g. milliseconds) can't differ.
        return Task.FromResult(stored is not null && Comparable(stored) != Comparable(profile));
    }

    private static string Comparable(ServerProfile profile)
    {
        var document = LiteDB.BsonMapper.Global.ToDocument(profile);
        document.Remove(nameof(ServerProfile.UpdatedAt));
        if (document[nameof(ServerProfile.AdminMessages)] is LiteDB.BsonDocument messages &&
            messages[nameof(AdminMessageSettings.Templates)] is LiteDB.BsonArray templates)
        {
            foreach (var template in templates.Where(value => value.IsDocument))
            {
                template.AsDocument.Remove(nameof(AdminMessageTemplate.LastSentAt));
            }
        }

        RemoveNulls(document);
        return LiteDB.JsonSerializer.Serialize(document);
    }

    /// <summary>Empty strings are stored as nothing and read back as null; treat both the same.</summary>
    private static void RemoveNulls(LiteDB.BsonValue value)
    {
        if (value.IsDocument)
        {
            var document = value.AsDocument;
            foreach (var key in document.Keys.ToList())
            {
                if (document[key].IsNull)
                {
                    document.Remove(key);
                }
                else
                {
                    RemoveNulls(document[key]);
                }
            }
        }
        else if (value.IsArray)
        {
            foreach (var item in value.AsArray)
            {
                RemoveNulls(item);
            }
        }
    }

    public Task SaveAsync(ServerProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        profile.UpdatedAt = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _context.Profiles.Upsert(profile);
        }

        return Task.CompletedTask;
    }

    public event EventHandler<ProfileUpdatedEventArgs>? ProfileUpdated;

    public Task UpdateAsync(ServerProfile working, Action<ServerProfile> change, CancellationToken cancellationToken, bool affectsDisplay = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        change(working);
        lock (_gate)
        {
            // Read, change and write under the lock, so two background changes can't overwrite each other.
            var stored = _context.Profiles.FindById(working.Id);
            if (stored is null)
            {
                // Deleted in the meantime; nothing to update.
                return Task.CompletedTask;
            }

            change(stored);
            stored.UpdatedAt = DateTimeOffset.UtcNow;
            _context.Profiles.Upsert(stored);
        }

        ProfileUpdated?.Invoke(this, new ProfileUpdatedEventArgs(working, change, affectsDisplay));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _context.Profiles.Delete(id);
        }

        return Task.CompletedTask;
    }
}
