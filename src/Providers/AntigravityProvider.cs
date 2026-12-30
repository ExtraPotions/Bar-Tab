using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BarTab;

internal static class AntigravityProvider
{
    public static string? FindExecutable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return ProcessHelper.FindExecutable(
            "agy.exe",
            Path.Combine(local, "agy", "bin", "agy.exe"),
            Path.Combine(local, "Microsoft", "WinGet", "Links", "agy.exe")); // winget's portable install
    }

    public static async Task<ProviderSnapshot> ReadAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "antigravity", ProviderKind.Antigravity, "Antigravity", null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? exe = FindExecutable();
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "Antigravity CLI not found");

        // Prefer `agy usage --json` (fails fast when signed out instead of blocking on OAuth).
        var direct = await ProcessHelper.RunInteractiveAsync(
            exe,
            new[] { "usage", "--json" },
            stdinLines: null,
            stopWhenOutput: null,
            stopWhenError: HasAuthPrompt,
            timeout: TimeSpan.FromSeconds(15),
            extraEnv: null,
            ct: ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested) return baseSnap;
        if (HasAuthPrompt(direct.StdOut) || HasAuthPrompt(direct.StdErr))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Not signed in");

        if (direct.Completed && !string.IsNullOrWhiteSpace(direct.StdOut))
        {
            var parsed = TryParseReport(baseSnap, direct.StdOut, DateTimeOffset.UtcNow);
            if (parsed is not null) return parsed;
        }

        // Fallback for older CLI builds: `agy -p "/usage" --output-format json --print-timeout 15s`
        var fallback = await ProcessHelper.RunInteractiveAsync(
            exe,
            new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "15s" },
            stdinLines: null,
            stopWhenOutput: s => HasAuthPrompt(s) || LooksLikeCompleteJson(s),
            stopWhenError: HasAuthPrompt,
            timeout: TimeSpan.FromSeconds(18),
            extraEnv: null,
            ct: ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested) return baseSnap;
        if (HasAuthPrompt(fallback.StdOut) || HasAuthPrompt(fallback.StdErr))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Not signed in");
        if (fallback.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Antigravity CLI timed out");

        if (TryParseReport(baseSnap, fallback.StdOut, DateTimeOffset.UtcNow) is ProviderSnapshot ok)
            return ok;

        var fk = ProcessHelper.ClassifyCliError(fallback.StdErr + "\n" + direct.StdErr, out string msg);
        return baseSnap.WithFailureKeepingReading(fk, msg);
    }

    private static bool HasAuthPrompt(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string lower = text.ToLowerInvariant();
        return lower.Contains("authentication required") ||
               lower.Contains("waiting for authentication") ||
               lower.Contains("please sign in");
    }

    private static bool LooksLikeCompleteJson(string stdout)
    {
        string t = stdout.Trim();
        if (!t.StartsWith('{') || !t.EndsWith('}')) return false;
        try
        {
            using var doc = JsonDocument.Parse(t);
            return doc.RootElement.TryGetProperty("status", out _) || doc.RootElement.TryGetProperty("groups", out _);
        }
        catch (JsonException) { return false; }
    }

    internal static ProviderSnapshot? TryParseReport(ProviderSnapshot baseSnap, string stdout, DateTimeOffset now)
    {
        string trimmed = stdout.Trim();
        if (!trimmed.StartsWith('{')) return null;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            JsonElement groupsEl;
            if (root.TryGetProperty("command", out var cmd) && cmd.ValueKind == JsonValueKind.Object &&
                cmd.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("groups", out var g1) && g1.ValueKind == JsonValueKind.Array)
            {
                groupsEl = g1;
            }
            else if (root.TryGetProperty("groups", out var g2) && g2.ValueKind == JsonValueKind.Array)
            {
                groupsEl = g2;
            }
            else
            {
                return null;
            }

            var windows = new List<QuotaWindow>();
            foreach (var group in groupsEl.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;
                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;

                string groupName = ResolveGroupName(group, buckets);
                foreach (string targetWindow in new[] { "5h", "weekly" })
                {
                    foreach (var bucket in buckets.EnumerateArray())
                    {
                        if (bucket.ValueKind != JsonValueKind.Object) continue;
                        string? win = GetString(bucket, "window");
                        if (!string.Equals(win, targetWindow, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!bucket.TryGetProperty("remaining_fraction", out var remEl) || remEl.ValueKind != JsonValueKind.Number)
                            continue;

                        double rem = remEl.GetDouble();
                        if (!double.IsFinite(rem)) continue;
                        double used = Math.Round((1.0 - rem) * 100.0, 1);

                        DateTimeOffset? resets = ParseIso(GetString(bucket, "reset_time"));
                        bool isUnused = rem >= 1.0 && resets is DateTimeOffset r && r <= DateTimeOffset.FromUnixTimeSeconds(86400);
                        if (isUnused) resets = null;

                        string periodLabel = targetWindow == "5h" ? "5-hour" : "Weekly";
                        string id = GetString(bucket, "id") ?? $"{groupName}_{targetWindow}";
                        string label = $"{groupName} · {periodLabel}";
                        if (!windows.Any(w => string.Equals(w.Label, label, StringComparison.OrdinalIgnoreCase)))
                            windows.Add(new QuotaWindow(id, label, used, resets, isUnused));
                    }
                }
            }

            if (windows.Count == 0) return null;
            return new ProviderSnapshot(
                baseSnap.Key,
                ProviderKind.Antigravity,
                baseSnap.Name,
                null,
                "CLI",
                windows,
                null,
                now);
        }
        catch (JsonException) { return null; }
    }

    private static string ResolveGroupName(JsonElement group, JsonElement buckets)
    {
        foreach (var b in buckets.EnumerateArray())
        {
            string? id = GetString(b, "id");
            if (id is "gemini-5h" or "gemini-weekly") return "Gemini";
            if (id is "3p-5h" or "3p-weekly") return "Claude & GPT";
        }
        string raw = GetString(group, "name")?.Trim() ?? "";
        return string.IsNullOrEmpty(raw) ? "Models" : raw;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? ParseIso(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto : null;
}
