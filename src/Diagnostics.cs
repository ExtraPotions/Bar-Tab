using System.Runtime.InteropServices;
using System.Text;

namespace BarTab;

// Builds a plain-text status report from what Bar Tab holds in memory, for pasting into an issue.
// An issue is public: API keys and tokens never go in, accounts are numbered because their names are the user's own,
// and T3 Code's own error texts stay out because they can say anything. Nothing is written to disk.
internal static class Diagnostics
{
    public static string Build(IReadOnlyList<ProviderSnapshot> snapshots, Settings settings, string? t3Error, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bar Tab {UpdateChecker.CurrentVersionString}");
        sb.AppendLine($"Windows {Environment.OSVersion.Version}");
        sb.AppendLine($"Source: {(settings.UseT3CodeSource ? "T3 Code" : "CLI")}" +
            $"{(settings.UseT3CodeSource && !string.IsNullOrWhiteSpace(t3Error) ? $" (T3: {t3Error})" : "")}");
        sb.AppendLine($"Style: {settings.TaskbarStyle}, {settings.StripLayout}; strip {(settings.ShowTaskbarStrip ? "on" : "off")}, " +
            $"tray {(settings.ShowTrayIcon ? "on" : "off")}, background refresh " +
            $"{(settings.BackgroundRefresh ? $"{settings.BackgroundIntervalMinutes}m" : "off")}");
        sb.AppendLine();

        int[] numbers = StripRenderer.AccountNumbers(snapshots);
        for (int i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            string name = Formatters.DefaultName(s.Kind) + (numbers[i] > 0 ? $" {numbers[i]}" : "");
            string plan = string.IsNullOrWhiteSpace(s.Plan) ? "" : $" [{s.Plan}]";
            string age = s.CheckedAt is null ? "never checked" : $"checked {Formatters.FormatAge(s.CheckedAt, now).ToLowerInvariant()}";
            string state = s.IsRefreshing ? ", refreshing" : "";
            sb.AppendLine($"{name}{plan} ({s.Source}), {age}{state}");
            if (s.FailureKind != ProviderFailureKind.None)
                sb.AppendLine($"  {(s.IsStale ? "Out of date" : "Failed")}: {s.FailureKind}{(s.Source == "T3 Code" ? "" : $" - {s.FailureMessage ?? "no message"}")}");
            foreach (var w in s.Windows)
            {
                string reset = Formatters.FormatResetLine(w, now, CountdownStyle.Detailed) ?? "no reset time";
                string runsOut = Formatters.FormatRunsOut(w, now) is string r ? $", {r.ToLowerInvariant()}" : "";
                sb.AppendLine($"  {w.Label}: {Formatters.FormatPercentNumber(w.ClampedUsed)} used, {reset.ToLowerInvariant()}{runsOut}");
            }
            if (s.BankedResets is BankedResets b)
                sb.AppendLine($"  {Formatters.FormatBankedResets(b, s.Kind)}");
        }
        return sb.ToString().TrimEnd();
    }
}

internal static class Clipboard
{
    private const uint CF_UNICODETEXT = 13, GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr mem);

    public static bool SetText(IntPtr owner, string text)
    {
        if (!OpenClipboard(owner)) return false;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (mem == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(mem);
            if (ptr == IntPtr.Zero) { GlobalFree(mem); return false; }
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
            GlobalUnlock(mem);
            // On success the clipboard owns the memory.
            if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero) { GlobalFree(mem); return false; }
            return true;
        }
        finally { CloseClipboard(); }
    }
}
