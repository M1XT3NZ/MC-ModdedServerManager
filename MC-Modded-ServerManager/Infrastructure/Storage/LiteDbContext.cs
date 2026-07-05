using LiteDB;
using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Infrastructure.Storage;

public sealed class LiteDbContext : IDisposable
{
    private static int _mapperConfigured;
    private readonly LiteDatabase _database;

    public LiteDbContext(AppDataPaths paths)
    {
        ConfigureMapper();
        _database = new LiteDatabase($"Filename={paths.DatabaseFile};Connection=shared");

        Profiles.EnsureIndex(profile => profile.ServerName);
        Backups.EnsureIndex(backup => backup.ServerId);
        Backups.EnsureIndex(backup => backup.CreatedAt);
    }

    public ILiteCollection<ServerProfile> Profiles => _database.GetCollection<ServerProfile>("server_profiles");
    public ILiteCollection<AppSettings> Settings => _database.GetCollection<AppSettings>("app_settings");
    public ILiteCollection<BackupEntry> Backups => _database.GetCollection<BackupEntry>("backups");

    private static void ConfigureMapper()
    {
        if (Interlocked.Exchange(ref _mapperConfigured, 1) == 1)
        {
            return;
        }

        BsonMapper.Global.Entity<ServerProfile>().Id(profile => profile.Id);
        BsonMapper.Global.Entity<AppSettings>().Id(settings => settings.Id);
        BsonMapper.Global.Entity<BackupEntry>().Id(backup => backup.Id);
        BsonMapper.Global.RegisterType(
            dateTimeOffset => dateTimeOffset.ToUnixTimeMilliseconds(),
            bson => DateTimeOffset.FromUnixTimeMilliseconds(bson.AsInt64));
    }

    public void Dispose()
    {
        _database.Dispose();
    }
}
