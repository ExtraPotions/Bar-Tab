using System.Globalization;

namespace BarTab;

internal static class Formatters
{
    public static string ShortMark(ProviderKind kind) => kind switch
    {
        ProviderKind.Claude => "C",
        ProviderKind.Codex => "X",
        ProviderKind.Cursor => "Cu",
        ProviderKind.Antigravity => "A",
        ProviderKind.GrokBuild => "G",
        _ => "?",
    };

    public static string DefaultName(ProviderKind kind) => kind switch
    {
        ProviderKind.Claude => "Claude",
        ProviderKind.Codex => "Codex",
        ProviderKind.Cursor => "Cursor",
        ProviderKind.Antigravity => "Antigravity",
        ProviderKind.GrokBuild => "Grok Build",
        _ => kind.ToString(),
    };

    public static string DefaultKey(ProviderKind kind) => kind switch
    {
        ProviderKind.Claude => "claude",
        ProviderKind.Codex => "codex",
        ProviderKind.Cursor => "cursor",
        ProviderKind.Antigravity => "antigravity",
        ProviderKind.GrokBuild => "grokbuild",
        _ => kind.ToString().ToLowerInvariant(),
    };

    public static string FormatPercentNumber(double value)
    {
        double clamped = Math.Clamp(value, 0, 100);
        double rounded = Math.Round(clamped, 1);
        if (Math.Abs(rounded - Math.Round(rounded)) < 0.05)
            return $"{(int)Math.Round(rounded)}%";
        return $"{rounded.ToString("0.0", CultureInfo.InvariantCulture)}%";
    }

    public static string FormatWindowPercent(QuotaWindow w, DisplayMagnitude magnitude)
    {
        double value = magnitude == DisplayMagnitude.Left ? w.PercentLeft : w.ClampedUsed;
        string suffix = magnitude == DisplayMagnitude.Left ? "left" : "used";
        return $"{FormatPercentNumber(value)} {suffix}";
    }

    public static string FormatShortPercent(QuotaWindow w, DisplayMagnitude magnitude)
    {
        double value = magnitude == DisplayMagnitude.Left ? w.PercentLeft : w.ClampedUsed;
        return $"{(int)Math.Round(Math.Clamp(value, 0, 100))}%";
    }

    public static string FormatCountdown(DateTimeOffset resetsAt, DateTimeOffset now, CountdownStyle style)
    {
        var remaining = resetsAt - now;
        if (remaining <= TimeSpan.Zero) return "now";
        if (remaining < TimeSpan.FromMinutes(1)) return "<1m";

        int days = remaining.Days;
        int hours = remaining.Hours;
        int minutes = remaining.Minutes;

        if (style == CountdownStyle.Short)
        {
            if (days > 0) return $"{days}d";
            if (hours > 0) return $"{hours}h";
            return $"{Math.Max(1, minutes)}m";
        }

        if (days > 0) return hours > 0 ? $"{days}d {hours}h" : $"{days}d";
        if (hours > 0) return minutes > 0 ? $"{hours}h {minutes}m" : $"{hours}h";
        return $"{Math.Max(1, minutes)}m";
    }

    public static string? FormatResetLine(QuotaWindow w, DateTimeOffset now, CountdownStyle style)
    {
        if (w.IsUnused || w.ResetsAt is not DateTimeOffset resetsAt) return null;
        if (resetsAt <= DateTimeOffset.FromUnixTimeSeconds(86400)) return null;

        string countdown = FormatCountdown(resetsAt, now, style);
        return $"Resets {FormatWhen(resetsAt, now)} · {countdown}";
    }

    // "Runs out Thu 3:10 PM" when the window is on pace to run out before it resets.
    public static string? FormatRunsOut(QuotaWindow w, DateTimeOffset now, bool compact = false)
    {
        if (w.RunsOutAt is not DateTimeOffset at) return null;
        string when = at <= now ? "now" : FormatWhen(at, now);
        return compact ? $"Out {when}" : $"Runs out {when}";
    }

    private static string FormatWhen(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var localNow = now.ToLocalTime();
        string clock = FormatClock(local);
        if (local.Date == localNow.Date) return clock;
        if (local.Date == localNow.Date.AddDays(1)) return $"Tomorrow {clock}";
        return $"{DayAbbrev(local.DayOfWeek)} {clock}";
    }

    public static string FormatAge(DateTimeOffset? checkedAt, DateTimeOffset now)
    {
        if (checkedAt is not DateTimeOffset t) return "";
        var age = now - t;
        if (age < TimeSpan.FromMinutes(1)) return "Just now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes}m ago";
        if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours}h ago";
        return $"{(int)age.TotalDays}d ago";
    }

    public static string FormatBankedResets(BankedResets banked, ProviderKind kind)
    {
        string noun = banked.AvailableCount == 1 ? "reset available" : "resets available";
        // Bar Tab can't use Claude's, so the line says where they are used.
        if (kind == ProviderKind.Claude) noun += " in Claude Code";
        if (banked.NextExpiresAt is DateTimeOffset exp)
        {
            var local = exp.ToLocalTime();
            return $"{banked.AvailableCount} {noun} · exp {MonthAbbrev(local.Month)} {local.Day}";
        }
        return $"{banked.AvailableCount} {noun}";
    }

    private static string FormatClock(DateTimeOffset local)
    {
        int hour12 = local.Hour % 12;
        if (hour12 == 0) hour12 = 12;
        string ampm = local.Hour >= 12 ? "PM" : "AM";
        return $"{hour12}:{local.Minute:00} {ampm}";
    }

    private static string DayAbbrev(DayOfWeek dow) => dow switch
    {
        DayOfWeek.Sunday => "Sun",
        DayOfWeek.Monday => "Mon",
        DayOfWeek.Tuesday => "Tue",
        DayOfWeek.Wednesday => "Wed",
        DayOfWeek.Thursday => "Thu",
        DayOfWeek.Friday => "Fri",
        DayOfWeek.Saturday => "Sat",
        _ => "",
    };

    private static string MonthAbbrev(int month) => month switch
    {
        1 => "Jan",
        2 => "Feb",
        3 => "Mar",
        4 => "Apr",
        5 => "May",
        6 => "Jun",
        7 => "Jul",
        8 => "Aug",
        9 => "Sep",
        10 => "Oct",
        11 => "Nov",
        12 => "Dec",
        _ => "",
    };
}
