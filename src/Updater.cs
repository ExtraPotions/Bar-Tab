using System.Diagnostics;
using System.IO;

namespace BarTab;

// One-click update: downloads the release's BarTab.exe, checks it against the SHA-256 digest GitHub
// publishes for that asset, swaps it in beside the running exe and starts it. Any failure leaves the
// running exe in place, and the caller falls back to opening the release page.
internal static class Updater
{
    private const int MaxBytes = 64 * 1024 * 1024;
    public const string AfterUpdateArg = "--after-update";

    public static bool IsValidExe(byte[] data, string expectedSha256) =>
        data.Length > 1024 * 1024 && data[0] == (byte)'M' && data[1] == (byte)'Z' &&
        string.Equals(NativeCrypto.Sha256Hex(data), expectedSha256, StringComparison.OrdinalIgnoreCase);

    // Returns the path of the swapped-in exe, or null when nothing was changed.
    public static async Task<string?> DownloadAndSwapAsync(UpdateInfo info, CancellationToken ct)
    {
        if (info.AssetUrl is null || info.Sha256 is null) return null;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return null;

        var resp = await NativeHttp.GetBytesAsync(info.AssetUrl, MaxBytes, ct: ct).ConfigureAwait(false);
        if (!resp.IsSuccess || resp.Bytes is not byte[] data || !IsValidExe(data, info.Sha256))
        {
            Program.Log($"update: download or checksum failed for {info.LatestVersion}");
            return null;
        }

        string newPath = exe + ".new", oldPath = exe + ".old";
        try
        {
            File.WriteAllBytes(newPath, data);
            // Windows allows renaming a running exe, so the old one moves aside while it keeps running.
            File.Move(exe, oldPath, overwrite: true);
            try { File.Move(newPath, exe); }
            catch { File.Move(oldPath, exe); throw; }
            return exe;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Program.Log($"update: swap failed: {e.Message}");
            try { File.Delete(newPath); } catch (Exception) { }
            return null;
        }
    }

    public static bool StartNewCopy(string exe)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe, AfterUpdateArg) { UseShellExecute = false })?.Dispose();
            return true;
        }
        catch (Exception e)
        {
            Program.Log($"update: restart failed: {e.Message}");
            return false;
        }
    }

    // Removes the previous exe once the new copy owns the single-instance mutex.
    public static void CleanupOld()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        // The previous copy frees the mutex just before its process ends, and its exe stays locked until then.
        for (int i = 0; i < 10 && File.Exists(exe + ".old"); i++)
        {
            try { File.Delete(exe + ".old"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}
