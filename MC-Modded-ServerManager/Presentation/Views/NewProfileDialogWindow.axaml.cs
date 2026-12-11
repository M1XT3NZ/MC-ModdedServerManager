using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MC_Modded_ServerManager.Presentation.Dialogs;

namespace MC_Modded_ServerManager.Presentation.Views;

/// <summary>Asks for a profile name. Closes with the trimmed name, or null when cancelled.</summary>
public partial class NewProfileDialogWindow : Window, IDialogResult
{
    public object? Result { get; private set; }

    private readonly string _baseDirectory;

    // Required by the Avalonia XAML loader and previewer.
    public NewProfileDialogWindow() : this(string.Empty)
    {
    }

    public NewProfileDialogWindow(string baseDirectory)
    {
        InitializeComponent();
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModdedMinecraftServerManager", "servers")
            : baseDirectory;

        ProfileNameBox.Text = "New Server";
        Opened += (_, _) =>
        {
            ProfileNameBox.SelectAll();
            ProfileNameBox.Focus();
        };
        UpdatePreview();
    }

    public string ProfileName => (ProfileNameBox.Text ?? string.Empty).Trim();

    public string ServerRootFolder => Path.Combine(_baseDirectory, SanitizeFolderName(ProfileName));

    private void ProfileNameBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        ValidationText.IsVisible = false;
        UpdatePreview();
    }

    private void CreateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            ValidationText.IsVisible = true;
            ProfileNameBox.Focus();
            return;
        }

        Result = ProfileName;
        Close(ProfileName);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close(null);

    private void UpdatePreview()
    {
        if (FolderPreviewText is not null)
        {
            FolderPreviewText.Text = ServerRootFolder;
        }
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
