using System.Globalization;

namespace MC_Modded_ServerManager.Infrastructure.Scheduling;

/// <summary>Times of day typed by the user: "4", "04:00", "4:30" or "16:00".</summary>
public static class ScheduleTime
{
    private static readonly string[] Formats = [@"h\:mm", @"hh\:mm", "%h", "hh"];

    /// <remarks>Plain <see cref="TimeSpan.TryParse(string?, out TimeSpan)"/> reads "4" as four days.</remarks>
    public static bool TryParse(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text) ||
            !TimeSpan.TryParseExact(text.Trim(), Formats, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1))
        {
            return false;
        }

        time = parsed;
        return true;
    }

    public static string Format(TimeSpan time) => time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
