using System.IO;
using System.Text.Json;

namespace BarTab;

internal sealed record CodexProfile(string Key, string Name, string? CodexHome);

internal static class CodexProvider
{
    public static string? FindExecutable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return ProcessHelper.FindExecutable(
            "codex.exe",
            Path.Combine(local, "Programs", "OpenAI", "Codex", "bin", "codex.exe"));
    }

    // Discovers the default ~/.codex profile plus optional sibling ~/.codex-* profiles
    // that contain an auth.json (excluding backup/moved/api folders).
    public static List<CodexProfile> DiscoverProfiles(bool multiAccount)
    {
        var profiles = new List<CodexProfile> { new("codex", "Codex", null) };
        if (!multiAccount) return profiles;

        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string dir in Directory.GetDirectories(home, ".codex-*"))
            {
                string folderName = Path.GetFileName(dir);
                if (folderName.Contains("backup", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Contains("moved", StringComparison.OrdinalIgnoreCase) ||
                    folderName.EndsWith("-api", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!File.Exists(Path.Combine(dir, "auth.json")))
                    continue;

                string suffix = folderName[".codex-".Length..];
                string pretty = FormatProfileSuffix(suffix);
                profiles.Add(new CodexProfile($"codex:{suffix.ToLowerInvariant()}", $"Codex ({pretty})", dir));
            }
        }
        catch (Exception) { }

        return profiles;
    }

    private static string FormatProfileSuffix(string suffix)
    {
        if (string.Equals(suffix, "acct2", StringComparison.OrdinalIgnoreCase)) return "2";
        if (string.Equals(suffix, "plus", StringComparison.OrdinalIgnoreCase)) return "Plus";
        if (string.Equals(suffix, "pro", StringComparison.OrdinalIgnoreCase)) return "Pro";
        return suffix;
    }

    public static async Task<ProviderSnapshot> ReadAsync(CodexProfile profile, ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            profile.Key, ProviderKind.Codex, profile.Name, null, "CLI",
            Array.Empty<QuotaWindow>(), null, null);

        string? exe = FindExecutable();
        if (exe is null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "Codex CLI not found");

        string[] stdin =
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"bartab\",\"title\":\"Bar Tab\",\"version\":\"1.0.0\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/read\",\"params\":{\"refreshToken\":false}}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"account/rateLimits/read\",\"params\":{}}",
        };
        Dictionary<string, string>? env = profile.CodexHome is not null
            ? new Dictionary<string, string> { ["CODEX_HOME"] = profile.CodexHome }
            : null;

        var result = await ProcessHelper.RunInteractiveAsync(
            exe,
            new[] { "app-server" },
            stdin,
            stopWhenOutput: HasCompletedResponses,
            stopWhenError: null,
            timeout: TimeSpan.FromSeconds(15),
            extraEnv: env,
            ct: ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested) return baseSnap;
        if (result.TimedOut)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Codex CLI timed out");

        return ParseOutput(baseSnap, result.StdOut, result.StdErr, DateTimeOffset.UtcNow);
    }

    private static bool HasCompletedResponses(string stdout)
    {
        bool got2 = false, got3 = false;
        foreach (string rawLine in stdout.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("method", out _)) continue;
                if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) continue;
                int id = idEl.GetInt32();
                if (id == 1 && root.TryGetProperty("error", out _)) return true;
                if (id == 2) got2 = true;
                if (id == 3) got3 = true;
            }
            catch (JsonException) { }
        }
        return got2 && got3;
    }

    internal static ProviderSnapshot ParseOutput(ProviderSnapshot baseSnap, string stdout, string stderr, DateTimeOffset now)
    {
        JsonElement? initMsg = null;
        JsonElement? accountMsg = null;
        JsonElement? rateMsg = null;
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
                    if (root.TryGetProperty("method", out _)) continue;
                    if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) continue;
                    int id = idEl.GetInt32();
                    if (id == 1 && initMsg is null) initMsg = root;
                    else if (id == 2 && accountMsg is null) accountMsg = root;
                    else if (id == 3 && rateMsg is null) rateMsg = root;
                }
                catch (JsonException) { }
            }

            if (accountMsg is JsonElement acc && acc.TryGetProperty("result", out var accRes) && accRes.ValueKind == JsonValueKind.Object)
            {
                if (!accRes.TryGetProperty("account", out var details) || details.ValueKind != JsonValueKind.Object)
                    return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Not signed in");

                string? type = GetString(details, "type");
                if (!string.Equals(type, "chatgpt", StringComparison.OrdinalIgnoreCase))
                    return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "API key account");
            }

            if (rateMsg is not JsonElement rate)
            {
                if (initMsg is JsonElement init && init.TryGetProperty("error", out var err))
                {
                    var kind = ProcessHelper.ClassifyCliError(GetString(err, "message") ?? "", out string msg);
                    return baseSnap.WithFailureKeepingReading(kind, msg);
                }
                var fk = ProcessHelper.ClassifyCliError(stderr, out string em);
                return baseSnap.WithFailureKeepingReading(fk, em);
            }

            if (rate.TryGetProperty("error", out var rateErr) && rateErr.ValueKind == JsonValueKind.Object)
            {
                string errText = GetString(rateErr, "message") ?? "";
                if (errText.Contains("chatgpt authentication required", StringComparison.OrdinalIgnoreCase))
                    return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NoSubscriptionQuotas, "ChatGPT sign-in required");
                var kind = ProcessHelper.ClassifyCliError(errText, out string msg);
                return baseSnap.WithFailureKeepingReading(kind, msg);
            }

            if (!rate.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Codex response");

            string? plan = null;
            string mainId = "codex";
            var windows = new List<QuotaWindow>();

            if (res.TryGetProperty("rateLimits", out var main) && main.ValueKind == JsonValueKind.Object)
            {
                mainId = GetString(main, "limitId") ?? "codex";
                plan = NormalizePlan(GetString(main, "planType"));
                ExtractSnapshotWindows(windows, main, prefix: null);
            }

            if (res.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in byId.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (string.Equals(prop.Name, mainId, StringComparison.Ordinal)) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    string name = GetString(prop.Value, "limitName") ?? prop.Name;
                    ExtractSnapshotWindows(windows, prop.Value, prefix: name);
                }
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No usage windows returned");

            BankedResets? banked = ParseBankedResets(res);
            return new ProviderSnapshot(
                baseSnap.Key,
                ProviderKind.Codex,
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

    private static void ExtractSnapshotWindows(List<QuotaWindow> target, JsonElement snapshot, string? prefix)
    {
        var collected = new List<(int Mins, double Used, DateTimeOffset? Resets)>();
        foreach (string slot in new[] { "primary", "secondary" })
        {
            if (!snapshot.TryGetProperty(slot, out var win) || win.ValueKind != JsonValueKind.Object) continue;
            if (!win.TryGetProperty("windowDurationMins", out var minsEl) || minsEl.ValueKind != JsonValueKind.Number) continue;
            if (!win.TryGetProperty("usedPercent", out var pctEl) || pctEl.ValueKind != JsonValueKind.Number) continue;
            int mins = minsEl.GetInt32();
            double used = pctEl.GetDouble();
            DateTimeOffset? resets = null;
            if (win.TryGetProperty("resetsAt", out var rEl) && rEl.ValueKind == JsonValueKind.Number)
            {
                long ts = (long)rEl.GetDouble();
                if (ts > 0) resets = DateTimeOffset.FromUnixTimeSeconds(ts);
            }
            collected.Add((mins, used, resets));
        }

        // Order shortest window first (5-hour before weekly), deduplicating identical durations.
        foreach (var group in collected.GroupBy(c => c.Mins).OrderBy(g => g.Key))
        {
            var first = group.First();
            string periodLabel = group.Key switch
            {
                300 => "5-hour",
                10080 => "Weekly",
                var m when m % 1440 == 0 => $"{m / 1440}-day",
                var m when m % 60 == 0 => $"{m / 60}-hour",
                var m => $"{m}-min",
            };
            string label = string.IsNullOrWhiteSpace(prefix) ? periodLabel : $"{prefix} · {periodLabel}";
            string id = string.IsNullOrWhiteSpace(prefix) ? $"codex_{group.Key}" : $"{prefix}_{group.Key}";
            target.Add(new QuotaWindow(id, label, first.Used, first.Resets, IsUnused: first.Used <= 0 && first.Resets is null));
        }
    }

    private static BankedResets? ParseBankedResets(JsonElement res)
    {
        if (!res.TryGetProperty("rateLimitResetCredits", out var rc) || rc.ValueKind != JsonValueKind.Object)
            return null;
        if (!rc.TryGetProperty("availableCount", out var cntEl) || cntEl.ValueKind != JsonValueKind.Number)
            return null;
        int count = cntEl.GetInt32();
        if (count <= 0) return null;

        DateTimeOffset? earliest = null;
        string? earliestId = null;
        if (rc.TryGetProperty("credits", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (GetString(item, "status") != "available") continue;
                string? id = GetString(item, "id");
                if (item.TryGetProperty("expiresAt", out var expEl) && expEl.ValueKind == JsonValueKind.Number)
                {
                    var dto = DateTimeOffset.FromUnixTimeSeconds(expEl.GetInt64());
                    if (earliest is null || dto < earliest)
                    {
                        earliest = dto;
                        earliestId = id;
                    }
                }
                else if (earliestId is null && !string.IsNullOrEmpty(id))
                {
                    earliestId = id;
                }
            }
        }
        return new BankedResets(count, earliest, CanConsume: true, NextCreditId: earliestId);
    }

    public static string? ResolveCodexHomeForKey(string providerKey)
    {
        if (string.Equals(providerKey, "codex", StringComparison.OrdinalIgnoreCase))
            return null; // default ~/.codex
        var profiles = DiscoverProfiles(true);
        var exact = profiles.FirstOrDefault(p => string.Equals(p.Key, providerKey, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.CodexHome;
        // T3 Code names accounts itself, so its key may match no folder here: fall back to the first secondary profile.
        return profiles.Skip(1).FirstOrDefault()?.CodexHome;
    }

    public static async Task<ResetConsumeResult> ConsumeBankedResetAsync(string? codexHome, string? creditId, CancellationToken ct)
    {
        string? exe = FindExecutable();
        if (exe is null) return new ResetConsumeResult(false, "Codex CLI not found");

        string idempotencyKey = Guid.NewGuid().ToString();
        string consumeParams;
        using (var ms = new MemoryStream())
        {
            using (var jw = new Utf8JsonWriter(ms))
            {
                jw.WriteStartObject();
                jw.WriteString("idempotencyKey", idempotencyKey);
                if (!string.IsNullOrWhiteSpace(creditId)) jw.WriteString("creditId", creditId);
                jw.WriteEndObject();
            }
            consumeParams = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        string[] stdin =
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"bartab\",\"title\":\"Bar Tab\",\"version\":\"1.0.0\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}",
            $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimitResetCredit/consume\",\"params\":{consumeParams}}}",
        };
        Dictionary<string, string>? env = codexHome is not null
            ? new Dictionary<string, string> { ["CODEX_HOME"] = codexHome }
            : null;

        var result = await ProcessHelper.RunInteractiveAsync(
            exe,
            new[] { "app-server" },
            stdin,
            stopWhenOutput: s => HasResponseId(s, 2) || HasInitError(s),
            stopWhenError: null,
            timeout: TimeSpan.FromSeconds(15),
            extraEnv: env,
            ct: ct).ConfigureAwait(false);

        if (result.TimedOut) return new ResetConsumeResult(false, "Codex CLI timed out");

        foreach (string rawLine in result.StdOut.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("method", out _)) continue;
                if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number || idEl.GetInt32() != 2)
                    continue;
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    return new ResetConsumeResult(false, GetString(err, "message") ?? "Reset failed");
                if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object)
                {
                    return GetString(res, "outcome") switch
                    {
                        "reset" => new ResetConsumeResult(true, "Reset applied"),
                        "alreadyRedeemed" => new ResetConsumeResult(true, "Already redeemed"),
                        "nothingToReset" => new ResetConsumeResult(false, "Nothing to reset"),
                        "noCredit" => new ResetConsumeResult(false, "No reset credit left"),
                        var other => new ResetConsumeResult(false, other ?? "Unexpected response"),
                    };
                }
            }
            catch (JsonException) { }
        }
        return new ResetConsumeResult(false, "Reset failed");
    }

    private static bool HasResponseId(string stdout, int targetId)
    {
        foreach (string rawLine in stdout.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("method", out _) &&
                    root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == targetId)
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    private static bool HasInitError(string stdout)
    {
        foreach (string rawLine in stdout.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("method", out _) &&
                    root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == 1 &&
                    root.TryGetProperty("error", out _))
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    private static string? NormalizePlan(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "free" => "Free",
        "go" => "Go",
        "plus" => "Plus",
        "pro" or "prolite" => "Pro",
        "team" => "Team",
        "business" => "Business",
        "enterprise" => "Enterprise",
        "edu" => "Edu",
        _ => null,
    };

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
