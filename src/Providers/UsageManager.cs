namespace BarTab;

// Coordinates provider queries, enforces strict provider isolation (turned-off providers are
// cancelled, dropped from memory, and never executed), and tracks usage alert transitions.
internal sealed class UsageManager : IDisposable
{
    private sealed record WindowAlertTrack(
        double LastUsedPercent,
        DateTimeOffset? LastResetsAt,
        bool NearFired,
        bool ReachedFired);

    private readonly object _gate = new();
    private readonly Dictionary<string, ProviderSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WindowAlertTrack> _alertTrack = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _t3InFlight;
    private string? _t3Error;
    private bool _disposed;

    public event Action? Changed;
    public event Action<UsageAlert>? AlertTriggered;

    public string? T3Error { get { lock (_gate) return _t3Error; } }

    public IReadOnlyList<ProviderSnapshot> GetOrderedSnapshots(Settings settings)
    {
        lock (_gate)
        {
            var keys = KnownProviderKeys(settings);
            var list = new List<ProviderSnapshot>();
            foreach (string key in keys)
            {
                if (!settings.IsEnabled(key)) continue;
                if (_snapshots.TryGetValue(key, out var snap))
                {
                    list.Add(snap);
                }
                else
                {
                    var (kind, name) = DescribeKey(key);
                    list.Add(new ProviderSnapshot(
                        key, kind, name, null, settings.UseT3CodeSource ? "T3 Code" : "CLI",
                        Array.Empty<QuotaWindow>(), null, null,
                        IsRefreshing: _inFlight.ContainsKey(key) || (_t3InFlight is not null && settings.UseT3CodeSource)));
                }
            }
            return list
                .OrderBy(s => settings.OrderIndex(s.Key))
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<(string Key, ProviderKind Kind, string Name)> GetConfigurableProviders(Settings settings)
    {
        lock (_gate)
        {
            var keys = KnownProviderKeys(settings);
            return keys
                .Select(k =>
                {
                    if (_snapshots.TryGetValue(k, out var s)) return (s.Key, s.Kind, s.Name);
                    var (kind, name) = DescribeKey(k);
                    return (k, kind, name);
                })
                .OrderBy(x => settings.OrderIndex(x.Item1))
                .ThenBy(x => x.Item3, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private List<string> KnownProviderKeys(Settings settings)
    {
        var keys = new List<string> { "claude", "codex", "cursor", "antigravity" };
        if (settings.UseT3CodeSource) keys.Add("grokbuild");

        if (!settings.UseT3CodeSource && settings.MultiAccountCodex)
        {
            foreach (var prof in CodexProvider.DiscoverProfiles(true))
                if (!keys.Contains(prof.Key, StringComparer.OrdinalIgnoreCase))
                    keys.Add(prof.Key);
        }

        foreach (string k in _snapshots.Keys)
            if (!keys.Contains(k, StringComparer.OrdinalIgnoreCase))
                keys.Add(k);

        return keys;
    }

    private static (ProviderKind Kind, string Name) DescribeKey(string key)
    {
        string lower = key.ToLowerInvariant();
        if (lower == "claude") return (ProviderKind.Claude, "Claude");
        if (lower == "codex") return (ProviderKind.Codex, "Codex");
        if (lower.StartsWith("codex:", StringComparison.Ordinal))
            return (ProviderKind.Codex, $"Codex ({key[6..]})");
        if (lower == "cursor") return (ProviderKind.Cursor, "Cursor");
        if (lower == "antigravity") return (ProviderKind.Antigravity, "Antigravity");
        if (lower == "grokbuild") return (ProviderKind.GrokBuild, "Grok Build");
        return (ProviderKind.Claude, key);
    }

    // Turning a provider off cancels any in-flight work and drops all in-memory readings immediately.
    public void DropProvider(string key)
    {
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            if (_inFlight.Remove(key, out toCancel)) { }
            _snapshots.Remove(key);
            foreach (string ak in _alertTrack.Keys.Where(k => k.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase)).ToList())
                _alertTrack.Remove(ak);
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
            toCancel.Dispose();
        }
        Changed?.Invoke();
    }

    public void CancelAllInFlight()
    {
        List<CancellationTokenSource> list;
        CancellationTokenSource? t3;
        lock (_gate)
        {
            list = _inFlight.Values.ToList();
            _inFlight.Clear();
            t3 = _t3InFlight;
            _t3InFlight = null;
            foreach (string key in _snapshots.Keys.ToList())
                if (_snapshots[key].IsRefreshing)
                    _snapshots[key] = _snapshots[key] with { IsRefreshing = false };
        }
        foreach (var cts in list) { try { cts.Cancel(); } catch { } cts.Dispose(); }
        if (t3 is not null) { try { t3.Cancel(); } catch { } t3.Dispose(); }
        Changed?.Invoke();
    }

    public Task RefreshAllAsync(Settings settings, bool force, bool allowAlerts)
    {
        if (_disposed) return Task.CompletedTask;
        return settings.UseT3CodeSource
            ? RefreshWithT3FallbackAsync(settings, force, allowAlerts)
            : RefreshStandaloneAsync(settings, force, allowAlerts);
    }

    private async Task RefreshWithT3FallbackAsync(Settings settings, bool force, bool allowAlerts)
    {
        var now = DateTimeOffset.UtcNow;
        bool needT3 = force;
        if (!needT3)
        {
            lock (_gate)
            {
                var enabledKeys = KnownProviderKeys(settings).Where(settings.IsEnabled).ToList();
                needT3 = enabledKeys.Any(k => !_snapshots.TryGetValue(k, out var s) ||
                    s.CheckedAt is not DateTimeOffset ct || (now - ct) >= TimeSpan.FromMinutes(5) || s.IsStale);
            }
        }
        if (!needT3) return;

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_t3InFlight is not null) return;
            cts = new CancellationTokenSource();
            _t3InFlight = cts;
            foreach (string k in _snapshots.Keys.ToList())
                if (settings.IsEnabled(k))
                    _snapshots[k] = _snapshots[k] with { IsRefreshing = true };
        }
        Changed?.Invoke();

        try
        {
            var res = await T3CodeProvider.ReadAsync(forceRefresh: force, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || _disposed) return;

            var coveredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var alerts = new List<UsageAlert>();

            lock (_gate)
            {
                _t3Error = res.Available ? null : res.Error;
                if (res.Available)
                {
                    bool t3HasCodex = res.Snapshots.Any(s => s.Kind == ProviderKind.Codex);
                    if (t3HasCodex)
                    {
                        foreach (var prof in CodexProvider.DiscoverProfiles(settings.MultiAccountCodex))
                        {
                            coveredKeys.Add(prof.Key);
                            if (!res.Snapshots.Any(s => string.Equals(s.Key, prof.Key, StringComparison.OrdinalIgnoreCase)))
                                _snapshots.Remove(prof.Key);
                        }
                    }

                    foreach (var snap in res.Snapshots)
                    {
                        if (!settings.IsEnabled(snap.Key)) continue;
                        coveredKeys.Add(snap.Key);
                        _snapshots[snap.Key] = snap;
                        if (allowAlerts) EvaluateAlertsLocked(snap, settings, alerts);
                    }
                    foreach (string k in _snapshots.Keys.ToList())
                        if (_snapshots[k].IsRefreshing && coveredKeys.Contains(k))
                            _snapshots[k] = _snapshots[k] with { IsRefreshing = false };
                }
                else
                {
                    // Mark T3-only cards (e.g. Grok Build) as unavailable while keeping any previous reading.
                    if (settings.IsEnabled("grokbuild"))
                    {
                        _snapshots.TryGetValue("grokbuild", out var prev);
                        var baseSnap = prev ?? new ProviderSnapshot(
                            "grokbuild", ProviderKind.GrokBuild, "Grok Build", null, "T3 Code",
                            Array.Empty<QuotaWindow>(), null, null);
                        _snapshots["grokbuild"] = baseSnap.WithFailureKeepingReading(
                            ProviderFailureKind.T3Unavailable, res.Error ?? "T3 Code unavailable");
                        coveredKeys.Add("grokbuild");
                    }
                }
            }
            Changed?.Invoke();
            foreach (var a in alerts) AlertTriggered?.Invoke(a);

            // For any enabled non-Grok provider not covered by T3 (e.g. Cursor desktop or if T3 isn't running),
            // run its direct standalone reader cleanly.
            await RefreshStandaloneAsync(settings, force, allowAlerts, skipKeys: coveredKeys).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_t3InFlight, cts)) _t3InFlight = null;
            }
            cts.Dispose();
            Changed?.Invoke();
        }
    }

    private Task RefreshStandaloneAsync(Settings settings, bool force, bool allowAlerts, HashSet<string>? skipKeys = null)
    {
        var tasks = new List<Task>();
        var now = DateTimeOffset.UtcNow;

        bool ShouldQuery(string key)
        {
            if (!settings.IsEnabled(key)) return false;
            if (skipKeys is not null && skipKeys.Contains(key)) return false;
            lock (_gate)
            {
                if (_inFlight.ContainsKey(key)) return false;
                if (!force && _snapshots.TryGetValue(key, out var s) &&
                    s.HasValidReading && !s.IsStale &&
                    s.CheckedAt is DateTimeOffset ct && (now - ct) < TimeSpan.FromMinutes(5))
                    return false;
            }
            return true;
        }

        if (ShouldQuery("claude"))
            tasks.Add(RunProviderAsync("claude", (prev, ct) => ClaudeProvider.ReadAsync(prev, ct), settings, allowAlerts));

        foreach (var profile in CodexProvider.DiscoverProfiles(settings.MultiAccountCodex))
        {
            if (ShouldQuery(profile.Key))
            {
                var p = profile;
                tasks.Add(RunProviderAsync(p.Key, (prev, ct) => CodexProvider.ReadAsync(p, prev, ct), settings, allowAlerts));
            }
        }

        if (ShouldQuery("cursor"))
            tasks.Add(RunProviderAsync("cursor", (prev, ct) => CursorProvider.ReadAsync(prev, ct), settings, allowAlerts));

        if (ShouldQuery("antigravity"))
            tasks.Add(RunProviderAsync("antigravity", (prev, ct) => AntigravityProvider.ReadAsync(prev, ct), settings, allowAlerts));

        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    private async Task RunProviderAsync(
        string key,
        Func<ProviderSnapshot?, CancellationToken, Task<ProviderSnapshot>> reader,
        Settings settings,
        bool allowAlerts)
    {
        ProviderSnapshot? previous;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || !settings.IsEnabled(key) || _inFlight.ContainsKey(key)) return;
            cts = new CancellationTokenSource();
            _inFlight[key] = cts;
            _snapshots.TryGetValue(key, out previous);
            if (previous is not null)
                _snapshots[key] = previous with { IsRefreshing = true };
            else
            {
                var (kind, name) = DescribeKey(key);
                _snapshots[key] = new ProviderSnapshot(key, kind, name, null, "CLI",
                    Array.Empty<QuotaWindow>(), null, null, IsRefreshing: true);
            }
        }
        Changed?.Invoke();

        try
        {
            var fresh = await reader(previous, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || _disposed) return;

            var alerts = new List<UsageAlert>();
            lock (_gate)
            {
                if (!settings.IsEnabled(key)) return;
                _snapshots[key] = fresh with { IsRefreshing = false };
                if (allowAlerts && fresh.HasValidReading && !fresh.IsStale)
                    EvaluateAlertsLocked(fresh, settings, alerts);
            }
            Changed?.Invoke();
            foreach (var a in alerts) AlertTriggered?.Invoke(a);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Program.Log($"provider {key}: {e.Message}");
            lock (_gate)
            {
                if (settings.IsEnabled(key) && _snapshots.TryGetValue(key, out var cur))
                    _snapshots[key] = cur.WithFailureKeepingReading(ProviderFailureKind.Error, "Unable to read usage");
            }
            Changed?.Invoke();
        }
        finally
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out var curCts) && ReferenceEquals(curCts, cts))
                    _inFlight.Remove(key);
            }
            cts.Dispose();
        }
    }

    private void EvaluateAlertsLocked(ProviderSnapshot snap, Settings settings, List<UsageAlert> alerts)
    {
        if (!settings.AlertNearLimit && !settings.AlertReached && !settings.AlertReset) return;
        double threshold = settings.AlertThresholdUsedPercent;

        foreach (var w in snap.Windows)
        {
            string trackKey = $"{snap.Key}|{w.Id}";
            double used = w.ClampedUsed;
            if (!_alertTrack.TryGetValue(trackKey, out var prev))
            {
                // Baseline on first valid observation without spamming alerts on startup.
                _alertTrack[trackKey] = new WindowAlertTrack(
                    used,
                    w.ResetsAt,
                    NearFired: used >= threshold,
                    ReachedFired: used >= 99.5);
                continue;
            }

            bool windowReset = (prev.LastResetsAt is DateTimeOffset pr && w.ResetsAt is DateTimeOffset nr && nr > pr.AddMinutes(5))
                || (prev.LastUsedPercent >= 95 && used < 20);

            bool nearFired = prev.NearFired;
            bool reachedFired = prev.ReachedFired;

            if (windowReset)
            {
                if (settings.AlertReset && prev.ReachedFired)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.Reset, used, w.ResetsAt));
                nearFired = false;
                reachedFired = false;
            }

            if (used >= 99.5 && !reachedFired)
            {
                reachedFired = true;
                nearFired = true;
                if (settings.AlertReached)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.Reached, used, w.ResetsAt));
            }
            else if (used >= threshold && !nearFired)
            {
                nearFired = true;
                if (settings.AlertNearLimit)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.NearLimit, used, w.ResetsAt));
            }

            _alertTrack[trackKey] = new WindowAlertTrack(used, w.ResetsAt, nearFired, reachedFired);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CancelAllInFlight();
    }
}
