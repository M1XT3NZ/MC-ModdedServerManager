using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MC_Modded_ServerManager.Presentation.Dialogs;

/// <summary>Themed message/confirmation dialog. Closes with true when confirmed.</summary>
public partial class MessageDialogWindow : Window, IDialogResult
{
    public object? Result { get; private set; }

    // Required by the Avalonia XAML loader and previewer.
    public MessageDialogWindow() : this("Message", string.Empty, "OK", null, false, null, null)
    {
    }

    public MessageDialogWindow(
        string title,
        string message,
        string confirmText,
        string? cancelText,
        bool destructive,
        string? linkText,
        string? linkUrl)
    {
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        MessageText.Text = message;

        ConfirmButton.Content = confirmText;
        ConfirmButton.Classes.Add(destructive ? "danger" : "accent");

        if (cancelText is null)
        {
            CancelButton.IsVisible = false;
            // With only one button, Escape should still close the dialog.
            ConfirmButton.IsCancel = true;
        }
        else
        {
            CancelButton.Content = cancelText;
        }

        if (!string.IsNullOrWhiteSpace(linkUrl))
        {
            Link.Content = string.IsNullOrWhiteSpace(linkText) ? linkUrl : linkText;
            Link.NavigateUri = new Uri(linkUrl);
            Link.IsVisible = true;
        }

        // Destructive actions focus Cancel so Enter does not confirm by accident.
        Opened += (_, _) => (destructive && cancelText is not null ? CancelButton : ConfirmButton).Focus();
    }

    private void ConfirmButton_Click(object? sender, RoutedEventArgs e) => CloseWith(true);

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => CloseWith(false);

    private void CloseWith(bool result)
    {
        Result = result;
        Close(result);
    }
}
