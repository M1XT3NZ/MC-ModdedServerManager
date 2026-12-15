using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using MC_Modded_ServerManager.Core.Enums;

namespace MC_Modded_ServerManager.Presentation.Converters;

/// <summary>Maps a <see cref="ServerStatus"/> to its indicator color.</summary>
public sealed class StatusToBrushConverter : IValueConverter
{
    public static readonly StatusToBrushConverter Instance = new();

    private static readonly IBrush Online = new SolidColorBrush(Color.Parse("#5EC27F"));
    private static readonly IBrush Busy = new SolidColorBrush(Color.Parse("#E5B454"));
    private static readonly IBrush Crashed = new SolidColorBrush(Color.Parse("#E05D5D"));
    private static readonly IBrush Offline = new SolidColorBrush(Color.Parse("#6F7987"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ServerStatus.Online => Online,
        ServerStatus.Crashed => Crashed,
        ServerStatus.Starting or ServerStatus.Stopping or ServerStatus.Restarting or ServerStatus.Updating or ServerStatus.BackingUp => Busy,
        _ => Offline
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>True when the bound index equals the converter parameter; used to show one page at a time.</summary>
public sealed class IndexEqualsConverter : IValueConverter
{
    public static readonly IndexEqualsConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int index && int.TryParse(parameter?.ToString(), out var expected) && index == expected;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Colors console lines by log kind (errors red, warnings amber).</summary>
public sealed class LogKindToBrushConverter : IValueConverter
{
    public static readonly LogKindToBrushConverter Instance = new();

    private static readonly IBrush Error = new SolidColorBrush(Color.Parse("#F07C7C"));
    private static readonly IBrush Warning = new SolidColorBrush(Color.Parse("#E5B454"));
    private static readonly IBrush Activity = new SolidColorBrush(Color.Parse("#7CC8E6"));
    private static readonly IBrush Normal = new SolidColorBrush(Color.Parse("#D0D6DD"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        LogEntryKind.Error or LogEntryKind.Crash => Error,
        LogEntryKind.Warning => Warning,
        LogEntryKind.Activity => Activity,
        _ => Normal
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Formats a byte count as "1.4 GB".</summary>
public sealed class BytesToSizeConverter : IValueConverter
{
    public static readonly BytesToSizeConverter Instance = new();
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null)
        {
            return "—";
        }

        double size = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
        var unit = 0;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? $"{size:0} {Units[unit]}" : $"{size:0.0} {Units[unit]}";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

/// <summary>Strips the "[time] [thread/LEVEL] [logger]:" prefix of a server line for the activity feed.</summary>
public sealed partial class ActivityTextConverter : IValueConverter
{
    public static readonly ActivityTextConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? LogPrefix().Replace(text, string.Empty) : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\[[^\]]*\]\s*)+:\s*")]
    private static partial System.Text.RegularExpressions.Regex LogPrefix();
}

/// <summary>Readable names for enum values shown in drop-downs ("CheckEveryXHours" → "Check every X hours").</summary>
public sealed class EnumDisplayConverter : IValueConverter
{
    public static readonly EnumDisplayConverter Instance = new();

    private static readonly Dictionary<string, string> Names = new()
    {
        ["ManualOnly"] = "Manual only",
        ["CheckOnAppStartup"] = "Check when the app starts",
        ["CheckBeforeScheduledRestart"] = "Check and apply at scheduled restarts",
        ["CheckEveryXHours"] = "Check every X hours",
        ["SafeUpdate"] = "Safe: keep files you added",
        ["FullUpdate"] = "Full: remove everything not in the pack",
        ["Unknown"] = "Any",
        ["NeoForge"] = "NeoForge",
        ["PlayerJoined"] = "Joined",
        ["PlayerLeft"] = "Left"
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Enum e && Names.TryGetValue(e.ToString(), out var name) ? name : value?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}
