using System.Globalization;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #183 phase 4: a person's quiet hours and digest interval (<see cref="AskPreference"/>). During quiet hours, and until the
/// digest interval has passed since the last digest, low-urgency asks wait ("holding"); when they are released they come with one
/// digest message. Pure: no I/O.
/// </summary>
public static class AskQuietHours
{
    public const int MaxDigestMinutes = 7 * 24 * 60;

    /// <summary><c>HH:mm-HH:mm</c>, as minutes from midnight; the start may be after the end (the window spans midnight).</summary>
    public static bool TryParse(string? text, out int start, out int end)
    {
        start = end = 0;
        var parts = (text ?? "").Split('-', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && Minutes(parts[0], out start) && Minutes(parts[1], out end) && start != end;
    }

    public static bool TryFindZone(string? id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id))
            return true;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var found))
            return false;
        zone = found;
        return true;
    }

    /// <summary>The person has quiet hours or a digest interval, so their low-urgency asks are batched.</summary>
    public static bool UsesDigest(AskPreference? preference) =>
        preference is not null && (TryParse(preference.QuietHours, out _, out _) || preference.DigestMinutes > 0);

    /// <summary>Whether <paramref name="utcNow"/> falls in the person's quiet hours, in their time zone.</summary>
    public static bool IsQuiet(AskPreference? preference, DateTime utcNow)
    {
        if (preference is null || !TryParse(preference.QuietHours, out var start, out var end) || !TryFindZone(preference.TimeZone, out var zone))
            return false;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone);
        var minute = local.Hour * 60 + local.Minute;
        return start < end ? minute >= start && minute < end : minute >= start || minute < end;
    }

    /// <summary>Low-urgency asks wait: quiet hours, or the digest interval has not passed since the last digest.</summary>
    public static bool IsHolding(AskPreference? preference, DateTime utcNow) =>
        IsQuiet(preference, utcNow)
        || preference is { DigestMinutes: > 0, LastDigestAt: { } last } && utcNow < last.AddMinutes(preference.DigestMinutes);

    private static bool Minutes(string text, out int minutes)
    {
        minutes = 0;
        if (!TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return false;
        minutes = time.Hour * 60 + time.Minute;
        return true;
    }
}
