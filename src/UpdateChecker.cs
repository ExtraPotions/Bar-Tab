using System.Reflection;
using System.Text.Json;

namespace BarTab;

internal sealed record UpdateInfo(string LatestVersion, string ReleaseUrl);

internal static class UpdateChecker
{
    public const string ReleasesUrl = "https://github.com/ExtraPotions/Bar-Tab/releases/latest";
    private const string ApiUrl = "https://api.github.com/repos/ExtraPotions/Bar-Tab/releases/latest";

    private static readonly Dictionary<string, string> Headers = new()
    {
        ["Accept"] = "application/vnd.github+json",
    };

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version is Version v
            ? new Version(v.Major, v.Minor, Math.Max(0, v.Build))
            : new Version(1, 0, 0);

    public static string CurrentVersionString =>
        $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            var resp = await NativeHttp.SendAsync("GET", ApiUrl, extraHeaders: Headers, timeoutMs: 10000, ct: ct).ConfigureAwait(false);
            if (!resp.IsSuccess || string.IsNullOrEmpty(resp.Body)) return null;
            using var doc = JsonDocument.Parse(resp.Body);
            var root = doc.RootElement;
            string? tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            string? url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;

            string clean = tag.Trim().TrimStart('v', 'V');
            if (!Version.TryParse(clean, out var latest)) return null;
            var normalized = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            if (normalized > CurrentVersion)
                return new UpdateInfo(clean, string.IsNullOrWhiteSpace(url) ? ReleasesUrl : url);
        }
        catch (Exception) { }
        return null;
    }
}
