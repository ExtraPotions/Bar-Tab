using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BarTab;

internal sealed record T3ReadResult(bool Available, string? Error, List<ProviderSnapshot> Snapshots);

// Optional reader for the local T3 Code server (same read-only RPC as t3-quota) using native WinHTTP.
// Reads ~/.t3/userdata/server-runtime.json and ~/.t3-quota/token strictly in memory;
// never logs or writes the token anywhere.
internal static class T3CodeProvider
{
    public static bool IsConfigured() =>
        File.Exists(RuntimeJsonPath()) && File.Exists(TokenFilePath());

    private static string RuntimeJsonPath()
    {
        string t3Home = Environment.GetEnvironmentVariable("T3CODE_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        return Path.Combine(t3Home, "userdata", "server-runtime.json");
    }

    private static string TokenFilePath()
    {
        return Environment.GetEnvironmentVariable("T3_QUOTA_TOKEN_FILE")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3-quota", "token");
    }

    public static async Task<T3ReadResult> ReadAsync(bool forceRefresh, CancellationToken ct, int answerMs = 25_000)
    {
        int port;
        try
        {
            string rtPath = RuntimeJsonPath();
            if (!File.Exists(rtPath))
                return new T3ReadResult(false, "T3 Code not running", new());
            using var rtDoc = JsonDocument.Parse(File.ReadAllText(rtPath));
            if (!rtDoc.RootElement.TryGetProperty("port", out var pEl) || !pEl.TryGetInt32(out port) || port <= 0)
                return new T3ReadResult(false, "T3 Code port unavailable", new());
        }
        catch (Exception)
        {
            return new T3ReadResult(false, "T3 Code not running", new());
        }

        string? token = ReadTokenInMemory();
        if (string.IsNullOrWhiteSpace(token))
            return new T3ReadResult(false, "T3 quota token missing", new());

        var ticketResp = await NativeHttp.SendAsync(
            "POST", $"http://127.0.0.1:{port}/api/auth/websocket-ticket",
            bearerToken: token, bodyJson: null, timeoutMs: 15000, ct: ct).ConfigureAwait(false);

        if (ticketResp.TimedOut) return new T3ReadResult(false, "T3 Code timed out", new());
        if (ticketResp.NetworkError) return new T3ReadResult(false, "T3 Code unreachable", new());
        if (ticketResp.StatusCode is 401 or 403)
            return new T3ReadResult(false, "T3 token expired or revoked", new());
        if (!ticketResp.IsSuccess)
            return new T3ReadResult(false, $"T3 server error ({ticketResp.StatusCode})", new());

        string ticket;
        try
        {
            using var tDoc = JsonDocument.Parse(ticketResp.Body);
            ticket = tDoc.RootElement.TryGetProperty("ticket", out var tk) ? tk.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(ticket))
                return new T3ReadResult(false, "T3 ticket missing", new());
        }
        catch (JsonException)
        {
            return new T3ReadResult(false, "T3 ticket invalid", new());
        }

        return await Task.Run(() => RunRpcSession(port, ticket, forceRefresh, answerMs, ct), ct).ConfigureAwait(false);
    }

    private static T3ReadResult RunRpcSession(int port, string ticket, bool forceRefresh, int answerMs, CancellationToken ct)
    {
        string pathAndQuery = $"/ws?orchestrationProtocol=2&wsTicket={Uri.EscapeDataString(ticket)}";
        using var ws = NativeHttp.NativeWebSocket.Connect("127.0.0.1", port, pathAndQuery, secure: false, timeoutMs: 25000);
        if (ws is null)
            return new T3ReadResult(false, "T3 Code connection failed", new());

        // Windows' own timeout doesn't cover an open WebSocket, so a T3 Code that hangs would be waited for forever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(answerMs);
        using var reg = limit.Token.Register(() => { try { ws.Close(); } catch { } });
        try
        {
            int nextId = 1;
            if (forceRefresh)
                RpcCall(ws, nextId++, "server.refreshProviders", "{}");

            using var configDoc = RpcCall(ws, nextId++, "server.getConfig", "{}");
            if (configDoc is null)
                return new T3ReadResult(false, limit.IsCancellationRequested ? "T3 Code timed out" : "T3 config unavailable", new());

            var snapshots = ParseConfig(configDoc.RootElement, DateTimeOffset.UtcNow);
            return new T3ReadResult(true, null, snapshots);
        }
        catch (Exception)
        {
            return new T3ReadResult(false, "T3 Code connection failed", new());
        }
    }

    private static JsonDocument? RpcCall(NativeHttp.NativeWebSocket ws, int id, string tag, string payloadJson)
    {
        string idStr = id.ToString(CultureInfo.InvariantCulture);
        string frame = $"{{\"_tag\":\"Request\",\"id\":\"{idStr}\",\"tag\":\"{tag}\",\"payload\":{payloadJson},\"headers\":[]}}";
        if (!ws.SendText(frame)) return null;

        while (true)
        {
            string? msg = ws.ReceiveText();
            if (msg is null) return null;
            using var doc = JsonDocument.Parse(msg);
            var root = doc.RootElement;
            IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().ToArray()
                : new[] { root };

            foreach (var item in items)
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? frameTag = GetString(item, "_tag");
                if (frameTag == "Ping")
                {
                    ws.SendText("{\"_tag\":\"Pong\"}");
                    continue;
                }
                if (frameTag != "Exit") continue;
                string? reqId = item.TryGetProperty("requestId", out var rid)
                    ? (rid.ValueKind == JsonValueKind.String ? rid.GetString() : rid.GetRawText())
                    : null;
                if (reqId != idStr) continue;

                if (item.TryGetProperty("exit", out var exitEl) &&
                    GetString(exitEl, "_tag") == "Success" &&
                    exitEl.TryGetProperty("value", out var valEl))
                {
                    return JsonDocument.Parse(valEl.GetRawText());
                }
                return null;
            }
        }
    }

    private static string? ReadTokenInMemory()
    {
        try
        {
            string path = TokenFilePath();
            if (!File.Exists(path)) return null;
            byte[] raw = File.ReadAllBytes(path);
            bool utf16 = raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE;
            string text = (utf16 ? Encoding.Unicode.GetString(raw) : Encoding.UTF8.GetString(raw))
                .TrimStart('\uFEFF').Trim();
            NativeCrypto.ZeroMemory(raw);
            if (string.IsNullOrEmpty(text) || text.Any(char.IsWhiteSpace)) return null;
            return text;
        }
        catch (Exception) { return null; }
    }

    // An account without figures (its last check failed, or T3 Code hasn't checked it since starting) is returned
    // without a reading, so it isn't mistaken for one that is switched off or gone.
    internal static List<ProviderSnapshot> ParseConfig(JsonElement config, DateTimeOffset now)
    {
        var result = new List<ProviderSnapshot>();
        if (!config.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var p in providers.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            string rawProvider = GetString(p, "driver") ?? GetString(p, "provider") ?? "";
            string instanceId = GetString(p, "instanceId") ?? rawProvider;
            string name = GetString(p, "displayName") ?? GetString(p, "name") ?? rawProvider;

            if (!TryMapKind(rawProvider, name, out var kind)) continue;
            if (p.TryGetProperty("enabled", out var enabledEl) && enabledEl.ValueKind == JsonValueKind.False) continue;

            string key = MapCanonicalKey(kind, instanceId);
            bool hasAuth = p.TryGetProperty("auth", out var authEl) && authEl.ValueKind == JsonValueKind.Object;
            bool hasLimits = p.TryGetProperty("usageLimits", out var ul) && ul.ValueKind == JsonValueKind.Object;
            JsonElement unavailEl = default;
            bool hasUnavailable = hasLimits && ul.TryGetProperty("unavailable", out unavailEl) && unavailEl.ValueKind == JsonValueKind.Object;
            string? unavailReason = hasUnavailable ? GetString(unavailEl, "reason") : null;
            if (string.Equals(unavailReason, "unsupported", StringComparison.OrdinalIgnoreCase)) continue;

            var windows = new List<QuotaWindow>();
            if (hasLimits && ul.TryGetProperty("windows", out var winArr) && winArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in winArr.EnumerateArray())
                {
                    if (w.ValueKind != JsonValueKind.Object) continue;
                    double? used = GetDouble(w, "usedPercent");
                    if (used is null && GetDouble(w, "percentLeft") is double left)
                        used = 100.0 - left;
                    if (used is null) continue;
                    string id = GetString(w, "id") ?? GetString(w, "bucket") ?? $"w_{windows.Count}";
                    string label = GetString(w, "label") ?? id;
                    DateTimeOffset? resets = ParseIso(GetString(w, "resetsAt"));
                    windows.Add(new QuotaWindow(id, label, used.Value, resets));
                }
            }

            if (windows.Count == 0)
            {
                bool signedOut = hasAuth && GetString(authEl, "status") == "unauthenticated";
                result.Add(new ProviderSnapshot(key, kind, name, null, "T3 Code", windows, null, null,
                    FailureKind: signedOut ? ProviderFailureKind.NotSignedIn : ProviderFailureKind.Error,
                    FailureMessage: signedOut ? "Not signed in" : "No figures from T3 Code"));
                continue;
            }

            DateTimeOffset? checkedAt = ParseIso(GetString(ul, "checkedAt")) ?? now;
            string? authType = hasAuth ? GetString(authEl, "type") : null;
            string? plan = NormalizeT3Plan(authType ?? GetString(ul, "plan") ?? GetString(ul, "planType"), kind);

            BankedResets? banked = null;
            if (ul.TryGetProperty("resetCredits", out var rc) && rc.ValueKind == JsonValueKind.Object)
            {
                int count = rc.TryGetProperty("availableCount", out var ac) && ac.ValueKind == JsonValueKind.Number
                    ? ac.GetInt32() : 0;
                if (count > 0)
                {
                    bool canConsume = kind == ProviderKind.Codex && CodexProvider.FindExecutable() is not null;
                    banked = new BankedResets(count, ParseIso(GetString(rc, "nextExpiresAt")), CanConsume: canConsume);
                }
            }

            bool stale = hasUnavailable || (checkedAt is DateTimeOffset ct0 && (now - ct0) > TimeSpan.FromMinutes(10));
            string? errMsg = hasUnavailable ? (GetString(unavailEl, "message") ?? unavailReason) : null;
            result.Add(new ProviderSnapshot(
                key,
                kind,
                name,
                plan,
                "T3 Code",
                windows,
                banked,
                checkedAt,
                FailureKind: hasUnavailable ? ProviderFailureKind.Error : ProviderFailureKind.None,
                FailureMessage: errMsg,
                IsStale: stale));
        }

        return result;
    }

    private static bool TryMapKind(string rawProvider, string name, out ProviderKind kind)
    {
        switch (rawProvider.ToLowerInvariant())
        {
            case "claudeagent":
            case "claude":
                kind = ProviderKind.Claude;
                return true;
            case "codex":
                kind = ProviderKind.Codex;
                return true;
            case "cursor":
                kind = name.Contains("grok", StringComparison.OrdinalIgnoreCase)
                    ? ProviderKind.GrokBuild
                    : ProviderKind.Cursor;
                return true;
            case "antigravity":
                kind = ProviderKind.Antigravity;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private static string MapCanonicalKey(ProviderKind kind, string instanceId)
    {
        if (kind == ProviderKind.Claude && string.Equals(instanceId, "claudeAgent", StringComparison.OrdinalIgnoreCase))
            return "claude";
        if (kind == ProviderKind.Codex && string.Equals(instanceId, "codex", StringComparison.OrdinalIgnoreCase))
            return "codex";
        if (kind == ProviderKind.Codex)
            return $"codex:{instanceId.ToLowerInvariant().Replace("codex_", "")}";
        if (kind == ProviderKind.GrokBuild)
            return "grokbuild";
        if (kind == ProviderKind.Cursor)
            return "cursor";
        if (kind == ProviderKind.Antigravity)
            return "antigravity";
        return instanceId.ToLowerInvariant();
    }

    private static string? NormalizeT3Plan(string? raw, ProviderKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s is "oauth-personal" or "browser" or "chatgpt") return null;
        if (kind == ProviderKind.Claude && s.StartsWith("Claude ", StringComparison.OrdinalIgnoreCase))
            return s["Claude ".Length..].Trim();
        return s;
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
