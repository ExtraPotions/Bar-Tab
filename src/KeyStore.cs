using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BarTab;

// Windows DPAPI-encrypted store for optional provider API keys (%APPDATA%\BarTab\keys.dat).
// Keys are encrypted per current Windows user account, never stored in settings.json, and never logged.
internal static class KeyStore
{
    private static readonly object Gate = new();
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BarTab");
    private static readonly string FilePath = Path.Combine(Dir, "keys.dat");

    public static bool HasKey(string providerKey) => !string.IsNullOrWhiteSpace(GetKey(providerKey));

    public static string? GetKey(string providerKey)
    {
        lock (Gate)
        {
            var map = LoadLocked();
            foreach (var kv in map)
                if (string.Equals(kv.Key, providerKey, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    return kv.Value;
            return null;
        }
    }

    public static void SetKey(string providerKey, string? apiKey)
    {
        lock (Gate)
        {
            var map = LoadLocked();
            foreach (string k in map.Keys.Where(k => string.Equals(k, providerKey, StringComparison.OrdinalIgnoreCase)).ToList())
                map.Remove(k);

            string trimmed = apiKey?.Trim() ?? "";
            if (!string.IsNullOrEmpty(trimmed))
                map[providerKey.ToLowerInvariant()] = trimmed;

            SaveLocked(map);
        }
    }

    private static Dictionary<string, string> LoadLocked()
    {
        if (!File.Exists(FilePath)) return new(StringComparer.OrdinalIgnoreCase);
        byte[]? plain = null;
        try
        {
            byte[] enc = File.ReadAllBytes(FilePath);
            plain = DpapiUnprotect(enc);
            if (plain is null || plain.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
            string json = Encoding.UTF8.GetString(plain);
            var parsed = JsonSerializer.Deserialize(json, KeyMapJson.Default.DictionaryStringString);
            return parsed is not null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) { return new(StringComparer.OrdinalIgnoreCase); }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void SaveLocked(Dictionary<string, string> map)
    {
        if (map.Count == 0)
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
            return;
        }

        byte[]? plain = null;
        try
        {
            Directory.CreateDirectory(Dir);
            plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(map, KeyMapJson.Default.DictionaryStringString));
            byte[]? enc = DpapiProtect(plain);
            if (enc is null) return;
            string tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, enc);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception) { }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn, IntPtr szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? DpapiProtect(byte[] plain)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(plain.Length);
        try
        {
            Marshal.Copy(plain, 0, inPtr, plain.Length);
            var inBlob = new DATA_BLOB { cbData = plain.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                return null;
            try
            {
                if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero) return null;
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inPtr); }
    }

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
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inPtr); }
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class KeyMapJson : JsonSerializerContext;
