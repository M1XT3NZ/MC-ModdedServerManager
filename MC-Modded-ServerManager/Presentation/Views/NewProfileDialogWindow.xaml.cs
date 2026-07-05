using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MC_Modded_ServerManager.Presentation.Views;

public partial class NewProfileDialogWindow : Window
{
    private readonly string _baseDirectory;

    public NewProfileDialogWindow(string baseDirectory)
    {
        InitializeComponent();
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ModdedMinecraftServerManager", "servers")
            : baseDirectory;

        ProfileNameBox.Text = "New Server";
        Loaded += (_, _) =>
        {
            ProfileNameBox.SelectAll();
            ProfileNameBox.Focus();
        };
        UpdatePreview();
    }

    public string ProfileName => ProfileNameBox.Text.Trim();

    public string ServerRootFolder => Path.Combine(_baseDirectory, SanitizeFolderName(ProfileName));

    private void ProfileNameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ProfileName))
        {
            MessageBox.Show("Enter a profile name.", "New Profile", MessageBoxButton.OK, MessageBoxImage.Information);
            ProfileNameBox.Focus();
            return;
        }

        DialogResult = true;
    }

    private void UpdatePreview()
    {
        FolderPreviewText.Text = ServerRootFolder;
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
