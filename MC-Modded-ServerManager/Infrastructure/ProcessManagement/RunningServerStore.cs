using System.IO;
using System.Text.Json;
using MC_Modded_ServerManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace MC_Modded_ServerManager.Infrastructure.ProcessManagement;

/// <summary>A server process that outlives the manager, so the next start can reconnect to it.</summary>
/// <param name="ProcessStartTimeUtc">Guards against Windows reusing the PID for an unrelated process.</param>
/// <param name="ScheduleAnchor">See <see cref="Core.Models.ServerRuntimeState.ScheduleAnchor"/>; missing in older files.</param>
public sealed record RunningServerRecord(int ProcessId, DateTime ProcessStartTimeUtc, DateTimeOffset StartedAt, DateTimeOffset? ScheduleAnchor = null);

/// <summary>Remembers running servers in data\running-servers.json.</summary>
public sealed class RunningServerStore
{
    private readonly string _file;
    private readonly ILogger<RunningServerStore> _logger;
    private readonly object _gate = new();

    public RunningServerStore(AppDataPaths paths, ILogger<RunningServerStore> logger)
        : this(Path.Combine(paths.Data, "running-servers.json"), logger)
    {
    }

    public RunningServerStore(string file, ILogger<RunningServerStore> logger)
    {
        _file = file;
        _logger = logger;
    }

    public IReadOnlyDictionary<Guid, RunningServerRecord> Load()
    {
        lock (_gate)
        {
            return Read();
        }
    }

    public void Set(Guid serverId, RunningServerRecord record) => Update(records => records[serverId] = record);

    public void Remove(Guid serverId) => Update(records => records.Remove(serverId));

    private void Update(Action<Dictionary<Guid, RunningServerRecord>> change)
    {
        lock (_gate)
        {
            var records = Read();
            change(records);
            try
            {
                var temp = _file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(records));
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save the running server list");
            }
        }
    }

    private Dictionary<Guid, RunningServerRecord> Read()
    {
        try
        {
            return File.Exists(_file)
                ? JsonSerializer.Deserialize<Dictionary<Guid, RunningServerRecord>>(File.ReadAllText(_file)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the running server list");
            return new();
        }
    }
}
