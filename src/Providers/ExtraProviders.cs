using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;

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

            string? plan = NormalizePlan(GetString(root, "copilot_plan"));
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

            return new ProviderSnapshot(
                baseSnap.Key,
                ProviderKind.Copilot,
                baseSnap.Name,
                plan,
                "gh CLI",
                windows,
                null,
                now);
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
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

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

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "Session expired");
            if (!resp.IsSuccessStatusCode)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Gemini HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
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
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Gemini timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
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

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://ollama.com/api/balance");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
            if (!resp.IsSuccessStatusCode)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Ollama HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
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
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Ollama timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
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

    // ---- Amp (DPAPI API key or `amp usage` CLI) ----

    public static async Task<ProviderSnapshot> ReadAmpAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "amp", ProviderKind.Amp, "Amp", null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? key = KeyStore.GetKey("amp");
        if (!string.IsNullOrWhiteSpace(key))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://ampcode.com/api/internal?userDisplayBalanceInfo");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                req.Content = new StringContent("{\"method\":\"userDisplayBalanceInfo\",\"params\":{}}", Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string text = ExtractAmpDisplayText(body) ?? body;
                    if (ParseAmpText(baseSnap, text, "API key", DateTimeOffset.UtcNow) is ProviderSnapshot ok)
                        return ok;
                }
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Amp timed out");
            }
            catch (HttpRequestException)
            {
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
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
        var periodMatch = Regex.Match(text, @"period\s+\d{4}-\d{2}-\d{2}\s+to\s+(\d{4}-\d{2}-\d{2})", RegexOptions.IgnoreCase);
        if (periodMatch.Success && DateTimeOffset.TryParse(periodMatch.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var pe))
            periodEnd = pe;

        var tierMatch = Regex.Match(text, @"Amp\s+([^\r\n]+?)\s+Tier:\s+agent usage\s+\$([0-9.,]+)\s+of\s+\$([0-9.,]+)\s+remaining", RegexOptions.IgnoreCase);
        if (tierMatch.Success &&
            TryParseNum(tierMatch.Groups[2].Value, out double left) &&
            TryParseNum(tierMatch.Groups[3].Value, out double limit) && limit > 0)
        {
            plan = tierMatch.Groups[1].Value.Trim();
            double usedPct = Math.Round(Math.Clamp((limit - left) / limit * 100.0, 0.0, 100.0), 1);
            windows.Add(new QuotaWindow("agent", "Agent Usage", usedPct, periodEnd));
        }

        var orbMatch = Regex.Match(text, @"orb usage\s+([0-9.,]+)h\s+of\s+([0-9.,]+)h", RegexOptions.IgnoreCase);
        if (orbMatch.Success &&
            TryParseNum(orbMatch.Groups[1].Value, out double orbLeft) &&
            TryParseNum(orbMatch.Groups[2].Value, out double orbLimit) && orbLimit > 0)
        {
            double usedPct = Math.Round(Math.Clamp((orbLimit - orbLeft) / orbLimit * 100.0, 0.0, 100.0), 1);
            windows.Add(new QuotaWindow("orb", "Orb Hours", usedPct, periodEnd));
        }

        var freePctMatch = Regex.Match(text, @"Amp Free:\s+([0-9.]+)%\s+remaining", RegexOptions.IgnoreCase);
        if (freePctMatch.Success && TryParseNum(freePctMatch.Groups[1].Value, out double freeLeft))
        {
            plan ??= "Free";
            windows.Add(new QuotaWindow("amp_free", "Amp Free", Math.Round(Math.Clamp(100.0 - freeLeft, 0.0, 100.0), 1), null));
        }

        if (windows.Count == 0) return null;
        return new ProviderSnapshot(baseSnap.Key, ProviderKind.Amp, baseSnap.Name, plan, source, windows, null, now);
    }

    // ---- Kiro (`kiro-cli chat --no-interactive "/usage"`) ----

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

        string combined = Regex.Replace(run.StdOut + "\n" + run.StdErr, @"\x1B\[[0-9;]*[A-Za-z]", "");
        var windows = new List<QuotaWindow>();

        var pctUsed = Regex.Match(combined, @"(\d+(?:\.\d+)?)%\s*(?:used|consumed)", RegexOptions.IgnoreCase);
        var pctLeft = Regex.Match(combined, @"(\d+(?:\.\d+)?)%\s*(?:remaining|left)", RegexOptions.IgnoreCase);
        var frac = Regex.Match(combined, @"(\d+(?:\.\d+)?)\s*/\s*(\d+(?:\.\d+)?)\s*(?:credits|vibe|requests)", RegexOptions.IgnoreCase);

        if (pctUsed.Success && TryParseNum(pctUsed.Groups[1].Value, out double u))
            windows.Add(new QuotaWindow("monthly", "Monthly", Math.Clamp(u, 0, 100), null));
        else if (pctLeft.Success && TryParseNum(pctLeft.Groups[1].Value, out double l))
            windows.Add(new QuotaWindow("monthly", "Monthly", Math.Clamp(100.0 - l, 0, 100), null));
        else if (frac.Success && TryParseNum(frac.Groups[1].Value, out double usedVal) && TryParseNum(frac.Groups[2].Value, out double capVal) && capVal > 0)
            windows.Add(new QuotaWindow("monthly", "Monthly", Math.Round(Math.Clamp(usedVal / capVal * 100.0, 0, 100), 1), null));

        if (windows.Count > 0)
            return new ProviderSnapshot(baseSnap.Key, ProviderKind.Kiro, baseSnap.Name, null, "CLI", windows, null, DateTimeOffset.UtcNow);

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

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/key");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
            if (!resp.IsSuccessStatusCode)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"OpenRouter HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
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

            // Try /api/v1/credits for account credit pool (works on Management keys and standard keys with credit visibility).
            try
            {
                using var cReq = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/credits");
                cReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var cResp = await Http.SendAsync(cReq, ct).ConfigureAwait(false);
                if (cResp.IsSuccessStatusCode)
                {
                    string cBody = await cResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var cDoc = JsonDocument.Parse(cBody);
                    if (cDoc.RootElement.TryGetProperty("data", out var cData) &&
                        GetDouble(cData, "total_credits") is double total && total > 0 &&
                        GetDouble(cData, "total_usage") is double spent)
                    {
                        double usedPct = Math.Round(Math.Clamp(spent / total * 100.0, 0.0, 100.0), 1);
                        windows.Add(new QuotaWindow("credits", $"Credits (${Math.Max(0, total - spent):0.00} left)", usedPct, null));
                    }
                }
            }
            catch (Exception) { }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "No credit limit set on key");

            return new ProviderSnapshot(baseSnap.Key, ProviderKind.OpenRouter, baseSnap.Name, plan, "API key", windows, null, DateTimeOffset.UtcNow);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "OpenRouter timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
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

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.z.ai/api/monitor/usage/quota/limit");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
            if (!resp.IsSuccessStatusCode)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"Z.ai HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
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
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Z.ai timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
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
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.z.ai/api/biz/customer-package-reset/list?targetType=PERSONAL");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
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

        try
        {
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
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.z.ai/api/biz/customer-package-reset/use");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new ResetConsumeResult(false, $"Z.ai HTTP {(int)resp.StatusCode}");
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            bool ok = doc.RootElement.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            return ok ? new ResetConsumeResult(true, "Reset applied") : new ResetConsumeResult(false, "Reset declined");
        }
        catch (Exception) { return new ResetConsumeResult(false, "Could not apply reset"); }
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

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://opencode.ai/zen/go/v1/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "API key rejected");
            if (!resp.IsSuccessStatusCode)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, $"OpenCode HTTP {(int)resp.StatusCode}");

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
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
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "OpenCode timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected OpenCode response");
        }
    }

    private static bool TryParseNum(string s, out double value) =>
        double.TryParse(s.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? d : null;

    private static DateTimeOffset? ParseIso(string? s) =>
        !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto : null;
}
