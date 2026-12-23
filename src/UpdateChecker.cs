using System.Reflection;
using System.Text.Json;

namespace BarTab;

// AssetUrl and Sha256 come from the release's BarTab.exe asset; without both, Update opens the release page.
internal sealed record UpdateInfo(string LatestVersion, string ReleaseUrl, string? AssetUrl = null, string? Sha256 = null);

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
            var (assetUrl, sha256) = ReadExeAsset(root);

            string clean = tag.Trim().TrimStart('v', 'V');
            if (!Version.TryParse(clean, out var latest)) return null;
            var normalized = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            if (normalized > CurrentVersion)
                return new UpdateInfo(clean, string.IsNullOrWhiteSpace(url) ? ReleasesUrl : url, assetUrl, sha256);
        }
        catch (Exception) { }
        return null;
    }

    public static (string? Url, string? Sha256) ReadExeAsset(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return (null, null);
        foreach (var a in assets.EnumerateArray())
        {
            if (!a.TryGetProperty("name", out var n) || !string.Equals(n.GetString(), "BarTab.exe", StringComparison.OrdinalIgnoreCase))
                continue;
            string? url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            string? digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
            string? sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 71
                ? digest[7..].ToLowerInvariant()
                : null;
            bool trusted = url is not null && url.StartsWith("https://github.com/ExtraPotions/Bar-Tab/releases/download/", StringComparison.OrdinalIgnoreCase);
            return trusted && sha is not null ? (url, sha) : (null, null);
        }
        return (null, null);
    }
}
