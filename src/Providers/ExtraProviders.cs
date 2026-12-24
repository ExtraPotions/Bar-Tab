using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BarTab;

internal static class CopilotProvider
{
    public static string? FindExecutable() =>
        ProcessHelper.FindExecutable(
            "gh.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe"));

    public static async Task<ProviderSnapshot> ReadAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "copilot", ProviderKind.Copilot, "GitHub Copilot", null, "gh CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? exe = FindExecutable();
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "GitHub CLI (gh) not found");

        var res = await ProcessHelper.RunInteractiveAsync(
            exe,
            new[] { "api", "copilot_internal/user" },
            stdinLines: null,
            stopWhenOutput: null,
            stopWhenError: null,
            timeout: TimeSpan.FromSeconds(15),
            extraEnv: null,
            ct: ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested) return baseSnap;
        if (res.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "GitHub CLI timed out");
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
        {
            var fk = ProcessHelper.ClassifyCliError(res.StdErr + "\n" + res.StdOut, out string msg);
            return baseSnap.WithFailureKeepingReading(fk, msg);
        }

        return ParseOutput(baseSnap, res.StdOut, DateTimeOffset.UtcNow);
    }

    internal static ProviderSnapshot ParseOutput(ProviderSnapshot baseSnap, string json, DateTimeOffset now)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Free accounts also report copilot_plan "individual", so the SKU has to be checked first.
            string? plan = GetString(root, "access_type_sku") == "free_limited_copilot"
                ? "Free"
                : NormalizePlan(GetString(root, "copilot_plan"));
            DateTimeOffset? resetAt = ParseIso(GetString(root, "quota_reset_date_utc") ?? GetString(root, "quota_reset_date"));

            var windows = new List<QuotaWindow>();
            if (root.TryGetProperty("quota_snapshots", out var qs) && qs.ValueKind == JsonValueKind.Object)
            {
                TryAddSnapshot(windows, qs, "premium_interactions", "Premium", resetAt);
                TryAddSnapshot(windows, qs, "chat", "Chat", resetAt);
                TryAddSnapshot(windows, qs, "completions", "Completions", resetAt);
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No Copilot quota limits");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Copilot, baseSnap.Name, plan, "gh CLI", windows, null, now);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Copilot response");
        }
    }

    private static void TryAddSnapshot(List<QuotaWindow> windows, JsonElement qs, string key, string label, DateTimeOffset? defaultReset)
    {
        if (!qs.TryGetProperty(key, out var snap) || snap.ValueKind != JsonValueKind.Object) return;
        if (snap.TryGetProperty("unlimited", out var unl) && unl.ValueKind == JsonValueKind.True) return;
        if (snap.TryGetProperty("has_quota", out var hq) && hq.ValueKind == JsonValueKind.False) return;
        if (!snap.TryGetProperty("percent_remaining", out var pr) || pr.ValueKind != JsonValueKind.Number) return;

        double rem = pr.GetDouble();
        if (!double.IsFinite(rem)) return;
        double used = Math.Round(Math.Clamp(100.0 - rem, 0.0, 100.0), 1);

        DateTimeOffset? resets = defaultReset;
        if (snap.TryGetProperty("quota_reset_at", out var qra) && qra.ValueKind == JsonValueKind.Number && qra.TryGetInt64(out long ts) && ts > 0)
            resets = DateTimeOffset.FromUnixTimeSeconds(ts);

        windows.Add(new QuotaWindow(key, label, used, resets));
    }

    private static string? NormalizePlan(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "free" => "Free",
        "individual" or "pro" => "Pro",
        "individual_pro" or "pro_plus" => "Pro+",
        "business" => "Business",
        "enterprise" => "Enterprise",
        _ => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim(),
    };

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? ParseIso(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto : null;
}

internal static class ExtraProviders
{
    // ---- Gemini CLI (~/.gemini/oauth_creds.json -> cloudcode-pa.googleapis.com) ----

    public static async Task<ProviderSnapshot> ReadGeminiAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "gemini", ProviderKind.Gemini, "Gemini CLI", null, "Local session",
            Array.Empty<QuotaWindow>(), null, null);

        string credsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "oauth_creds.json");
        if (!File.Exists(credsPath))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Gemini CLI not signed in");

        string? token = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(credsPath));
            token = GetString(doc.RootElement, "access_token");
        }
        catch (Exception) { }

        if (string.IsNullOrWhiteSpace(token))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Gemini CLI not signed in");

        var resp = await NativeHttp.SendAsync(
            "POST", "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota",
            bearerToken: token, bodyJson: "{}", timeoutMs: 15000, ct: ct).ConfigureAwait(false);

        if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Gemini timed out");
        if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "Session expired");
        if (!resp.IsSuccess) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Gemini HTTP {resp.StatusCode}");

        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            if (!doc.RootElement.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No Gemini quota buckets");

            var windows = new List<QuotaWindow>();
            foreach (var b in buckets.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object) continue;
                double? rem = GetDouble(b, "remainingFraction");
                if (rem is null) continue;
                string model = GetString(b, "modelId") ?? $"bucket_{windows.Count}";
                string label = FormatGeminiModel(model);
                double used = Math.Round(Math.Clamp((1.0 - rem.Value) * 100.0, 0.0, 100.0), 1);
                DateTimeOffset? resets = ParseIso(GetString(b, "resetTime"));
                if (!windows.Any(w => string.Equals(w.Label, label, StringComparison.OrdinalIgnoreCase)))
                    windows.Add(new QuotaWindow(model, label, used, resets));
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No active Gemini windows");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Gemini, baseSnap.Name, null, "Local session", windows, null, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Gemini response");
        }
    }

    private static string FormatGeminiModel(string model) => model.ToLowerInvariant() switch
    {
        var s when s.Contains("pro") => "Gemini Pro",
        var s when s.Contains("flash-lite") => "Gemini Flash Lite",
        var s when s.Contains("flash") => "Gemini Flash",
        _ => model,
    };

    // ---- Ollama (API key -> https://ollama.com/api/balance) ----

    public static async Task<ProviderSnapshot> ReadOllamaAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "ollama", ProviderKind.Ollama, "Ollama", null, "API key",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("ollama");
        if (string.IsNullOrWhiteSpace(key))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.ApiKeyMissing, "API key required");

        var resp = await NativeHttp.SendAsync("GET", "https://ollama.com/api/balance", bearerToken: key, timeoutMs: 15000, ct: ct).ConfigureAwait(false);
        if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Ollama timed out");
        if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
        if (!resp.IsSuccess) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Ollama HTTP {resp.StatusCode}");

        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            var root = doc.RootElement;
            JsonElement included = root.TryGetProperty("included", out var inc) && inc.ValueKind == JsonValueKind.Object ? inc : root;

            var windows = new List<QuotaWindow>();
            TryAddOllamaPercent(windows, included, "session", "5-hour");
            TryAddOllamaPercent(windows, included, "weekly", "Weekly");

            if (GetDouble(included, "balance_usd") is double bal &&
                GetDouble(included, "allowance_usd") is double allow && allow > 0)
            {
                double usedPct = Math.Round(Math.Clamp((allow - bal) / allow * 100.0, 0.0, 100.0), 1);
                windows.Add(new QuotaWindow("monthly", "Monthly", usedPct, ParseIso(GetString(included, "resets_at") ?? GetString(included, "until"))));
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No Ollama plan limits");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Ollama, baseSnap.Name, null, "API key", windows, null, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Ollama response");
        }
    }

    private static void TryAddOllamaPercent(List<QuotaWindow> windows, JsonElement parent, string prop, string label)
    {
        if (!parent.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Object) return;
        double? rem = GetDouble(el, "remaining_percent");
        if (rem is null) return;
        double used = Math.Round(Math.Clamp(100.0 - rem.Value, 0.0, 100.0), 1);
        windows.Add(new QuotaWindow(prop, label, used, ParseIso(GetString(el, "resets_at"))));
    }

    // ---- Amp (DPAPI API key or `amp usage` CLI; pure span parser, no Regex) ----

    public static async Task<ProviderSnapshot> ReadAmpAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "amp", ProviderKind.Amp, "Amp", null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("amp");
        if (!string.IsNullOrWhiteSpace(key))
        {
            var resp = await NativeHttp.SendAsync(
                "POST", "https://ampcode.com/api/internal?userDisplayBalanceInfo",
                bearerToken: key, bodyJson: "{\"method\":\"userDisplayBalanceInfo\",\"params\":{}}", timeoutMs: 15000, ct: ct).ConfigureAwait(false);
            if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Amp timed out");
            if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
            if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
            if (resp.IsSuccess)
            {
                string text = ExtractAmpDisplayText(resp.Body) ?? resp.Body;
                if (ParseAmpText(baseSnap, text, "API key", DateTimeOffset.UtcNow) is ProviderSnapshot ok)
                    return ok;
            }
        }

        string? exe = ProcessHelper.FindExecutable("amp.exe", "amp.cmd");
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.ApiKeyMissing, "Amp CLI or API key required");

        var run = await ProcessHelper.RunInteractiveAsync(
            exe, new[] { "usage" }, null, null, null, TimeSpan.FromSeconds(15), null, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return baseSnap;
        if (run.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Amp CLI timed out");

        if (ParseAmpText(baseSnap, run.StdOut, "CLI", DateTimeOffset.UtcNow) is ProviderSnapshot parsed)
            return parsed;

        var fk = ProcessHelper.ClassifyCliError(run.StdErr + "\n" + run.StdOut, out string msg);
        return baseSnap.WithFailureKeepingReading(fk, msg);
    }

    private static string? ExtractAmpDisplayText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object &&
                r.TryGetProperty("displayText", out var dt) && dt.ValueKind == JsonValueKind.String)
                return dt.GetString();
            if (doc.RootElement.TryGetProperty("displayText", out var dt2) && dt2.ValueKind == JsonValueKind.String)
                return dt2.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    private static ProviderSnapshot? ParseAmpText(ProviderSnapshot baseSnap, string text, string source, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var windows = new List<QuotaWindow>();
        string? plan = null;
        DateTimeOffset? periodEnd = null;

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            // period YYYY-MM-DD to YYYY-MM-DD
            int pIdx = line.IndexOf("period ", StringComparison.OrdinalIgnoreCase);
            if (pIdx >= 0)
            {
                int toIdx = line.IndexOf(" to ", pIdx, StringComparison.OrdinalIgnoreCase);
                if (toIdx > pIdx && toIdx + 14 <= line.Length &&
                    DateTimeOffset.TryParse(line.AsSpan(toIdx + 4, 10), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var pe))
                    periodEnd = pe;
            }

            // Amp <Plan> Tier: agent usage $<left> of $<limit> remaining
            int tierIdx = line.IndexOf(" Tier:", StringComparison.OrdinalIgnoreCase);
            if (tierIdx > 4 && line.StartsWith("Amp ", StringComparison.OrdinalIgnoreCase))
                plan = line[4..tierIdx].Trim();

            int agIdx = line.IndexOf("agent usage $", StringComparison.OrdinalIgnoreCase);
            if (agIdx >= 0 && TryReadTwoNumbers(line, agIdx + 13, " of $", out double left, out double limit) && limit > 0)
                windows.Add(new QuotaWindow("agent", "Agent Usage", Math.Round(Math.Clamp((limit - left) / limit * 100.0, 0, 100), 1), periodEnd));

            int orbIdx = line.IndexOf("orb usage ", StringComparison.OrdinalIgnoreCase);
            if (orbIdx >= 0 && TryReadTwoNumbers(line, orbIdx + 10, "h of ", out double oLeft, out double oLimit) && oLimit > 0)
                windows.Add(new QuotaWindow("orb", "Orb Hours", Math.Round(Math.Clamp((oLimit - oLeft) / oLimit * 100.0, 0, 100), 1), periodEnd));

            int freeIdx = line.IndexOf("Amp Free:", StringComparison.OrdinalIgnoreCase);
            if (freeIdx >= 0)
            {
                plan ??= "Free";
                int pctPos = line.IndexOf('%', freeIdx);
                if (pctPos > freeIdx && TryReadNumberBefore(line, pctPos, out double freeLeft))
                    windows.Add(new QuotaWindow("amp_free", "Amp Free", Math.Round(Math.Clamp(100.0 - freeLeft, 0, 100), 1), null));
            }
        }

        if (windows.Count == 0) return null;
        return new ProviderSnapshot(baseSnap.Key, ProviderKind.Amp, baseSnap.Name, plan, source, windows, null, now);
    }

    // ---- Kiro (`kiro-cli chat --no-interactive "/usage"`; ANSI-strip + scan, no Regex) ----

    public static async Task<ProviderSnapshot> ReadKiroAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "kiro", ProviderKind.Kiro, "Kiro", null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? exe = ProcessHelper.FindExecutable("kiro-cli.exe", "kiro.exe");
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "Kiro CLI not found");

        var run = await ProcessHelper.RunInteractiveAsync(
            exe, new[] { "chat", "--no-interactive", "/usage" }, null, null, null, TimeSpan.FromSeconds(18), null, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return baseSnap;
        if (run.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Kiro CLI timed out");

        string combined = StripAnsi(run.StdOut + "\n" + run.StdErr);
        double? usedPct = TryFindPercent(combined, "used") ?? TryFindPercent(combined, "consumed");
        if (usedPct is null)
        {
            double? leftPct = TryFindPercent(combined, "remaining") ?? TryFindPercent(combined, "left");
            if (leftPct is double l) usedPct = 100.0 - l;
        }

        if (usedPct is double u)
        {
            var windows = new List<QuotaWindow> { new("monthly", "Monthly", Math.Round(Math.Clamp(u, 0, 100), 1), null) };
            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Kiro, baseSnap.Name, null, "CLI", windows, null, DateTimeOffset.UtcNow);
        }

        var fk = ProcessHelper.ClassifyCliError(combined, out string msg);
        return baseSnap.WithFailureKeepingReading(fk, msg);
    }

    // ---- OpenRouter (API key -> /api/v1/key + /api/v1/credits) ----

    public static async Task<ProviderSnapshot> ReadOpenRouterAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "openrouter", ProviderKind.OpenRouter, "OpenRouter", null, "API key",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("openrouter");
        if (string.IsNullOrWhiteSpace(key))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.ApiKeyMissing, "API key required");

        var resp = await NativeHttp.SendAsync("GET", "https://openrouter.ai/api/v1/key", bearerToken: key, timeoutMs: 15000, ct: ct).ConfigureAwait(false);
        if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "OpenRouter timed out");
        if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
        if (!resp.IsSuccess) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"OpenRouter HTTP {resp.StatusCode}");

        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected OpenRouter response");

            bool isFree = data.TryGetProperty("is_free_tier", out var ft) && ft.ValueKind == JsonValueKind.True;
            string plan = isFree ? "Free" : "Pay-as-you-go";
            var windows = new List<QuotaWindow>();

            if (GetDouble(data, "limit") is double keyLimit && keyLimit > 0)
            {
                double? rem = GetDouble(data, "limit_remaining");
                double usedVal = rem is double r ? Math.Max(0, keyLimit - r) : (GetDouble(data, "usage") ?? 0);
                double usedPct = Math.Round(Math.Clamp(usedVal / keyLimit * 100.0, 0.0, 100.0), 1);
                windows.Add(new QuotaWindow("key_limit", "Key Limit", usedPct, null));
            }

            var cResp = await NativeHttp.SendAsync("GET", "https://openrouter.ai/api/v1/credits", bearerToken: key, timeoutMs: 10000, ct: ct).ConfigureAwait(false);
            if (cResp.IsSuccess)
            {
                try
                {
                    using var cDoc = JsonDocument.Parse(cResp.Body);
                    if (cDoc.RootElement.TryGetProperty("data", out var cData) &&
                        GetDouble(cData, "total_credits") is double total && total > 0 &&
                        GetDouble(cData, "total_usage") is double spent)
                    {
                        double usedPct = Math.Round(Math.Clamp(spent / total * 100.0, 0.0, 100.0), 1);
                        windows.Add(new QuotaWindow("credits", $"Credits (${Math.Max(0, total - spent):0.00} left)", usedPct, null));
                    }
                }
                catch (JsonException) { }
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No credit limit set on key");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.OpenRouter, baseSnap.Name, plan, "API key", windows, null, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected OpenRouter response");
        }
    }

    // ---- Z.ai (API key -> quota/limit + banked resets list & use) ----

    public static async Task<ProviderSnapshot> ReadZaiAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "zai", ProviderKind.Zai, "Z.ai", null, "API key",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("zai");
        if (string.IsNullOrWhiteSpace(key))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.ApiKeyMissing, "API key required");

        var resp = await NativeHttp.SendAsync("GET", "https://api.z.ai/api/monitor/usage/quota/limit", bearerToken: key, timeoutMs: 15000, ct: ct).ConfigureAwait(false);
        if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Z.ai timed out");
        if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
        if (!resp.IsSuccess) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Z.ai HTTP {resp.StatusCode}");

        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            var root = doc.RootElement;
            if (GetString(root, "msg") is string msg && msg.Contains("coding plan", StringComparison.OrdinalIgnoreCase))
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No active GLM Coding Plan");

            JsonElement container = root.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.Object ? dEl : root;
            if (!container.TryGetProperty("limits", out var limits) || limits.ValueKind != JsonValueKind.Array)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Z.ai response");

            var windows = new List<QuotaWindow>();
            foreach (var entry in limits.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                string type = GetString(entry, "type") ?? GetString(entry, "name") ?? "";
                DateTimeOffset? resets = GetDouble(entry, "nextResetTime") is double ms && ms > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;

                if (type is "TOKENS_LIMIT" or "CREDIT_LIMIT" && GetDouble(entry, "percentage") is double pct)
                {
                    int unit = entry.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.Number ? uEl.GetInt32() : 3;
                    string label = unit <= 3 ? "5-hour" : "Weekly";
                    string id = unit <= 3 ? "zai_session" : "zai_weekly";
                    windows.Add(new QuotaWindow(id, label, Math.Clamp(pct, 0, 100), resets));
                }
                else if (type == "TIME_LIMIT" && GetDouble(entry, "currentValue") is double used && GetDouble(entry, "usage") is double cap && cap > 0)
                {
                    windows.Add(new QuotaWindow("zai_web", "Web Searches", Math.Round(Math.Clamp(used / cap * 100.0, 0, 100), 1), resets));
                }
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No Z.ai quota windows");

            BankedResets? banked = await ReadZaiBankedResetsAsync(key, ct).ConfigureAwait(false);
            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Zai, baseSnap.Name, "GLM", "API key", windows, banked, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Z.ai response");
        }
    }

    private static async Task<BankedResets?> ReadZaiBankedResetsAsync(string key, CancellationToken ct)
    {
        try
        {
            var resp = await NativeHttp.SendAsync("GET", "https://api.z.ai/api/biz/customer-package-reset/list?targetType=PERSONAL",
                bearerToken: key, timeoutMs: 10000, ct: ct).ConfigureAwait(false);
            if (!resp.IsSuccess) return null;
            using var doc = JsonDocument.Parse(resp.Body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;

            int count = 0;
            DateTimeOffset? earliest = null;
            string? earliestToken = null;
            var now = DateTimeOffset.UtcNow;

            foreach (var (arrKey, resetType) in new[] { ("fiveHourResets", "FIVE_HOUR"), ("weekResets", "WEEK") })
            {
                if (!data.TryGetProperty(arrKey, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                foreach (var rec in arr.EnumerateArray())
                {
                    if (rec.ValueKind != JsonValueKind.Object) continue;
                    string? id = GetString(rec, "recordId") ?? GetString(rec, "id");
                    string grantType = GetString(rec, "grantType") ?? "";
                    DateTimeOffset? exp = ParseIso(GetString(rec, "expiresAt") ?? GetString(rec, "expireTime"));
                    if (exp is DateTimeOffset e && e <= now) continue;
                    count++;
                    if (!string.IsNullOrEmpty(id) && (earliest is null || (exp is DateTimeOffset e2 && e2 < earliest)))
                    {
                        earliest = exp ?? earliest;
                        earliestToken = $"{resetType}|{id}|{grantType}";
                    }
                }
            }
            return count > 0 ? new BankedResets(count, earliest, CanConsume: !string.IsNullOrEmpty(earliestToken), NextCreditId: earliestToken) : null;
        }
        catch (Exception) { return null; }
    }

    public static async Task<ResetConsumeResult> ConsumeZaiBankedResetAsync(string? packedToken, CancellationToken ct)
    {
        string? key = KeyStore.GetKey("zai");
        if (string.IsNullOrWhiteSpace(key)) return new ResetConsumeResult(false, "API key missing");
        if (string.IsNullOrWhiteSpace(packedToken)) return new ResetConsumeResult(false, "No reset credit available");

        var parts = packedToken.Split('|');
        if (parts.Length < 2) return new ResetConsumeResult(false, "Invalid reset credit");
        string resetType = parts[0], recordId = parts[1], grantType = parts.Length >= 3 ? parts[2] : "";

        using var ms = new MemoryStream();
        using (var jw = new Utf8JsonWriter(ms))
        {
            jw.WriteStartObject();
            jw.WriteString("resetType", resetType);
            jw.WriteString("recordId", recordId);
            jw.WriteString("grantType", grantType);
            jw.WriteEndObject();
        }
        string payload = Encoding.UTF8.GetString(ms.ToArray());

        var resp = await NativeHttp.SendAsync("POST", "https://api.z.ai/api/biz/customer-package-reset/use",
            bearerToken: key, bodyJson: payload, timeoutMs: 15000, ct: ct).ConfigureAwait(false);
        if (!resp.IsSuccess) return new ResetConsumeResult(false, $"Z.ai HTTP {resp.StatusCode}");
        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            bool ok = doc.RootElement.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            return ok ? new ResetConsumeResult(true, "Reset applied") : new ResetConsumeResult(false, "Reset declined");
        }
        catch (JsonException) { return new ResetConsumeResult(false, "Could not apply reset"); }
    }

    // ---- OpenCode (Go API key -> https://opencode.ai/zen/go/v1/usage) ----

    public static async Task<ProviderSnapshot> ReadOpenCodeAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "opencode", ProviderKind.OpenCode, "OpenCode", null, "API key",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("opencode");
        if (string.IsNullOrWhiteSpace(key))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.ApiKeyMissing, "Go API key required");

        var resp = await NativeHttp.SendAsync("GET", "https://opencode.ai/zen/go/v1/usage", bearerToken: key, timeoutMs: 15000, ct: ct).ConfigureAwait(false);
        if (resp.TimedOut) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "OpenCode timed out");
        if (resp.NetworkError) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        if (resp.StatusCode is 401 or 403) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
        if (!resp.IsSuccess) return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"OpenCode HTTP {resp.StatusCode}");

        try
        {
            using var doc = JsonDocument.Parse(resp.Body);
            var root = doc.RootElement;
            var windows = new List<QuotaWindow>();

            foreach (var (prop, label) in new[] { ("fiveHour", "5-hour"), ("session", "5-hour"), ("weekly", "Weekly"), ("monthly", "Monthly") })
            {
                if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Object) continue;
                double? pct = GetDouble(el, "usagePercent") ?? GetDouble(el, "usedPercent") ?? GetDouble(el, "percent");
                if (pct is null && GetDouble(el, "remainingPercent") is double rem) pct = 100.0 - rem;
                if (pct is null) continue;
                DateTimeOffset? resets = ParseIso(GetString(el, "resetsAt") ?? GetString(el, "resetAt"));
                if (!windows.Any(w => string.Equals(w.Label, label, StringComparison.OrdinalIgnoreCase)))
                    windows.Add(new QuotaWindow(prop, label, Math.Clamp(pct.Value, 0, 100), resets));
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No OpenCode usage windows");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.OpenCode, baseSnap.Name, "Go", "API key", windows, null, DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected OpenCode response");
        }
    }

    // ---- Lightweight non-Regex parsing helpers ----

    private static string StripAnsi(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\x1B' && i + 1 < s.Length && s[i + 1] == '[')
            {
                i += 2;
                while (i < s.Length && !((s[i] >= 'A' && s[i] <= 'Z') || (s[i] >= 'a' && s[i] <= 'z'))) i++;
                continue;
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static double? TryFindPercent(string text, string keyword)
    {
        int idx = 0;
        while ((idx = text.IndexOf(keyword, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int back = idx - 1;
            while (back >= 0 && text[back] == ' ') back--;
            if (back >= 0 && text[back] == '%' && TryReadNumberBefore(text, back, out double val))
                return val;
            idx += keyword.Length;
        }
        return null;
    }

    private static bool TryReadNumberBefore(string s, int endExclusive, out double value)
    {
        int i = endExclusive - 1;
        while (i >= 0 && (char.IsDigit(s[i]) || s[i] is '.' or ',')) i--;
        return TryParseNum(s[(i + 1)..endExclusive], out value);
    }

    private static bool TryReadTwoNumbers(string s, int start, string separator, out double first, out double second)
    {
        first = second = 0;
        int sepIdx = s.IndexOf(separator, start, StringComparison.OrdinalIgnoreCase);
        if (sepIdx <= start) return false;
        if (!TryParseNum(s[start..sepIdx], out first)) return false;
        int p = sepIdx + separator.Length;
        int e = p;
        while (e < s.Length && (char.IsDigit(s[e]) || s[e] is '.' or ',')) e++;
        return e > p && TryParseNum(s[p..e], out second);
    }

    private static bool TryParseNum(string s, out double value) =>
        double.TryParse(s.Trim().Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? d : null;

    private static DateTimeOffset? ParseIso(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto : null;
}
