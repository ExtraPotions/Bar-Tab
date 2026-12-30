using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BarTab;

internal static class ClaudeProvider
{
    private const string InitId = "bartab-init";
    private const string UsageId = "bartab-usage";

    public static string? FindExecutable()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ProcessHelper.FindExecutable(
            "claude.exe",
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(home, ".claude", "local", "claude.exe"));
    }

    public static async Task<ProviderSnapshot> ReadAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "claude", ProviderKind.Claude, "Claude", null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? exe = FindExecutable();
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "Claude CLI not found");

        // Without skip_behaviors the CLI analyses every local transcript before it answers (30 to 50 s with a long history).
        string[] stdin =
        {
            $"{{\"type\":\"control_request\",\"request_id\":\"{InitId}\",\"request\":{{\"subtype\":\"initialize\"}}}}",
            $"{{\"type\":\"control_request\",\"request_id\":\"{UsageId}\",\"request\":{{\"subtype\":\"get_usage\",\"skip_behaviors\":true}}}}",
        };
        string[] args =
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--no-session-persistence",
        };

        var result = await ProcessHelper.RunInteractiveAsync(
            exe,
            args,
            stdin,
            stopWhenOutput: HasCompletedResponse,
            stopWhenError: null,
            timeout: TimeSpan.FromSeconds(90), // an older CLI may ignore skip_behaviors
            extraEnv: null,
            ct: ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested) return baseSnap;
        if (result.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Claude CLI timed out");

        return ParseOutput(baseSnap, result.StdOut, result.StdErr, DateTimeOffset.UtcNow);
    }

    private static bool HasCompletedResponse(string stdout)
    {
        foreach (string line in stdout.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith('{') || !trimmed.Contains("\"control_response\"", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var t) || t.GetString() != "control_response") continue;
                if (!root.TryGetProperty("response", out var resp)) continue;
                string? id = resp.TryGetProperty("request_id", out var rid) ? rid.GetString() : null;
                string? sub = resp.TryGetProperty("subtype", out var st) ? st.GetString() : null;
                if (id == UsageId) return true;
                if (id == InitId && sub == "error") return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    internal static ProviderSnapshot ParseOutput(ProviderSnapshot baseSnap, string stdout, string stderr, DateTimeOffset now)
    {
        JsonElement? initResp = null;
        JsonElement? usageResp = null;
        var resultErrors = new List<string>();
        var docs = new List<JsonDocument>();

        try
        {
            foreach (string rawLine in stdout.Split('\n'))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith('{')) continue;
                try
                {
                    var doc = JsonDocument.Parse(line);
                    docs.Add(doc);
                    var root = doc.RootElement;
                    string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type == "control_response" && root.TryGetProperty("response", out var resp))
                    {
                        string? id = resp.TryGetProperty("request_id", out var rid) ? rid.GetString() : null;
                        if (id == InitId && initResp is null) initResp = resp;
                        else if (id == UsageId && usageResp is null) usageResp = resp;
                    }
                    else if (type == "result" && root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String)
                    {
                        resultErrors.Add(r.GetString() ?? "");
                    }
                }
                catch (JsonException) { }
            }

            string? initPlan = null;
            if (initResp is JsonElement initEl)
            {
                if (GetString(initEl, "subtype") == "error")
                {
                    var kind = ProcessHelper.ClassifyCliError(GetString(initEl, "error") ?? "", out string msg);
                    return baseSnap.WithFailureKeepingReading(kind, msg);
                }
                if (initEl.TryGetProperty("response", out var body) &&
                    body.TryGetProperty("account", out var acct) && acct.ValueKind == JsonValueKind.Object)
                {
                    string? apiProvider = GetString(acct, "apiProvider");
                    if (!string.IsNullOrEmpty(apiProvider) && !string.Equals(apiProvider, "firstParty", StringComparison.OrdinalIgnoreCase))
                        return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "API / cloud account");
                    initPlan = NormalizePlan(GetString(acct, "subscriptionType"));
                }
            }

            if (usageResp is not JsonElement usageEl)
            {
                string combined = string.Join("\n", resultErrors.Append(stderr));
                var kind = ProcessHelper.ClassifyCliError(combined, out string msg);
                return baseSnap.WithFailureKeepingReading(kind, msg);
            }

            if (GetString(usageEl, "subtype") == "error")
            {
                var kind = ProcessHelper.ClassifyCliError(GetString(usageEl, "error") ?? "", out string msg);
                return baseSnap.WithFailureKeepingReading(kind, msg);
            }

            if (!usageEl.TryGetProperty("response", out var report) || report.ValueKind != JsonValueKind.Object)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Claude response");

            if (report.TryGetProperty("rate_limits_available", out var avail) && avail.ValueKind == JsonValueKind.False)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No subscription limits");

            string? plan = initPlan ?? NormalizePlan(GetString(report, "subscription_type"));
            if (!report.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No rate limits in response");

            var windows = new List<QuotaWindow>();
            TryAddWindow(windows, limits, "five_hour", "five_hour", "5-hour");
            TryAddWindow(windows, limits, "seven_day", "seven_day", "Weekly");
            TryAddWindow(windows, limits, "seven_day_sonnet", "seven_day_sonnet", "Weekly · Sonnet");
            TryAddWindow(windows, limits, "seven_day_opus", "seven_day_opus", "Weekly · Opus");

            // Newer Claude CLI shape: model_scoped[] (e.g. Fable)
            if (limits.TryGetProperty("model_scoped", out var scoped) && scoped.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in scoped.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? modelName = GetString(item, "display_name");
                    if (string.IsNullOrWhiteSpace(modelName)) continue;
                    double? pct = GetDouble(item, "utilization_precise") ?? GetDouble(item, "utilization");
                    if (pct is null) continue;
                    string id = $"model_{modelName.ToLowerInvariant().Replace(' ', '_')}";
                    string label = $"Weekly · {modelName}";
                    if (!windows.Any(w => string.Equals(w.Label, label, StringComparison.OrdinalIgnoreCase)))
                        windows.Add(new QuotaWindow(id, label, pct.Value, ParseIso(GetString(item, "resets_at"))));
                }
            }

            // Alternate limits[] shape
            if (limits.TryGetProperty("limits", out var extraLimits) && extraLimits.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in extraLimits.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    double? pct = GetDouble(item, "percent") ?? GetDouble(item, "utilization");
                    if (pct is null) continue;
                    string kindName = GetString(item, "kind") ?? "limit";
                    string? modelName = null;
                    if (item.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.Object &&
                        sc.TryGetProperty("model", out var mo) && mo.ValueKind == JsonValueKind.Object)
                        modelName = GetString(mo, "display_name");
                    string baseLabel = kindName switch
                    {
                        // limits[] repeats five_hour, seven_day and model_scoped under these kinds; the shared label drops them.
                        "five_hour" or "session" => "5-hour",
                        "seven_day" or "weekly_all" => "Weekly",
                        "weekly_scoped" when !string.IsNullOrWhiteSpace(modelName) => "Weekly",
                        _ => kindName,
                    };
                    string label = string.IsNullOrWhiteSpace(modelName) ? baseLabel : $"{baseLabel} · {modelName}";
                    if (!windows.Any(w => string.Equals(w.Label, label, StringComparison.OrdinalIgnoreCase)))
                        windows.Add(new QuotaWindow($"{kindName}_{modelName}", label, pct.Value, ParseIso(GetString(item, "resets_at"))));
                }
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No active usage windows");

            BankedResets? banked = ParseBankedResets(limits, now);
            return new ProviderSnapshot(
                baseSnap.Key,
                ProviderKind.Claude,
                baseSnap.Name,
                plan,
                "CLI",
                windows,
                banked,
                now);
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    // Parses Claude's `cedar_ember` banked reset program if eligible and active.
    private static BankedResets? ParseBankedResets(JsonElement limits, DateTimeOffset now)
    {
        if (!limits.TryGetProperty("cedar_ember", out var program) || program.ValueKind != JsonValueKind.Object)
            return null;
        if (!program.TryGetProperty("eligible", out var elig) || elig.ValueKind != JsonValueKind.True)
            return null;
        if (!program.TryGetProperty("grants", out var grants) || grants.ValueKind != JsonValueKind.Array)
            return null;

        int total = 0;
        DateTimeOffset? earliest = null;
        foreach (var grant in grants.EnumerateArray())
        {
            if (grant.ValueKind != JsonValueKind.Object) continue;
            if (grant.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True) continue;
            if (grant.TryGetProperty("usable_now", out var u) && u.ValueKind == JsonValueKind.False) continue;
            DateTimeOffset? endsAt = ParseIso(GetString(grant, "ends_at"));
            if (endsAt is DateTimeOffset e && e <= now) continue;
            if (!grant.TryGetProperty("resets_left", out var rl) || rl.ValueKind != JsonValueKind.Number) continue;
            int left = rl.GetInt32();
            if (left <= 0) continue;
            total += left;
            if (endsAt is DateTimeOffset e2 && (earliest is null || e2 < earliest))
                earliest = e2;
        }
        return total > 0 ? new BankedResets(total, earliest, CanConsume: false) : null;
    }

    private static void TryAddWindow(List<QuotaWindow> windows, JsonElement parent, string prop, string id, string label)
    {
        if (!parent.TryGetProperty(prop, out var w) || w.ValueKind != JsonValueKind.Object) return;
        double? pct = GetDouble(w, "utilization_precise") ?? GetDouble(w, "utilization");
        if (pct is null) return;
        windows.Add(new QuotaWindow(id, label, pct.Value, ParseIso(GetString(w, "resets_at"))));
    }

    private static string? NormalizePlan(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("Claude ", StringComparison.OrdinalIgnoreCase))
            s = s["Claude ".Length..].Trim();
        return s.ToLowerInvariant() switch
        {
            "pro" => "Pro",
            "max" => "Max",
            "ultra" => "Ultra",
            "team" => "Team",
            "enterprise" => "Enterprise",
            _ => s,
        };
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? d : null;

    private static DateTimeOffset? ParseIso(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto : null;
}
