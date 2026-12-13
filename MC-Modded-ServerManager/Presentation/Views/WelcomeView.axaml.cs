using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MC_Modded_ServerManager.Infrastructure.Minecraft;
using MC_Modded_ServerManager.Presentation.ViewModels;

namespace MC_Modded_ServerManager.Presentation.Views;

/// <summary>
/// First-run and "add a server" page: pick how to set the server up, then fill in the details on the same page.
/// </summary>
public partial class WelcomeView : UserControl
{
    private static readonly string[] MemoryOptions = ["2G", "3G", "4G", "5G", "6G", "8G", "10G", "12G", "16G", "20G", "24G", "32G"];

    private MainViewModel? _viewModel;
    private NewServerSource _source;
    private bool _nameEditedByUser;
    private string _autoName = string.Empty;

    public WelcomeView()
    {
        InitializeComponent();

        MemoryBox.ItemsSource = MemoryOptions;
        ApplyMemoryRecommendation();

        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            }

            _viewModel = DataContext as MainViewModel;
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            }
        };
    }

    /// <summary>Shows the details form for one way of setting up a server.</summary>
    public void ShowForm(NewServerSource source)
    {
        _source = source;
        _nameEditedByUser = false;
        ProfileNameBox.Text = string.Empty;
        ModpackBox.Text = string.Empty;
        ApiKeyBox.Text = string.Empty;
        ExistingFolderBox.Text = string.Empty;
        ValidationText.IsVisible = false;
        StartWhenReadyBox.IsChecked = true;
        SetName("New Server");
        ApplyMemoryRecommendation();

        (FormHeading.Text, FormHint.Text, FormIcon.Data, CreateButton.Content) = source switch
        {
            NewServerSource.ExistingFolder => ("Use an existing server", "Choose the folder with your server files. They stay where they are.",
                Icon("IconFolder"), "Add Server"),
            NewServerSource.Empty => ("Start empty", "Creates a server folder; add your server jar or start script to it afterwards.",
                Icon("IconAdd"), "Create Server"),
            _ => ("Install a CurseForge modpack", "Paste the modpack's link. The server pack and modloader are installed for you.",
                Icon("IconUpdates"), "Create and Install")
        };

        ModpackPanel.IsVisible = source == NewServerSource.CurseForgeModpack;
        ApiKeyPanel.IsVisible = _viewModel?.HasCurseForgeApiKey != true;
        ExistingPanel.IsVisible = source == NewServerSource.ExistingFolder;
        FolderPreviewPanel.IsVisible = source != NewServerSource.ExistingFolder;
        StartWhenReadyBox.IsVisible = source != NewServerSource.Empty;
        UpdatePreview();

        ChoiceSection.IsVisible = false;
        FormSection.IsVisible = true;
        (source switch
        {
            NewServerSource.CurseForgeModpack => ModpackBox,
            NewServerSource.ExistingFolder => ExistingFolderBox,
            _ => ProfileNameBox
        }).Focus();
    }

    private void ApplyMemoryRecommendation()
    {
        var dedicated = _viewModel?.Settings.DedicatedServerMachine == true;
        var (recommended, _, totalGb) = ServerFolderInspector.RecommendMemory(dedicated);
        // The largest choice that does not exceed the recommendation (e.g. 7G -> 6G).
        var recommendedGb = int.Parse(recommended.TrimEnd('G'));
        var max = MemoryOptions.LastOrDefault(option => int.Parse(option.TrimEnd('G')) <= recommendedGb) ?? MemoryOptions[0];
        MemoryBox.SelectedItem = max;
        MemoryHintText.Text = dedicated
            ? $"Maximum RAM for the server. This dedicated server has {totalGb} GB; {max} is recommended."
            : $"Maximum RAM for the server. This PC has {totalGb} GB; {max} is recommended.";
    }

    public void ShowChoices()
    {
        FormSection.IsVisible = false;
        ChoiceSection.IsVisible = true;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Each visit to the page starts at the choices.
        if (e.PropertyName == nameof(MainViewModel.ShowWelcome) && _viewModel?.ShowWelcome == true)
        {
            ShowChoices();
        }
    }

    private void Card_Click(object? sender, RoutedEventArgs e)
    {
        ShowForm(ReferenceEquals(sender, ExistingCard)
            ? NewServerSource.ExistingFolder
            : ReferenceEquals(sender, EmptyCard)
                ? NewServerSource.Empty
                : NewServerSource.CurseForgeModpack);
    }

    private void Back_Click(object? sender, RoutedEventArgs e) => ShowChoices();

    private void Input_Changed(object? sender, TextChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ProfileNameBox))
        {
            // TextChanged can arrive after SetName returns, so compare with the name we set.
            _nameEditedByUser = !string.Equals(ProfileNameBox.Text ?? string.Empty, _autoName, StringComparison.Ordinal);
        }

        // Name the server after the modpack until the user types a name.
        if (ReferenceEquals(sender, ModpackBox) && !_nameEditedByUser && GuessNameFromModpack(ModpackBox.Text) is { } guess)
        {
            SetName(guess);
        }

        ValidationText.IsVisible = false;
        UpdatePreview();
    }

    private void ExistingFolder_Changed(object? sender, TextChangedEventArgs e)
    {
        var folder = (ExistingFolderBox.Text ?? string.Empty).Trim();
        if (!_nameEditedByUser && folder.Length > 0 && Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } name)
        {
            SetName(name);
        }

        DetectionText.Text = folder.Length == 0
            ? "Choose the folder that contains server.properties or your start script."
            : !Directory.Exists(folder)
                ? "That folder does not exist."
                : ServerFolderInspector.DetectLaunch(folder).Describe();
        ValidationText.IsVisible = false;
    }

    private async void BrowseButton_Click(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose your server folder", AllowMultiple = false });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            ExistingFolderBox.Text = path;
        }
    }

    private async void CreateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (Validate() is { } error)
        {
            ValidationText.Text = error;
            ValidationText.IsVisible = true;
            return;
        }

        var max = MemoryBox.SelectedItem as string ?? "8G";
        var request = new NewServerRequest
        {
            Name = ProfileName,
            Source = _source,
            ModpackReference = (ModpackBox.Text ?? string.Empty).Trim(),
            ApiKey = ApiKeyPanel.IsVisible ? (ApiKeyBox.Text ?? string.Empty).Trim() : string.Empty,
            ExistingFolder = (ExistingFolderBox.Text ?? string.Empty).Trim(),
            MemoryMax = max,
            MemoryMin = $"{Math.Max(1, int.Parse(max.TrimEnd('G')) / 2)}G",
            StartWhenReady = _source != NewServerSource.Empty && StartWhenReadyBox.IsChecked == true
        };

        ShowChoices();
        await _viewModel.CreateServerAsync(request);
    }

    private string ProfileName => (ProfileNameBox.Text ?? string.Empty).Trim();

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            ProfileNameBox.Focus();
            return "Enter a server name.";
        }

        switch (_source)
        {
            case NewServerSource.CurseForgeModpack when string.IsNullOrWhiteSpace(ModpackBox.Text):
                ModpackBox.Focus();
                return "Paste the modpack's CurseForge link, slug or project ID.";
            case NewServerSource.CurseForgeModpack when ApiKeyPanel.IsVisible && string.IsNullOrWhiteSpace(ApiKeyBox.Text):
                ApiKeyBox.Focus();
                return "Enter a CurseForge API key. It is saved once for all servers.";
            case NewServerSource.ExistingFolder when !Directory.Exists((ExistingFolderBox.Text ?? string.Empty).Trim()):
                ExistingFolderBox.Focus();
                return "Choose a folder that exists.";
            default:
                return null;
        }
    }

    private void UpdatePreview()
    {
        var baseDirectory = _viewModel?.DefaultServerBaseDirectory ?? string.Empty;
        FolderPreviewText.Text = Path.Combine(baseDirectory, SanitizeFolderName(ProfileName));
    }

    private void SetName(string name)
    {
        _autoName = name;
        ProfileNameBox.Text = name;
    }

    private Geometry? Icon(string key) => this.TryFindResource(key, out var value) ? value as Geometry : null;

    /// <summary>"https://www.curseforge.com/minecraft/modpacks/all-the-mods-10" → "All The Mods 10".</summary>
    private static string? GuessNameFromModpack(string? reference)
    {
        var text = (reference ?? string.Empty).Trim().TrimEnd('/');
        if (text.Length == 0 || text.All(char.IsDigit))
        {
            return null;
        }

        var slug = text.Contains("/modpacks/", StringComparison.OrdinalIgnoreCase)
            ? text[(text.IndexOf("/modpacks/", StringComparison.OrdinalIgnoreCase) + "/modpacks/".Length)..].Split('/', '?')[0]
            : text.Contains('/') ? null : text;
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        return string.Join(' ', slug.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }

    private static string SanitizeFolderName(string value)
    {
        var fallback = "New Server";
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(candidate.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        sanitized = sanitized.TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }
}
