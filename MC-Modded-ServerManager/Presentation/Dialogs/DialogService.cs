using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace MC_Modded_ServerManager.Presentation.Dialogs;

/// <summary>Implemented by dialogs so their result survives when they are shown without an owner.</summary>
public interface IDialogResult
{
    object? Result { get; }
}

/// <summary>Themed, awaitable replacements for message boxes.</summary>
public static class DialogService
{
    public static Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", bool destructive = false)
        => ShowAsync<bool>(new MessageDialogWindow(title, message, confirmText, "Cancel", destructive, null, null));

    public static Task InfoAsync(string title, string message, string? linkText = null, string? linkUrl = null)
        => ShowAsync<bool>(new MessageDialogWindow(title, message, "OK", null, false, linkText, linkUrl));

    /// <summary>Shows a dialog modally over the main window, or as a normal window while the main window is hidden.</summary>
    public static async Task<T?> ShowAsync<T>(Window dialog)
    {
        var owner = MainWindow;
        if (owner is { IsVisible: true })
        {
            return await dialog.ShowDialog<T?>(owner);
        }

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowInTaskbar = true;
        var closed = new TaskCompletionSource<T?>();
        dialog.Closed += (_, _) => closed.TrySetResult(dialog is IDialogResult { Result: T result } ? result : default);
        dialog.Show();
        return await closed.Task;
    }

    public static Window? MainWindow =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
}
