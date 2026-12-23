namespace BarTab;

internal enum ProviderKind
{
    Claude,
    Codex,
    Cursor,
    Antigravity,
    GrokBuild,
    Copilot,
    Gemini,
    Ollama,
    Amp,
    Kiro,
    OpenRouter,
    Zai,
    OpenCode,
}

internal enum DisplayMagnitude
{
    Left,
    Used,
}

internal enum CountdownStyle
{
    Short,
    Detailed,
}

internal enum TaskbarStyle
{
    Ring,
    Number,
    Percentage,
    Bar,
}

internal enum StripLayout
{
    SideBySide,
    Stacked,
}

internal enum ProviderFailureKind
{
    None,
    CliNotFound,
    NotSignedIn,
    ApiKeyMissing,
    SessionExpired,
    NoSubscriptionQuotas,
    Offline,
    Timeout,
    IncompatibleResponse,
    T3Unavailable,
    Error,
}

internal sealed record QuotaWindow(
    string Id,
    string Label,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    bool IsUnused = false,
    DateTimeOffset? RunsOutAt = null)
{
    public double ClampedUsed => Math.Clamp(UsedPercent, 0, 100);
    public double PercentLeft => Math.Clamp(100.0 - UsedPercent, 0, 100);
}

internal sealed record BankedResets(
    int AvailableCount,
    DateTimeOffset? NextExpiresAt,
    bool CanConsume = false,
    string? NextCreditId = null);

internal sealed record ResetConsumeResult(bool Succeeded, string Message);

internal sealed record ProviderSnapshot(
    string Key,
    ProviderKind Kind,
    string Name,
    string? Plan,
    string Source,
    IReadOnlyList<QuotaWindow> Windows,
    BankedResets? BankedResets,
    DateTimeOffset? CheckedAt,
    ProviderFailureKind FailureKind = ProviderFailureKind.None,
    string? FailureMessage = null,
    bool IsStale = false,
    bool IsRefreshing = false)
{
    public bool HasValidReading => Windows.Count > 0;

    // The default ("Auto") window for the compact taskbar tile: the tightest (lowest-remaining) window,
    // unless it still has room and another window is on pace to run out before it resets; then the one
    // that runs out first. The flyout and hover tooltip always show every window separately.
    public QuotaWindow? MostConstrainedWindow
    {
        get
        {
            if (Windows.Count == 0) return null;
            var tightest = Windows.OrderByDescending(w => w.ClampedUsed).First();
            if (tightest.PercentLeft < 10) return tightest;
            return Windows.Where(w => w.RunsOutAt is not null).OrderBy(w => w.RunsOutAt).FirstOrDefault() ?? tightest;
        }
    }

    // Returns the user's pinned bucket for the taskbar tile, or falls back to MostConstrainedWindow.
    public QuotaWindow? DisplayWindow(string? selectedBucketId)
    {
        if (!string.IsNullOrWhiteSpace(selectedBucketId))
        {
            foreach (var w in Windows)
                if (string.Equals(w.Id, selectedBucketId, StringComparison.OrdinalIgnoreCase))
                    return w;
        }
        return MostConstrainedWindow;
    }

    public ProviderSnapshot WithFailureKeepingReading(ProviderFailureKind kind, string message)
    {
        if (HasValidReading)
        {
            return this with
            {
                Windows = Windows.Select(w => w with { RunsOutAt = null }).ToList(),
                FailureKind = kind,
                FailureMessage = message,
                IsStale = true,
                IsRefreshing = false,
            };
        }
        return this with
        {
            Windows = Array.Empty<QuotaWindow>(),
            BankedResets = null,
            FailureKind = kind,
            FailureMessage = message,
            IsStale = false,
            IsRefreshing = false,
        };
    }
}

internal enum UsageAlertKind
{
    NearLimit,
    Reached,
    Reset,
    BankedResetUsed,
    RunsOut,
}

internal sealed record UsageAlert(
    string ProviderKey,
    string ProviderName,
    string WindowId,
    string WindowLabel,
    UsageAlertKind Kind,
    double UsedPercent,
    DateTimeOffset? ResetsAt,
    string? CustomStatus = null);
