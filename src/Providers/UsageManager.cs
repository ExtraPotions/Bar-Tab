namespace BarTab;

// Coordinates provider queries, enforces strict provider isolation (turned-off providers are
// cancelled, dropped from memory, and never executed), tracks usage alert transitions, and
// handles manual + optional auto banked-reset redemption.
internal sealed class UsageManager : IDisposable
{
    private sealed record WindowAlertTrack(
        double LastUsedPercent,
        DateTimeOffset? LastResetsAt,
        bool NearFired,
        bool ReachedFired,
        bool AutoResetFired,
        bool PaceFired);

    private readonly object _gate = new();
    private readonly Dictionary<string, ProviderSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WindowAlertTrack> _alertTrack = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _consuming = new(StringComparer.OrdinalIgnoreCase);
    // Names of the accounts T3 Code last reported, never their readings: one that is turned off here stays in Settings.
    private readonly Dictionary<string, (ProviderKind Kind, string Name)> _t3Accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly PaceTracker _pace = new();
    private CancellationTokenSource? _t3InFlight;
    private string? _t3Error;
    private bool _disposed;

    public event Action? Changed;
    public event Action<UsageAlert>? AlertTriggered;

    public string? T3Error { get { lock (_gate) return _t3Error; } }

    public bool IsConsuming(string key) { lock (_gate) return _consuming.Contains(key); }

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
                    var (kind, name) = DescribeLocked(key);
                    list.Add(new ProviderSnapshot(
                        key, kind, name, null, settings.UseT3CodeSource && IsT3NativeKind(kind) ? "T3 Code" : "CLI",
                        Array.Empty<QuotaWindow>(), null, null,
                        IsRefreshing: _inFlight.ContainsKey(key) || (_t3InFlight is not null && settings.UseT3CodeSource && IsT3NativeKind(kind))));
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
                    var (kind, name) = DescribeLocked(k);
                    return (k, kind, name);
                })
                .OrderBy(x => settings.OrderIndex(x.Item1))
                .ThenBy(x => x.Item3, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static bool IsT3NativeKind(ProviderKind kind) =>
        kind is ProviderKind.Claude or ProviderKind.Codex or ProviderKind.Antigravity or ProviderKind.GrokBuild;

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

        // Optional / extended providers (off until enabled in Settings -> Providers)
        foreach (string opt in new[] { "copilot", "gemini", "ollama", "amp", "kiro", "openrouter", "zai", "opencode" })
            if (!keys.Contains(opt, StringComparer.OrdinalIgnoreCase))
                keys.Add(opt);

        foreach (string k in _t3Accounts.Keys.Concat(_snapshots.Keys))
            if (!keys.Contains(k, StringComparer.OrdinalIgnoreCase))
                keys.Add(k);

        return keys;
    }

    private (ProviderKind Kind, string Name) DescribeLocked(string key) =>
        _t3Accounts.TryGetValue(key, out var account) ? account : DescribeKey(key);

    public static (ProviderKind Kind, string Name) DescribeKey(string key)
    {
        string lower = key.ToLowerInvariant();
        if (lower == "claude") return (ProviderKind.Claude, "Claude");
        if (lower == "codex") return (ProviderKind.Codex, "Codex");
        if (lower.StartsWith("codex:", StringComparison.Ordinal))
            return (ProviderKind.Codex, $"Codex ({key[6..]})");
        if (lower == "cursor") return (ProviderKind.Cursor, "Cursor");
        if (lower == "antigravity") return (ProviderKind.Antigravity, "Antigravity");
        if (lower == "grokbuild") return (ProviderKind.GrokBuild, "Grok Build");
        if (lower == "copilot") return (ProviderKind.Copilot, "GitHub Copilot");
        if (lower == "gemini") return (ProviderKind.Gemini, "Gemini CLI");
        if (lower == "ollama") return (ProviderKind.Ollama, "Ollama");
        if (lower == "amp") return (ProviderKind.Amp, "Amp");
        if (lower == "kiro") return (ProviderKind.Kiro, "Kiro");
        if (lower == "openrouter") return (ProviderKind.OpenRouter, "OpenRouter");
        if (lower == "zai") return (ProviderKind.Zai, "Z.ai");
        if (lower == "opencode") return (ProviderKind.OpenCode, "OpenCode");
        return (ProviderKind.Claude, key);
    }

    // Turning a provider off cancels any in-flight work and drops all in-memory readings immediately.
    public void DropProvider(string key)
    {
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            _inFlight.Remove(key, out toCancel);
            _snapshots.Remove(key);
            _pace.Drop(key);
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

    public async Task<ResetConsumeResult> ConsumeBankedResetAsync(string providerKey, Settings settings, CancellationToken ct)
    {
        if (!settings.AllowUseBankedResets)
            return new ResetConsumeResult(false, "Banked reset redemption disabled");

        ProviderSnapshot? snap;
        lock (_gate)
        {
            if (_consuming.Contains(providerKey))
                return new ResetConsumeResult(false, "Reset already in progress");
            _snapshots.TryGetValue(providerKey, out snap);
            if (snap is null || snap.BankedResets is not { CanConsume: true, AvailableCount: > 0 })
                return new ResetConsumeResult(false, "No usable reset credit");
            _consuming.Add(providerKey);
        }
        Changed?.Invoke();

        try
        {
            ResetConsumeResult res = snap.Kind switch
            {
                ProviderKind.Codex => await CodexProvider.ConsumeBankedResetAsync(
                    CodexProvider.ResolveCodexHomeForKey(providerKey),
                    snap.BankedResets!.NextCreditId,
                    ct).ConfigureAwait(false),
                ProviderKind.Zai => await ExtraProviders.ConsumeZaiBankedResetAsync(
                    snap.BankedResets!.NextCreditId,
                    ct).ConfigureAwait(false),
                _ => new ResetConsumeResult(false, "Not supported by provider CLI"),
            };

            AlertTriggered?.Invoke(new UsageAlert(
                snap.Key,
                snap.Name,
                "banked_reset",
                "Banked reset",
                UsageAlertKind.BankedResetUsed,
                0,
                null,
                CustomStatus: res.Message));

            if (res.Succeeded)
                _ = RefreshAllAsync(settings, force: true, allowAlerts: false);

            return res;
        }
        finally
        {
            lock (_gate) _consuming.Remove(providerKey);
            Changed?.Invoke();
        }
    }

    public Task RefreshAllAsync(Settings settings, bool force, bool allowAlerts)
    {
        if (_disposed) return Task.CompletedTask;
        if (settings.UseT3CodeSource) return RefreshWithT3FallbackAsync(settings, force, allowAlerts);
        ForgetT3();
        return RefreshStandaloneAsync(settings, force, allowAlerts);
    }

    // With T3 Code off as the source, nothing that came from it is read any more, so none of it stays on screen.
    private void ForgetT3()
    {
        List<string> fromT3;
        lock (_gate)
        {
            fromT3 = _snapshots.Values.Where(s => s.Source == "T3 Code").Select(s => s.Key).ToList();
            _t3Accounts.Clear();
            _t3Error = null;
        }
        foreach (string key in fromT3) DropProvider(key);
    }

    // Asks T3 Code alone, without running any CLI, so it can be tried often until it answers.
    public Task RetryT3Async(Settings settings) =>
        _disposed ? Task.CompletedTask : RefreshWithT3FallbackAsync(settings, force: true, allowAlerts: true, t3Only: true);

    private async Task RefreshWithT3FallbackAsync(Settings settings, bool force, bool allowAlerts, bool t3Only = false)
    {
        var now = DateTimeOffset.UtcNow;
        bool needT3 = force;
        if (!needT3)
        {
            lock (_gate)
            {
                var enabledKeys = KnownProviderKeys(settings)
                    .Where(k => settings.IsEnabled(k) && IsT3NativeKind(DescribeKey(k).Kind))
                    .ToList();
                needT3 = enabledKeys.Any(k => !_snapshots.TryGetValue(k, out var s) ||
                    s.CheckedAt is not DateTimeOffset ct || (now - ct) >= TimeSpan.FromMinutes(5) || s.IsStale);
            }
        }

        var coveredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool recheck = false;
        if (needT3)
        {
            CancellationTokenSource? cts = null;
            lock (_gate)
            {
                if (_t3InFlight is null)
                {
                    cts = new CancellationTokenSource();
                    _t3InFlight = cts;
                    foreach (string k in _snapshots.Keys.ToList())
                        if (!t3Only && settings.IsEnabled(k) && IsT3NativeKind(_snapshots[k].Kind))
                            _snapshots[k] = _snapshots[k] with { IsRefreshing = true };
                }
            }
            if (cts is not null)
            {
                Changed?.Invoke();
                try
                {
                    var res = await T3CodeProvider.ReadAsync(forceRefresh: force, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested || _disposed) return;

                    var alerts = new List<UsageAlert>();
                    var autoConsumeKeys = new List<string>();

                    lock (_gate)
                    {
                        if (!settings.UseT3CodeSource) return; // switched off while T3 Code was answering

                        // T3 Code answers an unforced read from its cache. The first time an account has no figures
                        // there, have T3 Code check it now instead of leaving it empty until the next refresh.
                        recheck = !force && res.Snapshots.Any(s =>
                            !s.HasValidReading && settings.IsEnabled(s.Key) && !_snapshots.ContainsKey(s.Key));
                        coveredKeys = ApplyT3Locked(res, settings, allowAlerts, alerts, autoConsumeKeys);
                    }
                    Changed?.Invoke();
                    foreach (var a in alerts) AlertTriggered?.Invoke(a);
                    foreach (string ck in autoConsumeKeys) _ = ConsumeBankedResetAsync(ck, settings, CancellationToken.None);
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
        }

        if (recheck)
            await RefreshWithT3FallbackAsync(settings, force: true, allowAlerts, t3Only).ConfigureAwait(false);
        else if (!t3Only)
            await RefreshStandaloneAsync(settings, force, allowAlerts, skipKeys: coveredKeys).ConfigureAwait(false);
    }

    // Takes in T3 Code's answer and returns the keys that need no CLI read. An account only T3 Code can read is never
    // dropped because a check failed: it keeps its last figures, marked out of date, or shows why it has none.
    internal HashSet<string> ApplyT3Locked(
        T3ReadResult res, Settings settings, bool allowAlerts, List<UsageAlert> alerts, List<string> autoConsumeKeys)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profiles = CodexProvider.DiscoverProfiles(settings.MultiAccountCodex);
        var ownRead = new HashSet<string>(profiles.Select(p => p.Key), StringComparer.OrdinalIgnoreCase)
            { "claude", "cursor", "antigravity" };
        var t3Only = _snapshots.Values.Where(s => s.Source == "T3 Code" && !ownRead.Contains(s.Key)).ToList();

        _t3Error = res.Available ? null : res.Error;
        if (res.Available)
        {
            if (res.Snapshots.Any(s => s.Kind == ProviderKind.Codex && s.HasValidReading))
            {
                foreach (var prof in profiles)
                {
                    covered.Add(prof.Key);
                    if (!res.Snapshots.Any(s => string.Equals(s.Key, prof.Key, StringComparison.OrdinalIgnoreCase)))
                        _snapshots.Remove(prof.Key);
                }
            }

            foreach (var snap in res.Snapshots)
            {
                if (!settings.IsEnabled(snap.Key)) continue;
                if (!snap.HasValidReading && ownRead.Contains(snap.Key) && !covered.Contains(snap.Key)) continue;
                covered.Add(snap.Key);
                var next = snap;
                if (!snap.HasValidReading && _snapshots.TryGetValue(snap.Key, out var prev))
                    next = prev.WithFailureKeepingReading(snap.FailureKind, snap.FailureMessage!);
                _snapshots[snap.Key] = next = WithPaceLocked(next);
                if (allowAlerts && snap.HasValidReading) EvaluateAlertsLocked(next, settings, alerts, autoConsumeKeys);
            }

            // An answer without any account means T3 Code is still starting.
            if (res.Snapshots.Count > 0)
            {
                _t3Accounts.Clear();
                foreach (var s in res.Snapshots) _t3Accounts[s.Key] = (s.Kind, s.Name);
                // Switched off or removed in T3 Code.
                foreach (var gone in t3Only.Where(s => !covered.Contains(s.Key)))
                    _snapshots.Remove(gone.Key);
            }
        }
        else
        {
            if (!_snapshots.ContainsKey("grokbuild"))
                t3Only.Add(new ProviderSnapshot("grokbuild", ProviderKind.GrokBuild, "Grok Build", null, "T3 Code",
                    Array.Empty<QuotaWindow>(), null, null));
            foreach (var s in t3Only.Where(s => settings.IsEnabled(s.Key)))
                _snapshots[s.Key] = s.WithFailureKeepingReading(ProviderFailureKind.T3Unavailable, res.Error ?? "T3 Code unavailable");
        }

        foreach (string k in _snapshots.Keys.ToList())
            if (_snapshots[k].IsRefreshing && !_inFlight.ContainsKey(k))
                _snapshots[k] = _snapshots[k] with { IsRefreshing = false };
        return covered;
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
        if (ShouldQuery("copilot"))
            tasks.Add(RunProviderAsync("copilot", (prev, ct) => CopilotProvider.ReadAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("gemini"))
            tasks.Add(RunProviderAsync("gemini", (prev, ct) => ExtraProviders.ReadGeminiAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("ollama"))
            tasks.Add(RunProviderAsync("ollama", (prev, ct) => ExtraProviders.ReadOllamaAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("amp"))
            tasks.Add(RunProviderAsync("amp", (prev, ct) => ExtraProviders.ReadAmpAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("kiro"))
            tasks.Add(RunProviderAsync("kiro", (prev, ct) => ExtraProviders.ReadKiroAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("openrouter"))
            tasks.Add(RunProviderAsync("openrouter", (prev, ct) => ExtraProviders.ReadOpenRouterAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("zai"))
            tasks.Add(RunProviderAsync("zai", (prev, ct) => ExtraProviders.ReadZaiAsync(prev, ct), settings, allowAlerts));
        if (ShouldQuery("opencode"))
            tasks.Add(RunProviderAsync("opencode", (prev, ct) => ExtraProviders.ReadOpenCodeAsync(prev, ct), settings, allowAlerts));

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
            var autoConsumeKeys = new List<string>();
            lock (_gate)
            {
                if (!settings.IsEnabled(key)) return;
                var paced = WithPaceLocked(fresh) with { IsRefreshing = false };
                _snapshots[key] = paced;
                if (allowAlerts && paced.HasValidReading && !paced.IsStale)
                    EvaluateAlertsLocked(paced, settings, alerts, autoConsumeKeys);
            }
            Changed?.Invoke();
            foreach (var a in alerts) AlertTriggered?.Invoke(a);
            foreach (string ck in autoConsumeKeys) _ = ConsumeBankedResetAsync(ck, settings, CancellationToken.None);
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

    // Fresh readings feed the pace tracker; stale or failed readings carry no projection.
    private ProviderSnapshot WithPaceLocked(ProviderSnapshot snap)
    {
        if (!snap.HasValidReading) return snap;
        if (snap.IsStale)
            return snap with { Windows = snap.Windows.Select(w => w with { RunsOutAt = null }).ToList() };
        var at = snap.CheckedAt ?? DateTimeOffset.UtcNow;
        return snap with { Windows = snap.Windows.Select(w => w with { RunsOutAt = _pace.Observe(snap.Key, w, at) }).ToList() };
    }

    private void EvaluateAlertsLocked(ProviderSnapshot snap, Settings settings, List<UsageAlert> alerts, List<string> autoConsumeKeys)
    {
        bool checkAlerts = settings.AlertNearLimit || settings.AlertReached || settings.AlertReset || settings.AlertPace;
        bool canAutoConsume = settings.AllowUseBankedResets && settings.AutoUseBankedResetAtLimit &&
            snap.BankedResets is { CanConsume: true, AvailableCount: > 0 } &&
            !_consuming.Contains(snap.Key);
        if (!checkAlerts && !canAutoConsume) return;

        double threshold = settings.AlertThresholdUsedPercent;
        bool triggerAutoConsume = false;

        foreach (var w in snap.Windows)
        {
            string trackKey = $"{snap.Key}|{w.Id}";
            double used = w.ClampedUsed;
            if (!_alertTrack.TryGetValue(trackKey, out var prev))
            {
                _alertTrack[trackKey] = new WindowAlertTrack(
                    used,
                    w.ResetsAt,
                    NearFired: used >= threshold,
                    ReachedFired: used >= 99.5,
                    AutoResetFired: false,
                    PaceFired: false);
                continue;
            }

            bool windowReset = (prev.LastResetsAt is DateTimeOffset pr && w.ResetsAt is DateTimeOffset nr && nr > pr.AddMinutes(5))
                || (prev.LastUsedPercent >= 95 && used < 20);

            bool nearFired = prev.NearFired;
            bool reachedFired = prev.ReachedFired;
            bool autoFired = prev.AutoResetFired;
            bool paceFired = prev.PaceFired;

            if (windowReset)
            {
                if (settings.AlertReset && prev.ReachedFired)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.Reset, used, w.ResetsAt));
                nearFired = false;
                reachedFired = false;
                autoFired = false;
                paceFired = false;
            }

            if (used >= 99.5)
            {
                if (!reachedFired)
                {
                    reachedFired = true;
                    nearFired = true;
                    if (settings.AlertReached)
                        alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.Reached, used, w.ResetsAt));
                }
                if (canAutoConsume && !autoFired)
                {
                    autoFired = true;
                    triggerAutoConsume = true;
                }
            }
            else if (w.RunsOutAt is not null && !paceFired)
            {
                paceFired = true;
                if (settings.AlertPace)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.RunsOut, used, w.ResetsAt,
                        CustomStatus: Formatters.FormatRunsOut(w, DateTimeOffset.UtcNow)));
            }

            if (used < 99.5 && used >= threshold && !nearFired)
            {
                nearFired = true;
                if (settings.AlertNearLimit)
                    alerts.Add(new UsageAlert(snap.Key, snap.Name, w.Id, w.Label, UsageAlertKind.NearLimit, used, w.ResetsAt));
            }

            _alertTrack[trackKey] = new WindowAlertTrack(used, w.ResetsAt, nearFired, reachedFired, autoFired, paceFired);
        }

        if (triggerAutoConsume && !autoConsumeKeys.Contains(snap.Key, StringComparer.OrdinalIgnoreCase))
            autoConsumeKeys.Add(snap.Key);
    }

    public void Dispose()
    {
        _disposed = true;
        CancelAllInFlight();
    }
}
