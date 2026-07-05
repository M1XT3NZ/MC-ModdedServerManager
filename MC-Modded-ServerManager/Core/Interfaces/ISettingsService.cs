using MC_Modded_ServerManager.Core.Models;

namespace MC_Modded_ServerManager.Core.Interfaces;

public interface ISettingsService
{
    Task<AppSettings> GetAsync(CancellationToken cancellationToken);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken);
    Task<string?> GetCurseForgeApiKeyAsync(CancellationToken cancellationToken);
    Task SetCurseForgeApiKeyAsync(string apiKey, CancellationToken cancellationToken);
}
