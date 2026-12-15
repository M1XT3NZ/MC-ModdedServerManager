using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC_Modded_ServerManager.Core.Enums;
using MC_Modded_ServerManager.Core.Models;
using MC_Modded_ServerManager.Presentation.Dialogs;

namespace MC_Modded_ServerManager.Presentation.ViewModels;

/// <summary>The Mods page: mods added on top of the modpack, from a jar or from CurseForge.</summary>
public sealed partial class MainViewModel
{
    public const int ModsTabIndex = 5;

    public ObservableCollection<ExtraMod> ExtraMods { get; } = new();

    public ObservableCollection<CurseForgeModResult> ModSearchResults { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchModsCommand))]
    private string _modSearchText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchModsCommand))]
    private bool _isSearchingMods;

    /// <summary>Result of the last search or add, shown on the page.</summary>
    [ObservableProperty]
    private string _modsMessage = string.Empty;

    [ObservableProperty]
    private string _modTargetText = string.Empty;

    private void RefreshExtraMods()
    {
        ExtraMods.Clear();
        if (SelectedProfile is null)
        {
            ModTargetText = string.Empty;
            return;
        }

        foreach (var mod in SelectedProfile.ExtraMods.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase))
        {
            ExtraMods.Add(mod);
        }

        var (version, loader) = _extraMods.GetTarget(SelectedProfile);
        ModTargetText = (version, loader) switch
        {
            (null, ModLoaderType.Unknown) => "The server's Minecraft version and modloader are unknown, so search shows mods for every version. Set them under Modpack Updates.",
            (null, _) => $"Searching {loader} mods for every Minecraft version. Set the version under Modpack Updates.",
            (_, ModLoaderType.Unknown) => $"Searching mods for Minecraft {version}, any modloader.",
            _ => $"Searching mods for Minecraft {version} with {loader}."
        };
    }

    private bool CanSearchMods() => !IsSearchingMods && !string.IsNullOrWhiteSpace(ModSearchText);

    [RelayCommand(CanExecute = nameof(CanSearchMods))]
    private async Task SearchModsAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        IsSearchingMods = true;
        ModsMessage = string.Empty;
        try
        {
            var (version, loader) = _extraMods.GetTarget(SelectedProfile);
            var result = await _curseForgeService.SearchModsAsync(ModSearchText, version, loader, CancellationToken.None);
            ModSearchResults.Clear();
            if (!result.Success || result.Value is null)
            {
                ModsMessage = result.Message;
                return;
            }

            foreach (var mod in result.Value)
            {
                ModSearchResults.Add(mod);
            }

            if (ModSearchResults.Count == 0)
            {
                ModsMessage = $"No mods found for \"{ModSearchText.Trim()}\".";
            }
        }
        finally
        {
            IsSearchingMods = false;
        }
    }

    [RelayCommand]
    private async Task AddCurseForgeModAsync(CurseForgeModResult? mod)
    {
        if (SelectedProfile is null || mod is null)
        {
            return;
        }

        var profile = SelectedProfile;
        await RunBusyAsync($"Adding {mod.Name}", async token =>
        {
            var result = await _extraMods.AddFromCurseForgeAsync(profile, mod, CreateProgress(), token);
            ModsMessage = result.Message;
            return result;
        });
        RefreshExtraMods();
    }

    [RelayCommand]
    private async Task AddModJarAsync()
    {
        var storage = DialogService.MainWindow?.StorageProvider;
        if (SelectedProfile is null || storage is null)
        {
            return;
        }

        var modsFolder = Path.Combine(SelectedProfile.ServerRootFolder, "mods");
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose mod jars",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Mod jar") { Patterns = ["*.jar"] }],
            SuggestedStartLocation = Directory.Exists(modsFolder) ? await storage.TryGetFolderFromPathAsync(modsFolder) : null
        });
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count == 0)
        {
            return;
        }

        var profile = SelectedProfile;
        await RunBusyAsync("Adding mods", async token =>
        {
            var messages = new List<string>();
            var failed = false;
            foreach (var path in paths)
            {
                var result = await _extraMods.AddJarAsync(profile, path, token);
                failed |= !result.Success;
                messages.Add(result.Message);
            }

            ModsMessage = string.Join(" ", messages);
            return failed ? OperationResult.Fail(ModsMessage) : OperationResult.Ok(ModsMessage);
        });
        RefreshExtraMods();
    }

    [RelayCommand]
    private async Task RemoveExtraModAsync(ExtraMod? mod)
    {
        if (SelectedProfile is null || mod is null)
        {
            return;
        }

        if (!await DialogService.ConfirmAsync("Remove mod",
                $"Remove {mod.Name} from {SelectedProfile.ServerName}? Its jar is deleted from the mods folder.",
                "Remove", destructive: true))
        {
            return;
        }

        var profile = SelectedProfile;
        await RunBusyAsync($"Removing {mod.Name}", async token =>
        {
            var result = await _extraMods.RemoveAsync(profile, mod, token);
            ModsMessage = result.Message;
            return result;
        });
        RefreshExtraMods();
    }
}
