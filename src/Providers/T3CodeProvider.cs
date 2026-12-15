using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BarTab;

internal sealed record T3ReadResult(bool Available, string? Error, List<ProviderSnapshot> Snapshots);

// Optional reader for the local T3 Code server (same read-only RPC as t3-quota).
// Reads ~/.t3/userdata/server-runtime.json and ~/.t3-quota/token strictly in memory;
// never logs or writes the token anywhere.
internal static class T3CodeProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static bool IsConfigured()
    {
        return File.Exists(RuntimeJsonPath()) && File.Exists(TokenFilePath());
    }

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

    public static async Task<T3ReadResult> ReadAsync(bool forceRefresh, CancellationToken ct)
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

        string origin = $"http://127.0.0.1:{port}";
        string ticket;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{origin}/api/auth/websocket-ticket");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new T3ReadResult(false, "T3 token expired or revoked", new());
            if (!resp.IsSuccessStatusCode)
                return new T3ReadResult(false, $"T3 server error ({(int)resp.StatusCode})", new());
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var tDoc = JsonDocument.Parse(body);
            ticket = tDoc.RootElement.TryGetProperty("ticket", out var tk) ? tk.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(ticket))
                return new T3ReadResult(false, "T3 ticket missing", new());
        }
        catch (Exception)
        {
            return new T3ReadResult(false, "T3 Code unreachable", new());
        }

        try
        {
            using var ws = new ClientWebSocket();
            var wsUri = new Uri($"ws://127.0.0.1:{port}/ws?orchestrationProtocol=2&wsTicket={Uri.EscapeDataString(ticket)}");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            await ws.ConnectAsync(wsUri, timeoutCts.Token).ConfigureAwait(false);

            int nextId = 1;
            if (forceRefresh)
                await RpcCallAsync(ws, nextId++, "server.refreshProviders", "{}", timeoutCts.Token).ConfigureAwait(false);

            using var configDoc = await RpcCallAsync(ws, nextId++, "server.getConfig", "{}", timeoutCts.Token).ConfigureAwait(false);
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }

            if (configDoc is null)
                return new T3ReadResult(false, "T3 config unavailable", new());

            var snapshots = ParseConfig(configDoc.RootElement, DateTimeOffset.UtcNow);
            return new T3ReadResult(true, null, snapshots);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new T3ReadResult(false, "T3 Code timed out", new());
        }
        catch (Exception)
        {
            return new T3ReadResult(false, "T3 Code connection failed", new());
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
            if (string.IsNullOrEmpty(text) || text.Any(char.IsWhiteSpace)) return null;
            return text;
        }
        catch (Exception) { return null; }
    }

    private static async Task<JsonDocument?> RpcCallAsync(ClientWebSocket ws, int id, string tag, string payloadJson, CancellationToken ct)
    {
        string idStr = id.ToString(CultureInfo.InvariantCulture);
        string frame = $"{{\"_tag\":\"Request\",\"id\":\"{idStr}\",\"tag\":\"{tag}\",\"payload\":{payloadJson},\"headers\":[]}}";
        byte[] sendBuf = Encoding.UTF8.GetBytes(frame);
        await ws.SendAsync(sendBuf, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        var recvBuf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(recvBuf, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(recvBuf, 0, r.Count);
            } while (!r.EndOfMessage);

            string msg = Encoding.UTF8.GetString(ms.ToArray());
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
                    byte[] pong = Encoding.UTF8.GetBytes("{\"_tag\":\"Pong\"}");
                    await ws.SendAsync(pong, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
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
        return null;
    }

    private static List<ProviderSnapshot> ParseConfig(JsonElement config, DateTimeOffset now)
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
            if (!p.TryGetProperty("usageLimits", out var ul) || ul.ValueKind != JsonValueKind.Object) continue;

            bool hasUnavailable = ul.TryGetProperty("unavailable", out var unavailEl) && unavailEl.ValueKind == JsonValueKind.Object;
            string? unavailReason = hasUnavailable ? GetString(unavailEl, "reason") : null;
            if (string.Equals(unavailReason, "unsupported", StringComparison.OrdinalIgnoreCase)) continue;

            DateTimeOffset? checkedAt = ParseIso(GetString(ul, "checkedAt")) ?? now;
            string? authType = p.TryGetProperty("auth", out var authEl) && authEl.ValueKind == JsonValueKind.Object
                ? GetString(authEl, "type")
                : null;
            string? plan = NormalizeT3Plan(authType ?? GetString(ul, "plan") ?? GetString(ul, "planType"), kind);

            var windows = new List<QuotaWindow>();
            if (ul.TryGetProperty("windows", out var winArr) && winArr.ValueKind == JsonValueKind.Array)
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

            if (windows.Count == 0) continue;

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

            string key = MapCanonicalKey(kind, instanceId);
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
