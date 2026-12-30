using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BarTab;

internal sealed class Controller : Win32Window, IDisposable
{
    private const int CmdOpen = 1, CmdRefresh = 2, CmdSettings = 3, CmdStartup = 4, CmdTray = 5, CmdStrip = 6, CmdExit = 7;
    private const int CmdStyleFirst = 10, CmdMonitorAll = 20, CmdMonitorFirst = 21, CmdLayoutFirst = 40, CmdBucketFirst = 200;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "BarTab";

    private const int TimerLayout = 1, TimerOpenRefresh = 2, TimerBgRefresh = 3, TimerAnchorScan = 4, TimerUpdateCheck = 5, TimerT3Retry = 6;

    private readonly UiContext _ui;
    private readonly int _taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
    private readonly int _shellHook = Native.RegisterWindowMessageW("SHELLHOOK");
    private readonly bool _shellHookRegistered, _wtsRegistered;
    private readonly IntPtr _powerNotify;
    private readonly System.Threading.Timer _anchorTimer;
    private readonly Dictionary<IntPtr, Strip> _strips = new();
    private readonly HashSet<IntPtr> _refused = new();
    private readonly Tooltip _tooltip;
    private readonly AlertBanner _alert;
    private readonly FlyoutPanel _flyout;
    private readonly TrayIcon _tray;
    private readonly UsageManager _usage = new();
    private readonly Queue<UsageAlert> _alertQueue = new();
    private readonly Settings _settings = Settings.Load();

    private IReadOnlyList<ProviderSnapshot> _snapshots = Array.Empty<ProviderSnapshot>();
    private int _dataVersion;
    private bool _light = DrawingUtils.TaskbarIsLight();
    private bool _exiting, _locked, _displayOff;
    private int _scanning;
    private volatile IntPtr[] _taskbarHandles = Array.Empty<IntPtr>();
    private volatile Dictionary<IntPtr, Anchor> _anchors = new();
    private List<Taskbar> _taskbars = new();
    private UpdateInfo? _update;
    private string? _confirmResetKey;
    private bool _diagnosticsCopied;
    private bool _updating;

    private bool Paused => _locked || _displayOff;

    public Controller()
    {
        Create("BarTabController", "BarTab", 0, 0, IntPtr.Zero);
        _ui = new UiContext(Handle);
        SynchronizationContext.SetSynchronizationContext(_ui);
        ApplyMenuTheme();

        _tooltip = new Tooltip(Handle);
        _alert = new AlertBanner(Handle) { OnDismissed = PumpAlerts };
        _flyout = new FlyoutPanel(Handle);
        _flyout.ActionInvoked += OnFlyoutAction;
        _flyout.Closed += OnFlyoutClosed;

        _tray = new TrayIcon(Handle);
        _tray.SetVisible(_settings.ShowTrayIcon);

        _usage.Changed += () => _ui.Post(_ => OnUsageChanged(), null);
        _usage.AlertTriggered += a => _ui.Post(_ => EnqueueAlert(a), null);

        _shellHookRegistered = Native.RegisterShellHookWindow(Handle);
        _wtsRegistered = Native.WTSRegisterSessionNotification(Handle, Native.NOTIFY_FOR_THIS_SESSION);
        _powerNotify = Native.RegisterPowerSettingNotification(Handle, Native.GuidConsoleDisplayState, Native.DEVICE_NOTIFY_WINDOW_HANDLE);

        Native.SetTimer(Handle, (UIntPtr)TimerLayout, 1000, IntPtr.Zero);
        ConfigureBackgroundTimer();
        Native.SetTimer(Handle, (UIntPtr)TimerUpdateCheck, 3_600_000, IntPtr.Zero);
        Native.SetTimer(Handle, (UIntPtr)TimerT3Retry, 60_000, IntPtr.Zero);

        Layout();
        _anchorTimer = new System.Threading.Timer(_ => ScanAnchors(), null, 0, _shellHookRegistered ? 15_000 : 3_000);

        // Initial read so the taskbar strip has live figures immediately.
        _snapshots = _usage.GetOrderedSnapshots(_settings);
        _ = _usage.RefreshAllAsync(_settings, force: false, allowAlerts: false);
        _ = MaybeCheckForUpdatesAsync();
    }

    public Settings Settings => _settings;
    public bool Light => _light;
    public int DataVersion => _dataVersion;
    public IReadOnlyList<ProviderSnapshot> Visible => _snapshots;

    private void OnUsageChanged()
    {
        if (_exiting) return;
        _snapshots = _usage.GetOrderedSnapshots(_settings);
        _dataVersion++;
        Layout();
        if (_flyout.IsVisible)
            _flyout.UpdateState(BuildFlyoutState(), _light);
    }

    private FlyoutState BuildFlyoutState() => new(
        _flyout.CurrentTab,
        _snapshots,
        _usage.GetConfigurableProviders(_settings),
        _settings,
        StartupEnabled(),
        _update,
        DateTimeOffset.UtcNow,
        _confirmResetKey,
        _usage.IsConsuming,
        KeyStore.HasKey,
        _diagnosticsCopied,
        _updating);

    public void ToggleFlyoutFromStrip(IntPtr stripHwnd, IntPtr taskbarHwnd)
    {
        if (_flyout.IsVisible) { _flyout.Hide(); return; }
        if (_flyout.RecentlyClosed) return;
        _tooltip.Hide();
        if (!Native.GetWindowRect(taskbarHwnd, out RECT tb)) return;
        var screen = Monitors.Bounds(tb);
        bool above = tb.Top > screen.Top + screen.Height / 2;
        float scale = MathF.Max(1f, tb.Height / 48f);
        int gap = (int)(8 * scale);
        int rightX = Native.GetWindowRect(stripHwnd, out RECT sr) && sr.Width > 0 ? sr.Right : screen.Right - (int)(12 * scale);

        _flyout.CurrentTab = FlyoutTab.Usage;
        _flyout.Show(BuildFlyoutState(), rightX, above ? tb.Top - gap : tb.Bottom + gap, above, scale, _light, screen);
        OnFlyoutOpened();
    }

    public void ToggleFlyoutFromTray()
    {
        if (_flyout.IsVisible) { _flyout.Hide(); return; }
        if (_flyout.RecentlyClosed) return;
        _tooltip.Hide();

        var primary = _taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault();
        RECT tb = default;
        if (primary is not null) Native.GetWindowRect(primary.Handle, out tb);
        Native.GetCursorPos(out POINT pt);
        // Opened by keyboard, touch or an accessibility tool, the pointer isn't on the icon.
        if (_tray.TryGetRect(out RECT icon)) pt = new POINT { X = (icon.Left + icon.Right) / 2, Y = icon.Top };
        var probe = tb.Height > 0 ? tb : new RECT { Left = pt.X, Top = pt.Y, Right = pt.X + 1, Bottom = pt.Y + 1 };
        var screen = Monitors.Bounds(probe);
        float scale = tb.Height > 0 ? MathF.Max(1f, tb.Height / 48f) : 1f;
        bool above = tb.Height > 0 ? tb.Top > screen.Top + screen.Height / 2 : true;
        int edgeY = tb.Height > 0
            ? (above ? tb.Top - (int)(8 * scale) : tb.Bottom + (int)(8 * scale))
            : screen.Bottom - (int)(56 * scale);
        int rightX = Math.Clamp(pt.X + (int)(160 * scale), screen.Left + (int)(360 * scale), screen.Right - (int)(10 * scale));

        _flyout.CurrentTab = FlyoutTab.Usage;
        _flyout.Show(BuildFlyoutState(), rightX, edgeY, above, scale, _light, screen);
        OnFlyoutOpened();
    }

    public void OpenSettingsFlyout()
    {
        if (_flyout.IsVisible)
        {
            _flyout.CurrentTab = FlyoutTab.SettingsGeneral;
            _flyout.UpdateState(BuildFlyoutState(), _light);
            return;
        }
        var primary = _taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault();
        if (primary is not null && _strips.TryGetValue(primary.Handle, out var strip) && strip.IsAlive)
            ToggleFlyoutFromStrip(strip.Handle, primary.Handle);
        else
            ToggleFlyoutFromTray();

        if (_flyout.IsVisible)
        {
            _flyout.CurrentTab = FlyoutTab.SettingsGeneral;
            _flyout.UpdateState(BuildFlyoutState(), _light);
        }
    }

    private void OnFlyoutOpened()
    {
        Native.SetTimer(Handle, (UIntPtr)TimerOpenRefresh, 300_000, IntPtr.Zero);
        if (!Paused) _ = _usage.RefreshAllAsync(_settings, force: false, allowAlerts: true);
    }

    private void OnFlyoutClosed()
    {
        _confirmResetKey = null;
        _diagnosticsCopied = false;
        if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerOpenRefresh);
        if (!_settings.BackgroundRefresh)
            _usage.CancelAllInFlight();
    }

    private void OnFlyoutAction(string action, string? arg)
    {
        switch (action)
        {
            case "close":
                _flyout.Hide();
                return;
            case "quit":
                _flyout.Hide();
                Program.Log("exit: flyout Quit");
                Native.PostQuitMessage(0);
                return;
            case "refresh":
                _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: true);
                return;
            case "update":
                if (_update is null || _updating) return;
                if (_update.AssetUrl is null || _update.Sha256 is null)
                {
                    OpenUrl(_update.ReleaseUrl);
                    return;
                }
                _updating = true;
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                _ = ApplyUpdateAsync(_update);
                return;
            case "diagnostics":
                _diagnosticsCopied = Clipboard.SetText(Handle,
                    Diagnostics.Build(_snapshots, _settings, _usage.T3Error, DateTimeOffset.UtcNow));
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                return;
            case "tab":
                _confirmResetKey = null;
                _diagnosticsCopied = false;
                _flyout.CurrentTab = arg switch
                {
                    "general" => FlyoutTab.SettingsGeneral,
                    "providers" => FlyoutTab.SettingsProviders,
                    "alerts" => FlyoutTab.SettingsAlerts,
                    _ => FlyoutTab.Usage,
                };
                _flyout.UpdateState(BuildFlyoutState(), _light);
                return;
            case "use_reset":
                _confirmResetKey = arg;
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                return;
            case "cancel_reset":
                _confirmResetKey = null;
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                return;
            case "confirm_reset":
                _confirmResetKey = null;
                if (!string.IsNullOrEmpty(arg))
                    _ = _usage.ConsumeBankedResetAsync(arg, _settings, CancellationToken.None);
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                return;
            case "apikey":
                if (!string.IsNullOrEmpty(arg))
                {
                    var (_, name) = UsageManager.DescribeKey(arg);
                    _flyout.Hide();
                    var (changed, val) = KeyPromptDialog.Show(Handle, name, KeyStore.HasKey(arg), _light);
                    if (changed)
                    {
                        KeyStore.SetKey(arg, val);
                        if (!string.IsNullOrEmpty(val) && !_settings.IsEnabled(arg))
                        {
                            _settings.SetEnabled(arg, true);
                            _settings.Save();
                        }
                        OnUsageChanged();
                        if (_settings.IsEnabled(arg))
                            _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: false);
                    }
                }
                return;
            case "retry":
                _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: true);
                return;
            case "disable":
                if (!string.IsNullOrEmpty(arg))
                {
                    _settings.SetEnabled(arg, false);
                    _settings.Save();
                    _usage.DropProvider(arg);
                }
                return;
            case "provider":
                if (!string.IsNullOrEmpty(arg))
                {
                    bool next = !_settings.IsEnabled(arg);
                    _settings.SetEnabled(arg, next);
                    _settings.Save();
                    if (!next) _usage.DropProvider(arg);
                    else
                    {
                        OnUsageChanged();
                        _ = _usage.RefreshAllAsync(_settings, force: false, allowAlerts: false);
                    }
                }
                return;
            case "up":
            case "down":
                if (!string.IsNullOrEmpty(arg))
                {
                    var allKeys = _usage.GetConfigurableProviders(_settings).Select(x => x.Key).ToList();
                    _settings.MoveProvider(arg, action == "up" ? -1 : 1, allKeys);
                    _settings.Save();
                    OnUsageChanged();
                }
                return;
            case "bucket":
                if (!string.IsNullOrEmpty(arg))
                {
                    CycleProviderBucket(arg);
                }
                return;
            case "mag":
                _settings.Magnitude = arg == "used" ? DisplayMagnitude.Used : DisplayMagnitude.Left;
                _settings.Save();
                OnUsageChanged();
                return;
            case "cd":
                _settings.Countdown = arg == "short" ? CountdownStyle.Short : CountdownStyle.Detailed;
                _settings.Save();
                OnUsageChanged();
                return;
            case "style":
                _settings.TaskbarStyle = arg switch
                {
                    "ring" => TaskbarStyle.Ring,
                    "num" => TaskbarStyle.Number,
                    "pct" => TaskbarStyle.Percentage,
                    _ => TaskbarStyle.Bar,
                };
                _settings.Save();
                OnUsageChanged();
                return;
            case "layout":
                _settings.StripLayout = arg == "stacked" ? StripLayout.Stacked : StripLayout.SideBySide;
                _settings.Save();
                OnUsageChanged();
                return;
            case "interval":
                if (int.TryParse(arg, out int mins) && mins is 5 or 10 or 15 or 30)
                {
                    _settings.BackgroundIntervalMinutes = mins;
                    _settings.Save();
                    ConfigureBackgroundTimer();
                    OnUsageChanged();
                }
                return;
            case "thresh":
                if (int.TryParse(arg, out int th) && th is 75 or 80 or 90)
                {
                    _settings.AlertThresholdUsedPercent = th;
                    _settings.Save();
                    OnUsageChanged();
                }
                return;
            case "toggle":
                ApplyToggle(arg);
                return;
        }
    }

    private void CycleProviderBucket(string providerKey)
    {
        var snap = _snapshots.FirstOrDefault(p => string.Equals(p.Key, providerKey, StringComparison.OrdinalIgnoreCase));
        if (snap is null || snap.Windows.Count == 0)
        {
            _settings.SetSelectedBucket(providerKey, null);
            _settings.Save();
            OnUsageChanged();
            return;
        }

        // Cycle: Auto (null) -> window[0] -> window[1] -> ... -> Auto
        var choices = new List<string?> { null };
        foreach (var w in snap.Windows) choices.Add(w.Id);

        string? current = _settings.GetSelectedBucket(providerKey);
        int idx = choices.FindIndex(c => string.Equals(c, current, StringComparison.OrdinalIgnoreCase));
        int nextIdx = idx < 0 ? 0 : (idx + 1) % choices.Count;
        _settings.SetSelectedBucket(providerKey, choices[nextIdx]);
        _settings.Save();
        OnUsageChanged();
    }

    private void ApplyToggle(string? key)
    {
        switch (key)
        {
            case "banked":
                _settings.ShowBankedResets = !_settings.ShowBankedResets;
                break;
            case "usebanked":
                _settings.AllowUseBankedResets = !_settings.AllowUseBankedResets;
                if (!_settings.AllowUseBankedResets)
                {
                    _settings.AutoUseBankedResetAtLimit = false;
                    _confirmResetKey = null;
                }
                break;
            case "autobanked":
                _settings.AutoUseBankedResetAtLimit = !_settings.AutoUseBankedResetAtLimit;
                if (_settings.AutoUseBankedResetAtLimit)
                    _settings.AllowUseBankedResets = true;
                break;
            case "strip":
                _settings.ShowTaskbarStrip = !_settings.ShowTaskbarStrip;
                if (!_settings.ShowTaskbarStrip && !_settings.ShowTrayIcon)
                {
                    _settings.ShowTrayIcon = true;
                    _tray.SetVisible(true);
                }
                break;
            case "tray":
                _settings.ShowTrayIcon = !_settings.ShowTrayIcon;
                if (!_settings.ShowTrayIcon && !_settings.ShowTaskbarStrip)
                    _settings.ShowTaskbarStrip = true;
                _tray.SetVisible(_settings.ShowTrayIcon);
                break;
            case "startup":
                SetStartup(!StartupEnabled());
                OnUsageChanged();
                return;
            case "updates":
                _settings.DailyUpdateCheck = !_settings.DailyUpdateCheck;
                if (!_settings.DailyUpdateCheck) _update = null;
                else _ = MaybeCheckForUpdatesAsync(force: true);
                break;
            case "t3":
                _settings.UseT3CodeSource = !_settings.UseT3CodeSource;
                _settings.Save();
                OnUsageChanged();
                _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: false);
                return;
            case "multicodex":
                _settings.MultiAccountCodex = !_settings.MultiAccountCodex;
                _settings.Save();
                OnUsageChanged();
                _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: false);
                return;
            case "bgrefresh":
                _settings.BackgroundRefresh = !_settings.BackgroundRefresh;
                ConfigureBackgroundTimer();
                break;
            case "alertnear":
                _settings.AlertNearLimit = !_settings.AlertNearLimit;
                break;
            case "alertreached":
                _settings.AlertReached = !_settings.AlertReached;
                break;
            case "alertreset":
                _settings.AlertReset = !_settings.AlertReset;
                break;
            case "alertpace":
                _settings.AlertPace = !_settings.AlertPace;
                break;
            default:
                return;
        }
        _settings.Save();
        OnUsageChanged();
    }

    private void ConfigureBackgroundTimer()
    {
        if (Handle == IntPtr.Zero) return;
        Native.KillTimer(Handle, (UIntPtr)TimerBgRefresh);
        if (_settings.BackgroundRefresh && !Paused)
        {
            uint ms = (uint)(Math.Clamp(_settings.BackgroundIntervalMinutes, 5, 30) * 60_000);
            Native.SetTimer(Handle, (UIntPtr)TimerBgRefresh, ms, IntPtr.Zero);
        }
    }

    private async Task MaybeCheckForUpdatesAsync(bool force = false)
    {
        if (!_settings.DailyUpdateCheck) return;
        var now = DateTimeOffset.UtcNow;
        if (!force && _settings.LastUpdateCheckUtc is DateTimeOffset last && (now - last) < TimeSpan.FromHours(24))
            return;
        _settings.LastUpdateCheckUtc = now;
        _settings.Save();
        var info = await UpdateChecker.CheckAsync(CancellationToken.None).ConfigureAwait(false);
        if (_exiting) return;
        _ui.Post(_ =>
        {
            _update = info;
            if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
        }, null);
    }

    private async Task ApplyUpdateAsync(UpdateInfo info)
    {
        string? exe = await Updater.DownloadAndSwapAsync(info, CancellationToken.None).ConfigureAwait(false);
        _ui.Post(_ =>
        {
            _updating = false;
            if (exe is not null && Updater.StartNewCopy(exe))
            {
                _flyout.Hide();
                Program.Log($"exit: update to {info.LatestVersion}");
                Native.PostQuitMessage(0);
                return;
            }
            if (exe is null) OpenUrl(info.ReleaseUrl);
            if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
        }, null);
    }

    private void EnqueueAlert(UsageAlert alert)
    {
        if (_exiting || Paused) return;
        _alertQueue.Enqueue(alert);
        PumpAlerts();
    }

    private void PumpAlerts()
    {
        if (_exiting || Paused || _alert.IsVisible || !_alertQueue.TryDequeue(out var next)) return;
        var primary = _taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault();
        if (primary is null || !Native.GetWindowRect(primary.Handle, out RECT tb) || tb.Height <= 0) return;

        var screen = Monitors.Bounds(tb);
        bool above = tb.Top > screen.Top + screen.Height / 2;
        float scale = MathF.Max(1f, tb.Height / 48f);
        int gap = (int)(8 * scale);
        int rightEdgeX = screen.Right - (int)(12 * scale);
        if (_strips.TryGetValue(primary.Handle, out var strip) && strip.IsAlive &&
            Native.GetWindowRect(strip.Handle, out RECT sr) && sr.Width > 0)
            rightEdgeX = sr.Right;
        else if (_anchors.TryGetValue(primary.Handle, out var a))
            rightEdgeX = a.Right;

        _alert.Show(next, _settings.Magnitude, rightEdgeX, above ? tb.Top - gap : tb.Bottom + gap, above, scale, _light, screen);
    }

    public void ReorderVisible(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= _snapshots.Count || to >= _snapshots.Count) return;
        var list = _snapshots.ToList();
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);

        var newOrder = list.Select(p => p.Key).ToList();
        foreach (string old in _settings.ProviderOrder)
            if (!newOrder.Contains(old, StringComparer.OrdinalIgnoreCase))
                newOrder.Add(old);
        _settings.ProviderOrder = newOrder;
        _snapshots = list;
        _dataVersion++;
        Layout();
    }

    public void SaveOrder() => _settings.Save();

    public List<string> DescribeForTooltip(ProviderSnapshot? snap)
    {
        if (snap is null) return new List<string> { "Bar Tab", "Click to open" };
        var lines = new List<string>();
        string title = string.IsNullOrWhiteSpace(snap.Plan) ? snap.Name : $"{snap.Name} ({snap.Plan})";
        if (snap.IsStale) title += " · Out of date";
        lines.Add(title);

        if (!snap.HasValidReading)
        {
            lines.Add(snap.IsRefreshing ? "Checking usage..." : (snap.FailureMessage ?? "Unavailable"));
            return lines;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var w in snap.Windows)
        {
            string pct = Formatters.FormatWindowPercent(w, _settings.Magnitude);
            string? reset = Formatters.FormatResetLine(w, now, _settings.Countdown);
            if (reset is not null && !snap.IsStale && Formatters.FormatRunsOut(w, now) is string runsOut)
                reset = $"{reset} · {runsOut}";
            lines.Add(reset is not null ? $"{w.Label}: {pct} ({reset})" : $"{w.Label}: {pct}");
        }
        return lines;
    }

    private void ScheduleAnchorScan(uint delayMs = 250)
    {
        if (!_exiting && !Paused && Handle != IntPtr.Zero)
            Native.SetTimer(Handle, (UIntPtr)TimerAnchorScan, delayMs, IntPtr.Zero);
    }

    private void TriggerAnchorScan()
    {
        if (!_exiting && !Paused) ThreadPool.QueueUserWorkItem(_ => ScanAnchors());
    }

    private void ScanAnchors()
    {
        if (_exiting || Paused || Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var result = new Dictionary<IntPtr, Anchor>();
            foreach (var h in _taskbarHandles)
                if (TaskbarLocator.Locate(h) is Anchor a) result[h] = a;
            bool changed = result.Count != _anchors.Count || result.Any(kv => !_anchors.TryGetValue(kv.Key, out var o) || o != kv.Value);
            _anchors = result;
            if (changed && !_exiting) _ui.Post(_ => Layout(), null);
        }
        finally { Interlocked.Exchange(ref _scanning, 0); }
    }

    private bool Selected(Taskbar t) => _settings.Monitor switch
    {
        Settings.AllMonitors => true,
        Settings.PrimaryMonitor => t.IsPrimary,
        var name when _taskbars.Any(x => string.Equals(name, x.DeviceName, StringComparison.OrdinalIgnoreCase))
            => string.Equals(name, t.DeviceName, StringComparison.OrdinalIgnoreCase),
        _ => t.IsPrimary,
    };

    private void Layout()
    {
        _taskbars = TaskbarLocator.Enumerate();
        var wanted = _settings.ShowTaskbarStrip ? _taskbars.Where(Selected).ToList() : new List<Taskbar>();

        bool sameHandles = _taskbarHandles.Length == wanted.Count;
        if (sameHandles)
            for (int i = 0; i < wanted.Count; i++)
                if (_taskbarHandles[i] != wanted[i].Handle) { sameHandles = false; break; }
        if (!sameHandles) _taskbarHandles = wanted.Select(t => t.Handle).ToArray();

        foreach (var h in _strips.Keys.Where(h => wanted.All(t => t.Handle != h)).ToList())
        {
            _strips[h].Destroy();
            _strips.Remove(h);
        }

        foreach (var t in wanted)
        {
            if (!_strips.TryGetValue(t.Handle, out var strip) || !strip.IsAlive)
            {
                strip?.Destroy();
                _strips.Remove(t.Handle);
                try { strip = new Strip(this, t); }
                catch (System.ComponentModel.Win32Exception e)
                {
                    if (_refused.Add(t.Handle))
                        Program.Log($"strip refused on {t.DeviceName}: {e.NativeErrorCode}");
                    continue;
                }
                _refused.Remove(t.Handle);
                _strips[t.Handle] = strip;
            }
            _anchors.TryGetValue(t.Handle, out var anchor);
            strip.Update(_anchors.ContainsKey(t.Handle) ? anchor : null);
        }
    }

    private void Rebuild()
    {
        _refused.Clear();
        _anchors = new();
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _tooltip.Hide();
        _flyout.Hide();
        _tray.ReAddAfterExplorerRestart();
        Layout();
        TriggerAnchorScan();
    }

    public void ShowTip(IReadOnlyList<string> lines, int centerX, RECT taskbar)
    {
        if (_flyout.IsVisible) { _tooltip.Hide(); return; }
        var screen = Monitors.Bounds(taskbar);
        bool above = taskbar.Top > screen.Top + screen.Height / 2;
        float scale = MathF.Max(1f, taskbar.Height / 48f);
        int gap = (int)(8 * scale);
        _tooltip.Show(lines, centerX, above ? taskbar.Top - gap : taskbar.Bottom + gap, above, scale, _light, screen);
    }

    public void HideTip() => _tooltip.Hide();

    private void ApplyMenuTheme()
    {
        try
        {
            Native.SetPreferredAppMode(_light ? 3 : 2);
            Native.FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
    }

    public void ShowMenu()
    {
        _tooltip.Hide();
        _flyout.Hide();

        var menu = Native.CreatePopupMenu();
        var styleMenu = Native.CreatePopupMenu();
        var layoutMenu = Native.CreatePopupMenu();
        var bucketMenu = Native.CreatePopupMenu();
        var monitorMenu = Native.CreatePopupMenu();
        var bucketCommands = new Dictionary<int, (string ProviderKey, string? BucketId)>();
        try
        {
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdOpen, "Open Bar Tab");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdRefresh, "Refresh now");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdSettings, "Settings");
            Native.AppendMenuW(menu, Native.MF_SEPARATOR, UIntPtr.Zero, null);

            Native.AppendMenuW(styleMenu, Native.MF_STRING, (UIntPtr)(CmdStyleFirst + (int)TaskbarStyle.Ring), "Ring");
            Native.AppendMenuW(styleMenu, Native.MF_STRING, (UIntPtr)(CmdStyleFirst + (int)TaskbarStyle.Number), "Number");
            Native.AppendMenuW(styleMenu, Native.MF_STRING, (UIntPtr)(CmdStyleFirst + (int)TaskbarStyle.Percentage), "Percentage");
            Native.AppendMenuW(styleMenu, Native.MF_STRING, (UIntPtr)(CmdStyleFirst + (int)TaskbarStyle.Bar), "Bar");
            Native.CheckMenuRadioItem(styleMenu, CmdStyleFirst, CmdStyleFirst + 3, (uint)(CmdStyleFirst + (int)_settings.TaskbarStyle), Native.MF_BYCOMMAND);
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)styleMenu, "Style");

            Native.AppendMenuW(layoutMenu, Native.MF_STRING, (UIntPtr)(CmdLayoutFirst + (int)StripLayout.SideBySide), "Side by side");
            Native.AppendMenuW(layoutMenu, Native.MF_STRING, (UIntPtr)(CmdLayoutFirst + (int)StripLayout.Stacked), "Stacked");
            Native.CheckMenuRadioItem(layoutMenu, CmdLayoutFirst, CmdLayoutFirst + 1, (uint)(CmdLayoutFirst + (int)_settings.StripLayout), Native.MF_BYCOMMAND);
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)layoutMenu, "Layout");

            // Per-provider taskbar bucket selector (only providers with multiple windows or an existing override).
            int nextBucketCmd = CmdBucketFirst;
            var multiProviders = _snapshots.Where(s => s.Windows.Count > 1 || _settings.GetSelectedBucket(s.Key) is not null).ToList();
            if (multiProviders.Count > 0)
            {
                foreach (var snap in multiProviders)
                {
                    var sub = Native.CreatePopupMenu();
                    int firstId = nextBucketCmd;
                    string? selId = _settings.GetSelectedBucket(snap.Key);
                    int checkedId = firstId;

                    Native.AppendMenuW(sub, Native.MF_STRING, (UIntPtr)nextBucketCmd, "Auto");
                    bucketCommands[nextBucketCmd++] = (snap.Key, null);

                    foreach (var w in snap.Windows)
                    {
                        int id = nextBucketCmd++;
                        Native.AppendMenuW(sub, Native.MF_STRING, (UIntPtr)id, w.Label.Replace("&", "&&"));
                        bucketCommands[id] = (snap.Key, w.Id);
                        if (string.Equals(selId, w.Id, StringComparison.OrdinalIgnoreCase))
                            checkedId = id;
                    }
                    Native.CheckMenuRadioItem(sub, (uint)firstId, (uint)(nextBucketCmd - 1), (uint)checkedId, Native.MF_BYCOMMAND);
                    Native.AppendMenuW(bucketMenu, Native.MF_POPUP, (UIntPtr)(ulong)sub, snap.Name.Replace("&", "&&"));
                }
                Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)bucketMenu, "Taskbar bucket");
            }
            else
            {
                Native.DestroyMenu(bucketMenu);
                bucketMenu = IntPtr.Zero;
            }

            var monitors = _taskbars.ToList();
            Native.AppendMenuW(monitorMenu, Native.MF_STRING, (UIntPtr)CmdMonitorAll, "All monitors");
            for (int i = 0; i < monitors.Count; i++)
            {
                string label = monitors[i].IsPrimary ? "Main monitor" : $"Display {DisplayNumber(monitors[i].DeviceName)}";
                Native.AppendMenuW(monitorMenu, Native.MF_STRING, (UIntPtr)(CmdMonitorFirst + i), label);
            }
            uint selectedMon = _settings.Monitor == Settings.AllMonitors
                ? (uint)CmdMonitorAll
                : (uint)(CmdMonitorFirst + Math.Max(0, monitors.FindIndex(Selected)));
            Native.CheckMenuRadioItem(monitorMenu, CmdMonitorAll, (uint)(CmdMonitorFirst + Math.Max(0, monitors.Count - 1)), selectedMon, Native.MF_BYCOMMAND);
            Native.AppendMenuW(menu, Native.MF_POPUP, (UIntPtr)(ulong)monitorMenu, "Show on");

            // Never use menu checkboxes; use On/Off labels.
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdStrip, $"Taskbar strip: {(_settings.ShowTaskbarStrip ? "On" : "Off")}");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdTray, $"System tray icon: {(_settings.ShowTrayIcon ? "On" : "Off")}");
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdStartup, $"Start with Windows: {(StartupEnabled() ? "On" : "Off")}");
            Native.AppendMenuW(menu, Native.MF_SEPARATOR, UIntPtr.Zero, null);
            Native.AppendMenuW(menu, Native.MF_STRING, (UIntPtr)CmdExit, "Quit");

            Native.GetCursorPos(out POINT pt);
            Native.SetForegroundWindow(Handle);
            int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN,
                pt.X, pt.Y, Handle, IntPtr.Zero);
            Native.PostMessageW(Handle, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdOpen:
                    var primary = _taskbars.FirstOrDefault(t => t.IsPrimary) ?? _taskbars.FirstOrDefault();
                    if (primary is not null && _strips.TryGetValue(primary.Handle, out var s) && s.IsAlive)
                        ToggleFlyoutFromStrip(s.Handle, primary.Handle);
                    else
                        ToggleFlyoutFromTray();
                    break;
                case CmdRefresh:
                    _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: true);
                    break;
                case CmdSettings:
                    OpenSettingsFlyout();
                    break;
                case CmdStrip:
                    ApplyToggle("strip");
                    break;
                case CmdTray:
                    ApplyToggle("tray");
                    break;
                case CmdStartup:
                    ApplyToggle("startup");
                    break;
                case CmdExit:
                    Program.Log("exit: menu Exit");
                    Native.PostQuitMessage(0);
                    break;
                case >= CmdStyleFirst and <= CmdStyleFirst + 3:
                    _settings.TaskbarStyle = (TaskbarStyle)(cmd - CmdStyleFirst);
                    _settings.Save();
                    OnUsageChanged();
                    break;
                case >= CmdLayoutFirst and <= CmdLayoutFirst + 1:
                    _settings.StripLayout = (StripLayout)(cmd - CmdLayoutFirst);
                    _settings.Save();
                    OnUsageChanged();
                    break;
                case >= CmdBucketFirst when bucketCommands.TryGetValue(cmd, out var pick):
                    _settings.SetSelectedBucket(pick.ProviderKey, pick.BucketId);
                    _settings.Save();
                    OnUsageChanged();
                    break;
                case CmdMonitorAll:
                    _settings.Monitor = Settings.AllMonitors;
                    _settings.Save();
                    Layout();
                    TriggerAnchorScan();
                    break;
                case >= CmdMonitorFirst:
                    int idx = cmd - CmdMonitorFirst;
                    if (idx >= 0 && idx < monitors.Count)
                    {
                        _settings.Monitor = monitors[idx].IsPrimary ? Settings.PrimaryMonitor : monitors[idx].DeviceName;
                        _settings.Save();
                        Layout();
                        TriggerAnchorScan();
                    }
                    break;
            }
        }
        finally
        {
            Native.DestroyMenu(menu);
        }
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == UiContext.WM_RUN) { _ui.Drain(); return IntPtr.Zero; }
        if (msg == TrayIcon.CallbackMessage)
        {
            int ev = (int)lParam & 0xFFFF;
            if (ev == Native.WM_LBUTTONUP) ToggleFlyoutFromTray();
            else if (ev == Native.WM_RBUTTONUP) ShowMenu();
            return IntPtr.Zero;
        }
        if (msg == (uint)_taskbarCreated) { Rebuild(); return IntPtr.Zero; }
        if (msg == (uint)_shellHook)
        {
            int code = (int)wParam & 0x7FFF;
            if (code is Native.HSHELL_WINDOWCREATED or Native.HSHELL_WINDOWDESTROYED or Native.HSHELL_WINDOWREPLACED or Native.HSHELL_MONITORCHANGED)
                ScheduleAnchorScan();
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case Native.WM_TIMER:
                switch ((int)wParam)
                {
                    case TimerLayout:
                        if (!Paused) Layout();
                        break;
                    case TimerOpenRefresh:
                        if (_flyout.IsVisible && !Paused)
                            _ = _usage.RefreshAllAsync(_settings, force: false, allowAlerts: true);
                        break;
                    case TimerBgRefresh:
                        if (_settings.BackgroundRefresh && !Paused)
                            _ = _usage.RefreshAllAsync(_settings, force: true, allowAlerts: true);
                        break;
                    case TimerAnchorScan:
                        Native.KillTimer(Handle, (UIntPtr)TimerAnchorScan);
                        TriggerAnchorScan();
                        break;
                    case TimerUpdateCheck:
                        _ = MaybeCheckForUpdatesAsync();
                        break;
                    case TimerT3Retry:
                        // T3 Code is often opened after Bar Tab, and its accounts can't be read without it.
                        if (_settings.UseT3CodeSource && _settings.BackgroundRefresh && !Paused && _usage.T3Error is not null)
                            _ = _usage.RetryT3Async(_settings);
                        break;
                }
                return IntPtr.Zero;

            case Native.WM_SETTINGCHANGE:
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED:
                bool light = DrawingUtils.TaskbarIsLight();
                if (light != _light)
                {
                    _light = light;
                    ApplyMenuTheme();
                    Layout();
                }
                if (_flyout.IsVisible) _flyout.UpdateState(BuildFlyoutState(), _light);
                return IntPtr.Zero;

            case Native.WM_DISPLAYCHANGE:
                Layout();
                ScheduleAnchorScan();
                return IntPtr.Zero;

            case Native.WM_WTSSESSION_CHANGE:
                if ((int)wParam == Native.WTS_SESSION_LOCK) SetPause(locked: true, displayOff: _displayOff);
                else if ((int)wParam == Native.WTS_SESSION_UNLOCK) SetPause(locked: false, displayOff: _displayOff);
                return IntPtr.Zero;

            case Native.WM_POWERBROADCAST:
                if ((int)wParam == Native.PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                {
                    int state = Marshal.ReadInt32(lParam, 20); // POWERBROADCAST_SETTING.Data
                    SetPause(locked: _locked, displayOff: state == 0);
                }
                else if ((int)wParam is Native.PBT_APMRESUMESUSPEND or Native.PBT_APMRESUMEAUTOMATIC)
                {
                    SetPause(locked: false, displayOff: false);
                }
                return IntPtr.Zero;

            case Native.WM_CLOSE:
                Program.Log("exit: WM_CLOSE");
                Native.PostQuitMessage(0);
                return IntPtr.Zero;

            case Native.WM_ENDSESSION:
                // wParam is FALSE when the shutdown or logoff was cancelled; keep running then.
                if (wParam == IntPtr.Zero) return IntPtr.Zero;
                Program.Log("exit: WM_ENDSESSION");
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return null;
    }

    private void SetPause(bool locked, bool displayOff)
    {
        bool wasPaused = Paused;
        _locked = locked;
        _displayOff = displayOff;
        if (Paused == wasPaused) return;
        if (Paused)
        {
            _tooltip.Hide();
            _flyout.Hide();
            _alert.Hide();
            if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerBgRefresh);
        }
        else
        {
            ConfigureBackgroundTimer();
            Layout();
            TriggerAnchorScan();
            if (_settings.BackgroundRefresh)
                _ = _usage.RefreshAllAsync(_settings, force: false, allowAlerts: true);
        }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    private static int DisplayNumber(string deviceName)
    {
        string digits = new(deviceName.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out int n) ? n : 0;
    }

    public static bool StartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunValue, false);
    }

    public void Dispose()
    {
        _exiting = true;
        _anchorTimer.Dispose();
        _usage.Dispose();
        _tray.Dispose();
        if (_powerNotify != IntPtr.Zero) Native.UnregisterPowerSettingNotification(_powerNotify);
        if (_wtsRegistered && Handle != IntPtr.Zero) Native.WTSUnRegisterSessionNotification(Handle);
        if (_shellHookRegistered && Handle != IntPtr.Zero) Native.DeregisterShellHookWindow(Handle);
        if (Handle != IntPtr.Zero)
            foreach (int id in new[] { TimerLayout, TimerOpenRefresh, TimerBgRefresh, TimerAnchorScan, TimerUpdateCheck, TimerT3Retry })
                Native.KillTimer(Handle, (UIntPtr)id);
        foreach (var s in _strips.Values) s.Destroy();
        _strips.Clear();
        _flyout.DestroyHandle();
        _alert.DestroyHandle();
        _tooltip.DestroyHandle();
        DestroyHandle();
    }

    private sealed class Strip : Win32Window
    {
        private readonly Controller _owner;
        private readonly Taskbar _taskbar;
        private List<StripCell> _cells = new();
        private (int Version, TaskbarStyle Style, StripLayout Layout, DisplayMagnitude Mag, bool Light, int Height, int Hover) _rendered = (-1, default, default, default, false, 0, -1);
        private int _hover = -1, _pressIndex = -1, _dragTarget = -1, _width, _x = int.MinValue, _lastTrayLeft = int.MinValue;
        private POINT _pressPt;
        private bool _tracking, _visible, _dragging;

        public Strip(Controller owner, Taskbar taskbar)
        {
            _owner = owner;
            _taskbar = taskbar;
            Create("BarTabStrip", "BarTabStrip", Native.WS_CHILD | Native.WS_CLIPSIBLINGS,
                Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW, taskbar.Handle, Native.CS_DBLCLKS);
        }

        public bool IsAlive => Handle != IntPtr.Zero && Native.IsWindow(Handle) && Native.IsWindow(_taskbar.Handle);

        public void Update(Anchor? anchor)
        {
            if (!Native.GetWindowRect(_taskbar.Handle, out RECT tb) || tb.Height <= 0 || tb.Height > tb.Width) { Hide(); return; }

            int trayLeft = int.MaxValue;
            if (_taskbar.IsPrimary &&
                Native.FindWindowExW(_taskbar.Handle, IntPtr.Zero, "TrayNotifyWnd", null) is var tray && tray != IntPtr.Zero &&
                Native.GetWindowRect(tray, out RECT tr))
            {
                trayLeft = tr.Left;
                if (trayLeft != _lastTrayLeft)
                {
                    if (_lastTrayLeft != int.MinValue) _owner.ScheduleAnchorScan(250);
                    _lastTrayLeft = trayLeft;
                }
            }

            int right, left;
            if (anchor is Anchor a) { right = Math.Min(a.Right, trayLeft); left = a.Left; }
            else if (trayLeft != int.MaxValue) { right = trayLeft; left = tb.Left; }
            else { right = tb.Right - (int)(120 * tb.Height / 48f); left = tb.Left; }

            // Coexist cleanly with Juice Bar: if JuiceBarStrip is visible on this taskbar, dock to its left.
            float scale = MathF.Max(1f, tb.Height / 48f);
            IntPtr sibling = Native.FindWindowExW(_taskbar.Handle, IntPtr.Zero, "JuiceBarStrip", null);
            if (sibling != IntPtr.Zero && Native.IsWindowVisible(sibling) &&
                Native.GetWindowRect(sibling, out RECT sr) && sr.Width > 0 && sr.Left > tb.Left)
            {
                right = Math.Min(right, sr.Left - (int)(4 * scale));
            }

            var providers = _owner.Visible;
            bool contentChanged = _rendered.Version != _owner.DataVersion ||
                _rendered.Style != _owner.Settings.TaskbarStyle ||
                _rendered.Layout != _owner.Settings.StripLayout ||
                _rendered.Mag != _owner.Settings.Magnitude;
            if (_dragging) _hover = _dragTarget;
            else if (contentChanged) _hover = -1;

            var key = (_owner.DataVersion, _owner.Settings.TaskbarStyle, _owner.Settings.StripLayout, _owner.Settings.Magnitude, _owner.Light, tb.Height, _hover);
            Bitmap? fresh = null;
            List<StripCell>? freshCells = null;
            if (key != _rendered)
            {
                var r = StripRenderer.Render(providers, key.Item2, key.Item3, key.Item4, _owner.Settings, tb.Height, key.Item5, _hover);
                fresh = r.Bitmap;
                freshCells = r.Cells;
            }

            int width = fresh?.Width ?? _width;
            int x = right - tb.Left - width - (int)(2 * scale);
            if (x + tb.Left < left + (int)(4 * scale))
            {
                fresh?.Dispose();
                Hide();
                return;
            }

            if (fresh is not null)
            {
                using (fresh)
                {
                    _cells = freshCells!;
                    _width = width;
                    _rendered = key;
                    if (x != _x || !_visible)
                    {
                        Native.SetWindowPos(Handle, IntPtr.Zero, x, 0, _width, tb.Height, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
                        _x = x;
                    }
                    Layered.Apply(Handle, fresh, null);
                }
            }

            if (x != _x || !_visible || Native.GetWindow(_taskbar.Handle, Native.GW_CHILD) != Handle)
            {
                Native.SetWindowPos(Handle, IntPtr.Zero, x, 0, _width, tb.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                _x = x;
                _visible = true;
            }
        }

        private void Hide()
        {
            if (_hover >= 0) { _hover = -1; _owner.HideTip(); }
            _pressIndex = -1;
            _dragging = false;
            _tracking = false;
            if (!_visible) return;
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
            _visible = false;
            _x = int.MinValue;
        }

        public void Destroy() => DestroyHandle();
        private void RefreshVisual() => Update(_owner._anchors.TryGetValue(_taskbar.Handle, out var a) ? a : null);
        private int HitTest(int x, int y)
        {
            int index = _cells.FindIndex(c => c.Bounds.Contains(x, y));
            if (index >= 0) return index;
            // Between stacked rows, fall back to the nearest cell in that column.
            return _cells.Select((c, i) => (c, i))
                .Where(t => x >= t.c.Bounds.Left && x < t.c.Bounds.Right)
                .OrderBy(t => Math.Abs(y - (t.c.Bounds.Top + t.c.Bounds.Height / 2)))
                .Select(t => t.i)
                .DefaultIfEmpty(-1)
                .First();
        }

        private bool PastCellMidpoint(int x, int y, Rectangle targetBounds, int from, int to)
        {
            var cur = _cells[from].Bounds;
            if (cur.Left == targetBounds.Left)
                return to < from ? y <= targetBounds.Top + targetBounds.Height / 2 : y >= targetBounds.Top + targetBounds.Height / 2;
            return to < from ? x <= targetBounds.Left + targetBounds.Width / 2 : x >= targetBounds.Left + targetBounds.Width / 2;
        }

        private void SetHover(int index)
        {
            if (index == _hover) return;
            _hover = index;
            RefreshVisual();
            if (!_visible || _hover < 0 || _hover >= _cells.Count) { _owner.HideTip(); return; }
            var cell = _cells[_hover];
            Native.GetWindowRect(_taskbar.Handle, out RECT tb);
            Native.GetWindowRect(Handle, out RECT me);
            _owner.ShowTip(_owner.DescribeForTooltip(cell.Provider), me.Left + cell.Bounds.X + cell.Bounds.Width / 2, tb);
        }

        protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    return Native.MA_NOACTIVATE;
                case Native.WM_LBUTTONDOWN:
                    int dx = (short)(lParam.ToInt64() & 0xFFFF), dy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    int down = HitTest(dx, dy);
                    if (down >= 0)
                    {
                        _pressIndex = down;
                        _dragTarget = down;
                        _pressPt = new POINT { X = dx, Y = dy };
                        _dragging = false;
                        Native.SetCapture(Handle);
                    }
                    return IntPtr.Zero;
                case Native.WM_LBUTTONUP:
                    if (_pressIndex >= 0)
                    {
                        bool wasDragging = _dragging;
                        _pressIndex = -1;
                        _dragging = false;
                        Native.ReleaseCapture();
                        if (wasDragging) _owner.SaveOrder();
                        else _owner.ToggleFlyoutFromStrip(Handle, _taskbar.Handle);
                    }
                    return IntPtr.Zero;
                case Native.WM_CAPTURECHANGED:
                    if (_pressIndex >= 0)
                    {
                        bool wasDragging = _dragging;
                        _pressIndex = -1;
                        _dragging = false;
                        if (wasDragging) _owner.SaveOrder();
                    }
                    return IntPtr.Zero;
                case Native.WM_MOUSEMOVE:
                    if (!_tracking)
                    {
                        var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = Handle };
                        _tracking = Native.TrackMouseEvent(ref tme);
                    }
                    int mx = (short)(lParam.ToInt64() & 0xFFFF), my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (_pressIndex >= 0 && _pressIndex < _cells.Count && _cells[_pressIndex].Provider is not null)
                    {
                        float s = Math.Max(1, _rendered.Height) / 48f;
                        if (!_dragging && (Math.Abs(mx - _pressPt.X) >= 6 * s || Math.Abs(my - _pressPt.Y) >= 6 * s))
                        {
                            _dragging = true;
                            _owner.HideTip();
                        }
                        if (_dragging)
                        {
                            int target = HitTest(mx, my);
                            if (target >= 0 && target < _cells.Count && _cells[target].Provider is not null &&
                                target != _dragTarget && PastCellMidpoint(mx, my, _cells[target].Bounds, _dragTarget, target))
                            {
                                int from = _dragTarget;
                                _dragTarget = target;
                                _hover = target;
                                _owner.ReorderVisible(from, target);
                            }
                        }
                        return IntPtr.Zero;
                    }
                    SetHover(HitTest(mx, my));
                    return IntPtr.Zero;
                case Native.WM_MOUSELEAVE:
                    _tracking = false;
                    if (_pressIndex < 0) SetHover(-1);
                    return IntPtr.Zero;
                case Native.WM_RBUTTONUP:
                    _owner.ShowMenu();
                    return IntPtr.Zero;
            }
            return null;
        }
    }
}
