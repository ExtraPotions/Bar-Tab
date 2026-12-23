using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BarTab;

// Only preferences are saved on disk. Usage readings stay in memory only;
// optional API keys are stored separately via Windows DPAPI in KeyStore.
internal sealed class Settings
{
    public const string AllMonitors = "all";
    public const string PrimaryMonitor = "primary";

    private static readonly HashSet<string> OptionalProviderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "copilot",
        "gemini",
        "ollama",
        "amp",
        "kiro",
        "openrouter",
        "zai",
        "opencode",
    };

    private static readonly HashSet<string> ApiKeyProviderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ollama",
        "amp",
        "openrouter",
        "zai",
        "opencode",
    };

    public DisplayMagnitude Magnitude { get; set; } = DisplayMagnitude.Left;
    public CountdownStyle Countdown { get; set; } = CountdownStyle.Detailed;
    public TaskbarStyle TaskbarStyle { get; set; } = TaskbarStyle.Bar;
    public StripLayout StripLayout { get; set; } = StripLayout.SideBySide;
    public string Monitor { get; set; } = PrimaryMonitor;
    public bool ShowTaskbarStrip { get; set; } = true;
    public bool ShowTrayIcon { get; set; } = false;
    public bool ShowBankedResets { get; set; } = true;
    public bool AllowUseBankedResets { get; set; } = false;
    public bool AutoUseBankedResetAtLimit { get; set; } = false;
    public bool DailyUpdateCheck { get; set; } = true;
    public bool UseT3CodeSource { get; set; } = false;
    public bool MultiAccountCodex { get; set; } = true;

    public bool BackgroundRefresh { get; set; } = false;
    public int BackgroundIntervalMinutes { get; set; } = 15;
    public bool AlertNearLimit { get; set; } = false;
    public int AlertThresholdUsedPercent { get; set; } = 80;
    public bool AlertReached { get; set; } = false;
    public bool AlertReset { get; set; } = false;
    public bool AlertPace { get; set; } = false;

    public List<string> DisabledProviders { get; set; } = new();
    public List<string> EnabledOptionalProviders { get; set; } = new();
    public Dictionary<string, string> SelectedBuckets { get; set; } = new();
    public List<string> ProviderOrder { get; set; } = new()
    {
        "claude",
        "codex",
        "cursor",
        "antigravity",
        "grokbuild",
        "copilot",
        "gemini",
        "ollama",
        "amp",
        "kiro",
        "openrouter",
        "zai",
        "opencode",
    };

    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    public static bool IsOptionalProvider(string key) => OptionalProviderKeys.Contains(key);
    public static bool SupportsApiKey(string key) => ApiKeyProviderKeys.Contains(key);

    public bool IsEnabled(string key)
    {
        if (OptionalProviderKeys.Contains(key))
            return EnabledOptionalProviders.Contains(key, StringComparer.OrdinalIgnoreCase);
        return !DisabledProviders.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public void SetEnabled(string key, bool enabled)
    {
        if (OptionalProviderKeys.Contains(key))
        {
            EnabledOptionalProviders.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (enabled) EnabledOptionalProviders.Add(key.ToLowerInvariant());
            return;
        }
        DisabledProviders.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (!enabled) DisabledProviders.Add(key);
    }

    public string? GetSelectedBucket(string providerKey)
    {
        foreach (var kv in SelectedBuckets)
            if (string.Equals(kv.Key, providerKey, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                return kv.Value;
        return null;
    }

    public void SetSelectedBucket(string providerKey, string? bucketId)
    {
        foreach (string k in SelectedBuckets.Keys.Where(k => string.Equals(k, providerKey, StringComparison.OrdinalIgnoreCase)).ToList())
            SelectedBuckets.Remove(k);
        if (!string.IsNullOrWhiteSpace(bucketId))
            SelectedBuckets[providerKey] = bucketId;
    }

    public int OrderIndex(string key)
    {
        int exact = ProviderOrder.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (exact >= 0) return exact;
        int colon = key.IndexOf(':');
        if (colon > 0)
        {
            string parent = key[..colon];
            int parentIdx = ProviderOrder.FindIndex(k => string.Equals(k, parent, StringComparison.OrdinalIgnoreCase));
            if (parentIdx >= 0) return parentIdx;
        }
        return int.MaxValue;
    }

    public void MoveProvider(string key, int delta, IReadOnlyList<string> allKeys)
    {
        var order = new List<string>();
        foreach (string k in ProviderOrder)
            if (allKeys.Contains(k, StringComparer.OrdinalIgnoreCase) && !order.Contains(k, StringComparer.OrdinalIgnoreCase))
                order.Add(k);
        foreach (string k in allKeys)
            if (!order.Contains(k, StringComparer.OrdinalIgnoreCase))
                order.Add(k);

        int idx = order.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        int target = Math.Clamp(idx + delta, 0, order.Count - 1);
        if (target == idx) return;
        string item = order[idx];
        order.RemoveAt(idx);
        order.Insert(target, item);
        ProviderOrder = order;
    }

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BarTab");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.Settings);
                if (loaded is not null)
                {
                    if (!loaded.ShowTaskbarStrip && !loaded.ShowTrayIcon)
                        loaded.ShowTaskbarStrip = true;
                    if (loaded.BackgroundIntervalMinutes is not (5 or 10 or 15 or 30))
                        loaded.BackgroundIntervalMinutes = 15;
                    if (loaded.AlertThresholdUsedPercent is not (75 or 80 or 90))
                        loaded.AlertThresholdUsedPercent = 80;
                    if (!loaded.AllowUseBankedResets)
                        loaded.AutoUseBankedResetAtLimit = false;
                    return loaded;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
