using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BarTab;

// Read-only Windows reader for Cursor's local SQLite state + api2.cursor.sh Connect endpoints.
// Tokens are decrypted strictly in memory, wiped immediately after use, and never logged or written.
internal static class CursorProvider
{
    private const string EncryptedPrefix = "cursor-safe-storage:v1:";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static string DatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Cursor", "User", "globalStorage", "state.vscdb");

    public static string LocalStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Cursor", "Local State");

    public static async Task<ProviderSnapshot> ReadAsync(ProviderSnapshot? previous, CancellationToken ct)
    {
        var baseSnap = previous ?? new ProviderSnapshot(
            "cursor", ProviderKind.Cursor, "Cursor", null, "Local session",
            Array.Empty<QuotaWindow>(), null, null);

        string dbPath = DatabasePath;
        if (!File.Exists(dbPath))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.CliNotFound, "Cursor not installed");

        var (rawToken, storedPlan, dbErr) = ReadStoredSession(dbPath);
        if (dbErr is not null)
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Error, dbErr);
        if (string.IsNullOrWhiteSpace(rawToken))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Not signed in");

        string? token = ResolveToken(rawToken);
        if (string.IsNullOrWhiteSpace(token))
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "Session unreadable");

        try
        {
            var (usageOk, usageStatus, usageBody) = await PostConnectAsync(
                "https://api2.cursor.sh/aiserver.v1.DashboardService/GetCurrentPeriodUsage", token, ct).ConfigureAwait(false);

            if (usageStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.SessionExpired, "Session expired");
            if (!usageOk || string.IsNullOrEmpty(usageBody))
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Could not reach Cursor");

            var (planOk, _, planBody) = await PostConnectAsync(
                "https://api2.cursor.sh/aiserver.v1.DashboardService/GetPlanInfo", token, ct).ConfigureAwait(false);

            return ParseResponses(baseSnap, usageBody, planOk ? planBody : null, storedPlan, DateTimeOffset.UtcNow);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Timeout, "Cursor timed out");
        }
        catch (HttpRequestException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
        }
    }

    private static async Task<(bool Ok, HttpStatusCode Status, string? Body)> PostConnectAsync(string url, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Connect-Protocol-Version", "1");
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (resp.IsSuccessStatusCode, resp.StatusCode, body);
    }

    internal static ProviderSnapshot ParseResponses(
        ProviderSnapshot baseSnap,
        string usageJson,
        string? planJson,
        string? storedPlan,
        DateTimeOffset now)
    {
        try
        {
            using var uDoc = JsonDocument.Parse(usageJson);
            var uRoot = uDoc.RootElement;
            if (!uRoot.TryGetProperty("planUsage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Cursor response");

            bool isWeeklyMerged = false;
            DateTimeOffset? weeklyReset = null;
            string? planName = NormalizePlan(storedPlan);

            if (!string.IsNullOrWhiteSpace(planJson))
            {
                using var pDoc = JsonDocument.Parse(planJson);
                var pRoot = pDoc.RootElement;
                bool isMerged = pRoot.TryGetProperty("isMerged", out var im) && im.ValueKind == JsonValueKind.True;
                if (pRoot.TryGetProperty("planInfo", out var info) && info.ValueKind == JsonValueKind.Object)
                {
                    if (info.TryGetProperty("planName", out var pn) && pn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pn.GetString()))
                        planName = NormalizePlan(pn.GetString());
                    string? period = info.TryGetProperty("includedUsagePeriod", out var ip) && ip.ValueKind == JsonValueKind.String ? ip.GetString() : null;
                    if (isMerged || string.Equals(period, "INCLUDED_USAGE_PERIOD_WEEKLY", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(period, "weekly", StringComparison.OrdinalIgnoreCase))
                    {
                        isWeeklyMerged = true;
                        weeklyReset = ParseMillis(info, "includedUsageResetsAt");
                    }
                }
            }

            var windows = new List<QuotaWindow>();
            if (isWeeklyMerged)
            {
                double? total = GetDouble(usage, "totalPercentUsed");
                if (total is not null)
                    windows.Add(new QuotaWindow("cursor_weekly", "Weekly", total.Value, weeklyReset));
            }
            else
            {
                DateTimeOffset? cycleEnd = ParseMillis(uRoot, "billingCycleEnd");
                double? auto = GetDouble(usage, "autoPercentUsed");
                double? api = GetDouble(usage, "apiPercentUsed");
                double? total = GetDouble(usage, "totalPercentUsed");
                if (auto is not null) windows.Add(new QuotaWindow("cursor_auto", "Cursor Models", auto.Value, cycleEnd));
                if (api is not null) windows.Add(new QuotaWindow("cursor_api", "API Models", api.Value, cycleEnd));
                else if (total is not null) windows.Add(new QuotaWindow("cursor_total", "Overall", total.Value, cycleEnd));
            }

            if (windows.Count == 0)
                return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "No Cursor usage windows");

            return new ProviderSnapshot(
                baseSnap.Key,
                ProviderKind.Cursor,
                baseSnap.Name,
                planName,
                "Local session",
                windows,
                null,
                now);
        }
        catch (JsonException)
        {
            return baseSnap.WithFailureKeepingReading(ProviderFailureKind.IncompatibleResponse, "Unexpected Cursor response");
        }
    }

    private static string? ResolveToken(string raw)
    {
        if (!raw.StartsWith("cursor-safe-storage:", StringComparison.Ordinal))
            return LooksLikeJwt(raw) ? raw : null;
        if (!raw.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
            return null;

        byte[] sealedBytes;
        try { sealedBytes = Convert.FromBase64String(raw[EncryptedPrefix.Length..]); }
        catch (FormatException) { return null; }

        try
        {
            // Electron Windows safeStorage uses Chromium os_crypt: either "v10" + 12B nonce + AES-256-GCM + 16B tag
            // keyed by DPAPI-protected Local State encrypted_key, or raw DPAPI blob.
            if (sealedBytes.Length > 3 + 12 + 16 &&
                sealedBytes[0] == (byte)'v' && sealedBytes[1] == (byte)'1' && sealedBytes[2] == (byte)'0')
            {
                byte[]? key = ReadChromiumMasterKey(LocalStatePath);
                if (key is null) return null;
                try
                {
                    ReadOnlySpan<byte> nonce = sealedBytes.AsSpan(3, 12);
                    int cipherLen = sealedBytes.Length - 3 - 12 - 16;
                    ReadOnlySpan<byte> cipher = sealedBytes.AsSpan(15, cipherLen);
                    ReadOnlySpan<byte> tag = sealedBytes.AsSpan(15 + cipherLen, 16);
                    byte[] plain = new byte[cipherLen];
                    try
                    {
                        using var aes = new AesGcm(key, 16);
                        aes.Decrypt(nonce, cipher, tag, plain);
                        string candidate = Encoding.UTF8.GetString(plain).Trim();
                        return LooksLikeJwt(candidate) ? candidate : null;
                    }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            else
            {
                byte[]? plain = DpapiUnprotect(sealedBytes);
                if (plain is null) return null;
                try
                {
                    string candidate = Encoding.UTF8.GetString(plain).Trim();
                    return LooksLikeJwt(candidate) ? candidate : null;
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(sealedBytes); }
    }

    private static byte[]? ReadChromiumMasterKey(string localStatePath)
    {
        if (!File.Exists(localStatePath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
            if (!doc.RootElement.TryGetProperty("os_crypt", out var oc) ||
                !oc.TryGetProperty("encrypted_key", out var ek) || ek.ValueKind != JsonValueKind.String)
                return null;

            byte[] raw = Convert.FromBase64String(ek.GetString()!);
            // Chromium prefixes DPAPI keys with ASCII "DPAPI".
            if (raw.Length <= 5 || Encoding.ASCII.GetString(raw, 0, 5) != "DPAPI") return null;
            return DpapiUnprotect(raw[5..]);
        }
        catch (Exception) { return null; }
    }

    private static bool LooksLikeJwt(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 3) return false;
        foreach (string p in parts)
        {
            if (p.Length == 0) return false;
            foreach (char c in p)
            {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '-' or '_';
                if (!ok) return false;
            }
        }
        return true;
    }

    private static (string? Token, string? Plan, string? Error) ReadStoredSession(string dbPath)
    {
        var live = ReadSqlite(dbPath, immutable: false);
        if (live.Error is not null && !File.Exists(dbPath + "-wal") && !File.Exists(dbPath + "-shm"))
            return ReadSqlite(dbPath, immutable: true);
        return live;
    }

    private static (string? Token, string? Plan, string? Error) ReadSqlite(string dbPath, bool immutable)
    {
        string escaped = dbPath.Replace('\\', '/');
        string uri = immutable ? $"file:{escaped}?mode=ro&immutable=1" : $"file:{escaped}?mode=ro";
        const int SQLITE_OPEN_READONLY = 0x00000001;
        const int SQLITE_OPEN_URI = 0x00000040;

        IntPtr db = IntPtr.Zero;
        try
        {
            int rc = sqlite3_open_v2(uri, out db, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI, IntPtr.Zero);
            if (rc != 0 || db == IntPtr.Zero) return (null, null, "Could not open Cursor session");
            sqlite3_busy_timeout(db, 2000);
            string? token = QueryItem(db, "cursorAuth/accessToken");
            if (string.IsNullOrWhiteSpace(token)) return (null, null, null);
            string? plan = QueryItem(db, "cursorAuth/stripeMembershipType");
            return (token, plan, null);
        }
        catch (DllNotFoundException)
        {
            return (null, null, "SQLite unavailable");
        }
        finally
        {
            if (db != IntPtr.Zero) sqlite3_close_v2(db);
        }
    }

    private static string? QueryItem(IntPtr db, string key)
    {
        IntPtr stmt = IntPtr.Zero;
        try
        {
            const string sql = "SELECT value FROM ItemTable WHERE key = ?";
            if (sqlite3_prepare_v2(db, sql, -1, out stmt, IntPtr.Zero) != 0 || stmt == IntPtr.Zero) return null;
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            if (sqlite3_bind_text(stmt, 1, keyBytes, keyBytes.Length, new IntPtr(-1)) != 0) return null;
            const int SQLITE_ROW = 100;
            if (sqlite3_step(stmt) != SQLITE_ROW) return null;
            IntPtr ptr = sqlite3_column_blob(stmt, 0);
            int len = sqlite3_column_bytes(stmt, 0);
            if (ptr == IntPtr.Zero || len <= 0) return null;
            byte[] data = new byte[len];
            Marshal.Copy(ptr, data, 0, len);
            return Encoding.UTF8.GetString(data).Trim();
        }
        finally
        {
            if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
        }
    }

    private static double? GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? d : null;

    private static DateTimeOffset? ParseMillis(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        long ms;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return null;
    }

    private static string? NormalizePlan(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "free" => "Free",
            "pro" => "Pro",
            "pro_plus" or "pro+" => "Pro+",
            "ultra" => "Ultra",
            "business" => "Business",
            "team" => "Team",
            "enterprise" => "Enterprise",
            _ => raw.Trim(),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? DpapiUnprotect(byte[] encrypted)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(encrypted.Length);
        try
        {
            Marshal.Copy(encrypted, 0, inPtr, encrypted.Length);
            var inBlob = new DATA_BLOB { cbData = encrypted.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                return null;
            try
            {
                if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero) return null;
                byte[] plain = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return plain;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int sqlite3_open_v2(string filename, out IntPtr ppDb, int flags, IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int sqlite3_prepare_v2(IntPtr db, string sql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] val, int nBytes, IntPtr destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr stmt);
}
