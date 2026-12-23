using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BarTab;

internal enum FlyoutTab
{
    Usage,
    SettingsGeneral,
    SettingsProviders,
    SettingsAlerts,
}

internal sealed record FlyoutHit(Rectangle Bounds, string Action, string? Arg = null);

internal sealed record FlyoutState(
    FlyoutTab Tab,
    IReadOnlyList<ProviderSnapshot> Snapshots,
    IReadOnlyList<(string Key, ProviderKind Kind, string Name)> ConfigurableProviders,
    Settings Settings,
    bool StartupEnabled,
    UpdateInfo? Update,
    DateTimeOffset Now,
    string? ConfirmResetKey = null,
    Func<string, bool>? IsConsumingReset = null,
    Func<string, bool>? HasApiKey = null,
    bool DiagnosticsCopied = false,
    bool Updating = false);

internal sealed class FlyoutPanel : Win32Window
{
    public event Action<string, string?>? ActionInvoked;
    public event Action? Closed;

    private bool _visible;
    private bool _acrylicActive;
    private Bitmap? _backBuffer;
    private FlyoutState? _state;
    private List<FlyoutHit> _hits = new();
    private string? _hoverKey;
    private int _scrollY;
    private int _maxScrollY;
    private float _scale = 1f;
    private bool _light;
    private int _anchorX, _anchorY;
    private bool _above;
    private RECT _bounds;
    private bool _tracking;
    private long _lastHideTick;

    public bool IsVisible => _visible;
    public FlyoutTab CurrentTab { get; set; } = FlyoutTab.Usage;
    public bool RecentlyClosed => Environment.TickCount64 - _lastHideTick < 220;

    // WS_THICKFRAME keeps the DWM frame active so Windows 11 Transient Acrylic + native
    // rounded corners + drop shadow render properly; WM_NCCALCSIZE/WM_NCHITTEST keep it frameless.
    public FlyoutPanel(IntPtr owner) =>
        Create("BarTabFlyout", "BarTabFlyout", Native.WS_POPUP | Native.WS_THICKFRAME,
            Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW, owner);

    public void Show(FlyoutState state, int anchorRightX, int edgeY, bool above, float scale, bool light, RECT bounds)
    {
        _state = state;
        _scale = scale;
        _light = light;
        _anchorX = anchorRightX;
        _anchorY = edgeY;
        _above = above;
        _bounds = bounds;
        _scrollY = 0;
        _hoverKey = null;
        ApplyBackdrop();
        Redraw(reposition: true);
        if (!_visible)
        {
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
            Native.SetForegroundWindow(Handle);
            _visible = true;
        }
    }

    public void UpdateState(FlyoutState state, bool light)
    {
        _state = state;
        _light = light;
        if (_visible)
        {
            ApplyBackdrop();
            Redraw(reposition: true);
        }
    }

    private void ApplyBackdrop()
    {
        bool wantAcrylic = DrawingUtils.TransparencyEnabled();
        _acrylicActive = DrawingUtils.ApplyDwmBackdrop(Handle, _light, wantAcrylic);
    }

    public void Hide()
    {
        if (!_visible) return;
        _tracking = false;
        _hoverKey = null;
        _lastHideTick = Environment.TickCount64;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
        Closed?.Invoke();
    }

    public new void DestroyHandle()
    {
        _backBuffer?.Dispose();
        _backBuffer = null;
        base.DestroyHandle();
    }

    private void Redraw(bool reposition)
    {
        if (_state is null) return;
        int maxH = Math.Min((int)(620 * _scale), Math.Max(300, _bounds.Height - (int)(64 * _scale)));
        var (bmp, hits, contentH) = Render(_state, _scale, _light, maxH, _scrollY, _hoverKey, _acrylicActive);
        _backBuffer?.Dispose();
        _backBuffer = bmp;
        _hits = hits;
        _maxScrollY = Math.Max(0, contentH - bmp.Height);
        if (_scrollY > _maxScrollY) _scrollY = _maxScrollY;

        if (reposition)
        {
            int margin = (int)(8 * _scale);
            int maxX = Math.Max(_bounds.Left + margin, _bounds.Right - bmp.Width - margin);
            int maxY = Math.Max(_bounds.Top + margin, _bounds.Bottom - bmp.Height - margin);
            int x = Math.Clamp(_anchorX - bmp.Width, _bounds.Left + margin, maxX);
            int y = Math.Clamp(_above ? _anchorY - bmp.Height : _anchorY, _bounds.Top + margin, maxY);
            Native.SetWindowPos(Handle, new IntPtr(-1), x, y, bmp.Width, bmp.Height, Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
        }
        else
        {
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, bmp.Width, bmp.Height,
                Native.SWP_NOMOVE | Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
        }
        Native.InvalidateRect(Handle, IntPtr.Zero, false);
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_NCCALCSIZE:
                if (wParam != IntPtr.Zero) return IntPtr.Zero;
                break;
            case Native.WM_NCHITTEST:
                return (IntPtr)Native.HTCLIENT;
            case Native.WM_ERASEBKGND:
                return (IntPtr)1;
            case Native.WM_PAINT:
                IntPtr hdc = Native.BeginPaint(Handle, out PAINTSTRUCT ps);
                try
                {
                    if (_backBuffer is not null)
                        Layered.BlitPremultiplied(hdc, _backBuffer);
                }
                finally { Native.EndPaint(Handle, ref ps); }
                return IntPtr.Zero;
            case Native.WM_ACTIVATE:
                if (((int)wParam & 0xFFFF) == Native.WA_INACTIVE)
                    Hide();
                return IntPtr.Zero;
            case Native.WM_KEYDOWN:
                int vk = (int)wParam;
                if (vk == Native.VK_ESCAPE)
                {
                    if (CurrentTab != FlyoutTab.Usage)
                        ActionInvoked?.Invoke("tab", "usage");
                    else
                        Hide();
                    return IntPtr.Zero;
                }
                if (vk == Native.VK_OEM_COMMA && (Native.GetKeyState(Native.VK_CONTROL) & 0x8000) != 0)
                {
                    ActionInvoked?.Invoke("tab", CurrentTab == FlyoutTab.Usage ? "general" : "usage");
                    return IntPtr.Zero;
                }
                break;
            case Native.WM_MOUSEWHEEL:
                if (_maxScrollY > 0)
                {
                    short delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    int step = (int)(36 * _scale);
                    int next = Math.Clamp(_scrollY - Math.Sign(delta) * step, 0, _maxScrollY);
                    if (next != _scrollY)
                    {
                        _scrollY = next;
                        Redraw(reposition: false);
                    }
                }
                return IntPtr.Zero;
            case Native.WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = Handle };
                    _tracking = Native.TrackMouseEvent(ref tme);
                }
                int mx = (short)(lParam.ToInt64() & 0xFFFF);
                int my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                var hit = HitAt(mx, my);
                string? hk = hit is null ? null : HitKey(hit);
                Native.SetCursor(Native.LoadCursorW(IntPtr.Zero, hit is not null ? Native.IDC_HAND : Native.IDC_ARROW));
                if (hk != _hoverKey)
                {
                    _hoverKey = hk;
                    Redraw(reposition: false);
                }
                return IntPtr.Zero;
            case Native.WM_MOUSELEAVE:
                _tracking = false;
                if (_hoverKey is not null)
                {
                    _hoverKey = null;
                    Redraw(reposition: false);
                }
                return IntPtr.Zero;
            case Native.WM_LBUTTONUP:
                int cx = (short)(lParam.ToInt64() & 0xFFFF);
                int cy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (HitAt(cx, cy) is FlyoutHit clicked)
                    ActionInvoked?.Invoke(clicked.Action, clicked.Arg);
                return IntPtr.Zero;
        }
        return null;
    }

    private FlyoutHit? HitAt(int x, int y)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
            if (_hits[i].Bounds.Contains(x, y)) return _hits[i];
        return null;
    }

    private static string HitKey(FlyoutHit h) => h.Arg is null ? h.Action : $"{h.Action}:{h.Arg}";

    // Pure renderer used by both the live DWM Acrylic window and `--render` screenshot export.
    public static (Bitmap Bitmap, List<FlyoutHit> Hits, int ContentHeight) Render(
        FlyoutState state,
        float scale,
        bool light,
        int maxHeight,
        int scrollY = 0,
        string? hoverKey = null,
        bool acrylic = false)
    {
        int w = (int)MathF.Round(356f * scale);
        int headerH = (int)MathF.Round(46f * scale);
        int pad = (int)MathF.Round(12f * scale);
        int innerW = w - pad * 2;

        // First compute total content height cleanly.
        int bodyH = MeasureBodyHeight(state, scale);
        int totalH = headerH + bodyH + pad;
        int actualH = Math.Min(maxHeight, Math.Max((int)(140 * scale), totalH));
        int clampedScroll = Math.Clamp(scrollY, 0, Math.Max(0, totalH - actualH));

        var bmp = new Bitmap(w, actualH, PixelFormat.Format32bppPArgb);
        var hits = new List<FlyoutHit>();

        // When DWM Acrylic is active, transparent background pixels reveal the native Windows 11 frosted glass,
        // and cards sit on translucent Fluent layers so content stays crisp over any wallpaper or window.
        Color bg = acrylic
            ? Color.Transparent
            : (light ? Color.FromArgb(245, 245, 247) : Color.FromArgb(32, 32, 36));
        Color cardBg = acrylic
            ? (light ? Color.FromArgb(172, 255, 255, 255) : Color.FromArgb(110, 44, 44, 50))
            : (light ? Color.FromArgb(255, 255, 255) : Color.FromArgb(43, 43, 48));
        Color border = light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(46, 255, 255, 255);
        Color divider = light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
        Color fg = light ? Color.FromArgb(24, 24, 24) : Color.FromArgb(248, 248, 248);
        Color muted = light ? Color.FromArgb(90, 90, 96) : Color.FromArgb(182, 182, 188);
        Color hoverFill = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);
        Color accent = DrawingUtils.AccentColor(light);

        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        float panelR = 8f * scale;
        if (!acrylic)
            DrawingUtils.FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, actualH - 1f), panelR, bg);

        using var titleFont = new Font(DrawingUtils.SemiboldFamilyName, 14f * scale, GraphicsUnit.Pixel);
        using var semibold13 = new Font(DrawingUtils.SemiboldFamilyName, 13f * scale, GraphicsUnit.Pixel);
        using var semibold12 = new Font(DrawingUtils.SemiboldFamilyName, 12f * scale, GraphicsUnit.Pixel);
        using var semibold11 = new Font(DrawingUtils.SemiboldFamilyName, 11f * scale, GraphicsUnit.Pixel);
        using var regular12 = new Font(DrawingUtils.TextFamilyName, 12f * scale, GraphicsUnit.Pixel);
        using var regular11 = new Font(DrawingUtils.TextFamilyName, 11f * scale, GraphicsUnit.Pixel);
        using var glyphFont = new Font(DrawingUtils.GlyphFamilyName, 13f * scale, GraphicsUnit.Pixel);

        using var fmtLeft = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        using var fmtRight = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        using var fmtCenter = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };

        using var fgBrush = new SolidBrush(fg);
        using var mutedBrush = new SolidBrush(muted);
        using var divPen = new Pen(divider, 1f);

        // Header
        bool inSettings = state.Tab != FlyoutTab.Usage;
        int btnSz = (int)MathF.Round(28f * scale);
        int btnY = (headerH - btnSz) / 2;

        if (!inSettings)
        {
            float markSz = 18f * scale;
            DrawingUtils.DrawAppMark(g, new RectangleF(pad, (headerH - markSz) / 2f, markSz, markSz), light, muted: false);
            g.DrawString("Bar Tab", titleFont, fgBrush, new RectangleF(pad + markSz + 8 * scale, 0, 140 * scale, headerH), fmtLeft);
        }
        else
        {
            var backRect = new Rectangle(pad, btnY, btnSz, btnSz);
            DrawIconButton(g, backRect, "\uE72B", glyphFont, fgBrush, hoverFill, border, hoverKey == "tab:usage", scale);
            hits.Add(new FlyoutHit(backRect, "tab", "usage"));
            g.DrawString("Settings", titleFont, fgBrush, new RectangleF(backRect.Right + 8 * scale, 0, 140 * scale, headerH), fmtLeft);
        }

        int rightX = w - pad;
        if (!inSettings)
        {
            var settingsRect = new Rectangle(rightX - btnSz, btnY, btnSz, btnSz);
            DrawIconButton(g, settingsRect, "\uE713", glyphFont, fgBrush, hoverFill, border, hoverKey == "tab:general", scale);
            hits.Add(new FlyoutHit(settingsRect, "tab", "general"));
            rightX = settingsRect.Left - (int)(6 * scale);

            var refreshRect = new Rectangle(rightX - btnSz, btnY, btnSz, btnSz);
            DrawIconButton(g, refreshRect, "\uE72C", glyphFont, fgBrush, hoverFill, border, hoverKey == "refresh", scale);
            hits.Add(new FlyoutHit(refreshRect, "refresh"));
            rightX = refreshRect.Left - (int)(6 * scale);

            if (state.Update is not null)
            {
                int updW = (int)MathF.Round((state.Updating ? 84f : 62f) * scale);
                var updRect = new Rectangle(rightX - updW, btnY, updW, btnSz);
                DrawButton(g, updRect, state.Updating ? "Updating..." : "Update", semibold11, accent, light ? Color.White : Color.FromArgb(18, 18, 18),
                    accent, hoverKey == "update", scale, solidAccent: true);
                hits.Add(new FlyoutHit(updRect, "update"));
            }
        }
        else
        {
            var closeRect = new Rectangle(rightX - btnSz, btnY, btnSz, btnSz);
            DrawIconButton(g, closeRect, "\uE711", glyphFont, fgBrush, hoverFill, border, hoverKey == "close", scale);
            hits.Add(new FlyoutHit(closeRect, "close"));
        }

        g.DrawLine(divPen, pad, headerH - 0.5f, w - pad, headerH - 0.5f);

        // Clip body area for smooth scrolling
        var bodyClip = new Rectangle(0, headerH, w, actualH - headerH);
        g.SetClip(bodyClip);

        float y = headerH + (int)(10 * scale) - clampedScroll;
        if (!inSettings)
        {
            DrawUsageBody(g, state, pad, innerW, ref y, scale, light, cardBg, border, divider, fg, muted, hoverFill, accent,
                semibold13, semibold12, semibold11, regular12, regular11, fmtLeft, fmtRight, fmtCenter,
                fgBrush, mutedBrush, bodyClip, hoverKey, hits);
        }
        else
        {
            DrawSettingsBody(g, state, pad, innerW, ref y, scale, light, cardBg, border, divider, fg, muted, hoverFill, accent,
                semibold12, semibold11, regular12, regular11, fmtLeft, fmtRight, fmtCenter,
                fgBrush, mutedBrush, bodyClip, hoverKey, hits);
        }

        g.ResetClip();

        // Scroll indicator bar if overflowing
        if (totalH > actualH)
        {
            float trackH = actualH - headerH - 12 * scale;
            float thumbH = MathF.Max(24 * scale, trackH * ((float)(actualH - headerH) / totalH));
            float ratio = (float)clampedScroll / Math.Max(1, totalH - actualH);
            float thumbY = headerH + 6 * scale + ratio * (trackH - thumbH);
            Color thumbCol = light ? Color.FromArgb(65, 0, 0, 0) : Color.FromArgb(80, 255, 255, 255);
            DrawingUtils.FillRoundRect(g, new RectangleF(w - 5 * scale, thumbY, 3 * scale, thumbH), 1.5f * scale, thumbCol);
        }

        // Crisp outer panel border when not using DWM's native rounded border
        if (!acrylic)
            DrawingUtils.DrawRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, actualH - 1f), panelR, border, 1f);
        return (bmp, hits, totalH);
    }

    private static int MeasureBodyHeight(FlyoutState state, float s)
    {
        int topPad = (int)(10 * s);
        if (state.Tab == FlyoutTab.Usage)
        {
            if (state.Snapshots.Count == 0)
                return topPad + (int)(76 * s);

            float h = topPad;
            for (int i = 0; i < state.Snapshots.Count; i++)
            {
                h += MeasureCardHeight(state.Snapshots[i], state.Settings, state.Now, s);
                if (i < state.Snapshots.Count - 1) h += 8 * s;
            }
            return (int)MathF.Ceiling(h);
        }

        float tabBarH = 30 * s + 12 * s;
        float rowH = 34 * s;
        return state.Tab switch
        {
            FlyoutTab.SettingsGeneral => (int)MathF.Ceiling(topPad + tabBarH + 12 * rowH + 10 * s + 34 * s),
            FlyoutTab.SettingsProviders => (int)MathF.Ceiling(topPad + tabBarH + MeasureProvidersHeight(state, s) + 12 * s),
            FlyoutTab.SettingsAlerts => (int)MathF.Ceiling(topPad + tabBarH + 8 * rowH + 12 * s),
            _ => (int)(260 * s),
        };
    }

    private static float MeasureProvidersHeight(FlyoutState state, float s)
    {
        if (state.ConfigurableProviders.Count == 0) return 38 * s;
        float h = 0;
        foreach (var (key, _, _) in state.ConfigurableProviders)
        {
            bool showBucket = ShouldShowBucketPicker(state, key, out _);
            h += (showBucket ? 64 * s : 34 * s) + 5 * s;
        }
        return h;
    }

    private static bool ShouldShowBucketPicker(FlyoutState state, string key, out ProviderSnapshot? snap)
    {
        snap = state.Snapshots.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (!state.Settings.IsEnabled(key)) return false;
        if (snap is not null && snap.Windows.Count > 1) return true;
        return state.Settings.GetSelectedBucket(key) is not null;
    }

    private static float MeasureCardHeight(ProviderSnapshot snap, Settings settings, DateTimeOffset now, float s)
    {
        float pad = 12 * s;
        float headerH = 22 * s;
        if (!snap.HasValidReading)
            return pad * 2 + headerH + 8 * s + 28 * s;

        float h = pad * 2 + headerH + 10 * s;
        for (int i = 0; i < snap.Windows.Count; i++)
        {
            bool hasReset = Formatters.FormatResetLine(snap.Windows[i], now, settings.Countdown) is not null;
            h += 16 * s + 4 * s + 6 * s + (hasReset ? 16 * s : 0);
            if (i < snap.Windows.Count - 1) h += 10 * s;
        }
        if (settings.ShowBankedResets && snap.BankedResets is not null)
        {
            bool showBtn = settings.AllowUseBankedResets && snap.BankedResets.CanConsume;
            h += 10 * s + (showBtn ? 24 * s : 16 * s);
        }
        if (snap.IsStale && !string.IsNullOrWhiteSpace(snap.FailureMessage))
            h += 10 * s + 24 * s;
        return h;
    }

    private static void DrawUsageBody(
        Graphics g, FlyoutState state, int pad, int innerW, ref float y, float s, bool light,
        Color cardBg, Color border, Color divider, Color fg, Color muted, Color hoverFill, Color accent,
        Font semibold13, Font semibold12, Font semibold11, Font regular12, Font regular11,
        StringFormat fmtLeft, StringFormat fmtRight, StringFormat fmtCenter,
        Brush fgBrush, Brush mutedBrush, Rectangle bodyClip, string? hoverKey, List<FlyoutHit> hits)
    {
        if (state.Snapshots.Count == 0)
        {
            var cardRect = new RectangleF(pad, y, innerW, 68 * s);
            DrawingUtils.FillRoundRect(g, cardRect, 6 * s, cardBg);
            DrawingUtils.DrawRoundRect(g, cardRect, 6 * s, border, 1f);
            g.DrawString("All providers turned off", regular12, mutedBrush,
                new RectangleF(cardRect.X + 12 * s, cardRect.Y + 10 * s, innerW - 24 * s, 18 * s), fmtLeft);
            var btn = new Rectangle((int)(cardRect.X + 12 * s), (int)(cardRect.Y + 34 * s), (int)(108 * s), (int)(24 * s));
            DrawButton(g, btn, "Open Settings", semibold11, hoverFill, fg, border, hoverKey == "tab:providers", s);
            AddClippedHit(hits, bodyClip, btn, "tab", "providers");
            y = cardRect.Bottom;
            return;
        }

        var dupIndex = new int[state.Snapshots.Count];
        foreach (var grp in state.Snapshots.Select((p, i) => (p.Kind, i)).GroupBy(x => x.Kind).Where(x => x.Count() > 1))
        {
            int n = 1;
            foreach (var (_, i) in grp) dupIndex[i] = n++;
        }

        Color trackCol = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255);
        Color badgeBg = light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
        Color staleColor = light ? Color.FromArgb(157, 93, 0) : Color.FromArgb(252, 225, 0);
        using var staleBrush = new SolidBrush(staleColor);
        using var divPen = new Pen(divider, 1f);

        for (int i = 0; i < state.Snapshots.Count; i++)
        {
            var snap = state.Snapshots[i];
            float cardH = MeasureCardHeight(snap, state.Settings, state.Now, s);
            var cardRect = new RectangleF(pad, y, innerW, cardH);

            if (cardRect.Bottom >= bodyClip.Top && cardRect.Top <= bodyClip.Bottom)
            {
                DrawingUtils.FillRoundRect(g, cardRect, 6 * s, cardBg);
                DrawingUtils.DrawRoundRect(g, cardRect, 6 * s, border, 1f);

                float cx = cardRect.X + 12 * s;
                float cy = cardRect.Y + 12 * s;
                float cw = cardRect.Width - 24 * s;

                // Card header
                float badgeSz = 19 * s;
                DrawingUtils.DrawProviderIcon(g, new RectangleF(cx, cy + 1.5f * s, badgeSz, badgeSz),
                    snap.Kind, 0, light, !snap.HasValidReading || snap.IsStale, s);

                float nameX = cx + badgeSz + 8 * s;
                var nameSz = g.MeasureString(snap.Name, semibold13, PointF.Empty, fmtLeft);
                g.DrawString(snap.Name, semibold13, fgBrush, new RectangleF(nameX, cy, nameSz.Width + 6 * s, 22 * s), fmtLeft);

                if (!string.IsNullOrWhiteSpace(snap.Plan))
                {
                    var planSz = g.MeasureString(snap.Plan, semibold11, PointF.Empty, fmtLeft);
                    float px = nameX + nameSz.Width + 8 * s;
                    var planRect = new RectangleF(px, cy + 3 * s, planSz.Width + 10 * s, 16 * s);
                    DrawingUtils.FillRoundRect(g, planRect, 4 * s, badgeBg);
                    g.DrawString(snap.Plan, semibold11, mutedBrush, planRect, fmtCenter);
                }

                string statusRight = snap.IsRefreshing
                    ? "Refreshing"
                    : (snap.IsStale ? "Out of date" : Formatters.FormatAge(snap.CheckedAt, state.Now));
                if (!string.IsNullOrEmpty(statusRight))
                {
                    g.DrawString(statusRight, regular11, snap.IsStale ? staleBrush : mutedBrush,
                        new RectangleF(cx, cy, cw, 22 * s), fmtRight);
                }

                cy += 22 * s;

                if (!snap.HasValidReading)
                {
                    cy += 8 * s;
                    string reason = snap.IsRefreshing
                        ? "Checking usage..."
                        : (snap.FailureMessage ?? "Unavailable");
                    g.DrawString(reason, regular12, mutedBrush, new RectangleF(cx, cy, cw - 122 * s, 24 * s), fmtLeft);

                    if (!snap.IsRefreshing)
                    {
                        int offW = (int)(58 * s);
                        int btnH = (int)(24 * s);
                        var offBtn = new Rectangle((int)(cx + cw - offW), (int)cy, offW, btnH);
                        bool needsKey = Settings.SupportsApiKey(snap.Key) &&
                            snap.FailureKind is ProviderFailureKind.ApiKeyMissing or ProviderFailureKind.SessionExpired;
                        int actW = (int)((needsKey ? 58 : 50) * s);
                        var actBtn = new Rectangle(offBtn.Left - (int)(6 * s) - actW, (int)cy, actW, btnH);
                        if (needsKey)
                        {
                            DrawButton(g, actBtn, "API key", semibold11, hoverFill, fg, border, hoverKey == $"apikey:{snap.Key}", s);
                            AddClippedHit(hits, bodyClip, actBtn, "apikey", snap.Key);
                        }
                        else
                        {
                            DrawButton(g, actBtn, "Retry", semibold11, hoverFill, fg, border, hoverKey == $"retry:{snap.Key}", s);
                            AddClippedHit(hits, bodyClip, actBtn, "retry", snap.Key);
                        }
                        DrawButton(g, offBtn, "Turn off", semibold11, hoverFill, muted, border, hoverKey == $"disable:{snap.Key}", s);
                        AddClippedHit(hits, bodyClip, offBtn, "disable", snap.Key);
                    }
                }
                else
                {
                    cy += 10 * s;
                    for (int wi = 0; wi < snap.Windows.Count; wi++)
                    {
                        var win = snap.Windows[wi];
                        string pctText = Formatters.FormatWindowPercent(win, state.Settings.Magnitude);
                        Color levelCol = DrawingUtils.RemainingLevelColor(win.PercentLeft, light);
                        if (snap.IsStale) levelCol = Color.FromArgb(160, levelCol);

                        g.DrawString(win.Label, regular12, fgBrush, new RectangleF(cx, cy, cw * 0.65f, 16 * s), fmtLeft);
                        using (var pctBrush = new SolidBrush(win.PercentLeft <= 50 ? levelCol : fg))
                            g.DrawString(pctText, semibold12, pctBrush, new RectangleF(cx, cy, cw, 16 * s), fmtRight);

                        cy += 16 * s + 4 * s;
                        float barH = 6 * s;
                        float barR = 2 * s;
                        DrawingUtils.FillRoundRect(g, new RectangleF(cx, cy, cw, barH), barR, trackCol);
                        double ratioVal = state.Settings.Magnitude == DisplayMagnitude.Left ? win.PercentLeft : win.ClampedUsed;
                        float fillW = (float)(cw * Math.Clamp(ratioVal / 100.0, 0.0, 1.0));
                        if (fillW > 0.5f)
                            DrawingUtils.FillRoundRect(g, new RectangleF(cx, cy, MathF.Max(3 * s, fillW), barH), barR, levelCol);

                        cy += barH;
                        if (Formatters.FormatResetLine(win, state.Now, state.Settings.Countdown) is string resetLine)
                        {
                            cy += 3 * s;
                            g.DrawString(resetLine, regular11, mutedBrush, new RectangleF(cx, cy, cw, 13 * s), fmtLeft);
                            if (!snap.IsStale && Formatters.FormatRunsOut(win, state.Now) is string runsOut)
                            {
                                float gap = 8 * s;
                                float resetW = g.MeasureString(resetLine, regular11, PointF.Empty, fmtLeft).Width;
                                if (resetW + gap + g.MeasureString(runsOut, regular11, PointF.Empty, fmtRight).Width > cw)
                                    runsOut = Formatters.FormatRunsOut(win, state.Now, compact: true)!;
                                using var outBrush = new SolidBrush(DrawingUtils.RemainingLevelColor(Math.Min(win.PercentLeft, 50), light));
                                g.DrawString(runsOut, regular11, outBrush, new RectangleF(cx + resetW + gap, cy, cw - resetW - gap, 13 * s), fmtRight);
                            }
                            cy += 13 * s;
                        }
                        if (wi < snap.Windows.Count - 1) cy += 10 * s;
                    }

                    if (state.Settings.ShowBankedResets && snap.BankedResets is BankedResets banked)
                    {
                        cy += 8 * s;
                        g.DrawLine(divPen, cx, cy, cx + cw, cy);
                        cy += 4 * s;
                        bool canUse = state.Settings.AllowUseBankedResets && banked.CanConsume;
                        float rowHeight = canUse ? 22 * s : 14 * s;
                        bool confirming = canUse && string.Equals(state.ConfirmResetKey, snap.Key, StringComparison.OrdinalIgnoreCase);
                        bool consuming = canUse && (state.IsConsumingReset?.Invoke(snap.Key) ?? false);

                        float textW = canUse ? cw - (confirming ? 124 * s : 76 * s) : cw;
                        g.DrawString(Formatters.FormatBankedResets(banked), regular11, mutedBrush,
                            new RectangleF(cx, cy, textW, rowHeight), fmtLeft);

                        if (consuming)
                        {
                            g.DrawString("Applying...", regular11, mutedBrush, new RectangleF(cx, cy, cw, rowHeight), fmtRight);
                        }
                        else if (confirming)
                        {
                            int cancelW = (int)(52 * s);
                            int confirmW = (int)(60 * s);
                            int bh = (int)(22 * s);
                            var cancelBtn = new Rectangle((int)(cx + cw - cancelW), (int)cy, cancelW, bh);
                            var confirmBtn = new Rectangle(cancelBtn.Left - (int)(5 * s) - confirmW, (int)cy, confirmW, bh);
                            DrawButton(g, confirmBtn, "Confirm", semibold11, accent, light ? Color.White : Color.FromArgb(18, 18, 18),
                                accent, hoverKey == $"confirm_reset:{snap.Key}", s, solidAccent: true);
                            DrawButton(g, cancelBtn, "Cancel", semibold11, hoverFill, muted, border, hoverKey == $"cancel_reset:{snap.Key}", s);
                            AddClippedHit(hits, bodyClip, confirmBtn, "confirm_reset", snap.Key);
                            AddClippedHit(hits, bodyClip, cancelBtn, "cancel_reset", snap.Key);
                        }
                        else if (canUse)
                        {
                            int useW = (int)(68 * s);
                            var useBtn = new Rectangle((int)(cx + cw - useW), (int)cy, useW, (int)(22 * s));
                            DrawButton(g, useBtn, "Use reset", semibold11, hoverFill, fg, border, hoverKey == $"use_reset:{snap.Key}", s);
                            AddClippedHit(hits, bodyClip, useBtn, "use_reset", snap.Key);
                        }
                        cy += rowHeight;
                    }

                    if (snap.IsStale && !string.IsNullOrWhiteSpace(snap.FailureMessage))
                    {
                        cy += 8 * s;
                        g.DrawLine(divPen, cx, cy, cx + cw, cy);
                        cy += 4 * s;
                        g.DrawString(snap.FailureMessage, regular11, staleBrush, new RectangleF(cx, cy, cw - 58 * s, 20 * s), fmtLeft);
                        var retryBtn = new Rectangle((int)(cx + cw - 50 * s), (int)cy, (int)(50 * s), (int)(20 * s));
                        DrawButton(g, retryBtn, "Retry", semibold11, hoverFill, fg, border, hoverKey == $"retry:{snap.Key}", s);
                        AddClippedHit(hits, bodyClip, retryBtn, "retry", snap.Key);
                    }
                }
            }

            y += cardH + 8 * s;
        }
    }

    private static void DrawSettingsBody(
        Graphics g, FlyoutState state, int pad, int innerW, ref float y, float s, bool light,
        Color cardBg, Color border, Color divider, Color fg, Color muted, Color hoverFill, Color accent,
        Font semibold12, Font semibold11, Font regular12, Font regular11,
        StringFormat fmtLeft, StringFormat fmtRight, StringFormat fmtCenter,
        Brush fgBrush, Brush mutedBrush, Rectangle bodyClip, string? hoverKey, List<FlyoutHit> hits)
    {
        // Segmented rounded-rect settings tab bar
        int tabH = (int)MathF.Round(30f * s);
        int tabGap = (int)MathF.Round(4f * s);
        int tabW = (innerW - tabGap * 2) / 3;
        (string Label, string Arg, FlyoutTab Tab)[] tabs =
        {
            ("General", "general", FlyoutTab.SettingsGeneral),
            ("Providers", "providers", FlyoutTab.SettingsProviders),
            ("Alerts", "alerts", FlyoutTab.SettingsAlerts),
        };
        for (int i = 0; i < tabs.Length; i++)
        {
            var r = new Rectangle(pad + i * (tabW + tabGap), (int)y, tabW, tabH);
            bool active = state.Tab == tabs[i].Tab;
            bool hov = hoverKey == $"tab:{tabs[i].Arg}";
            Color fill = active ? cardBg : (hov ? hoverFill : Color.Transparent);
            if (fill != Color.Transparent) DrawingUtils.FillRoundRect(g, r, 4 * s, fill);
            if (active) DrawingUtils.DrawRoundRect(g, new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), 4 * s, border, 1f);
            g.DrawString(tabs[i].Label, active ? semibold12 : regular12, active ? fgBrush : mutedBrush, r, fmtCenter);
            AddClippedHit(hits, bodyClip, r, "tab", tabs[i].Arg);
        }
        y += tabH + 12 * s;

        var set = state.Settings;
        float rowH = 34 * s;
        using var divPen = new Pen(divider, 1f);

        if (state.Tab == FlyoutTab.SettingsGeneral)
        {
            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Display",
                new[] { ("Left", "mag:left", set.Magnitude == DisplayMagnitude.Left), ("Used", "mag:used", set.Magnitude == DisplayMagnitude.Used) },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Countdown",
                new[] { ("Short", "cd:short", set.Countdown == CountdownStyle.Short), ("Detailed", "cd:detailed", set.Countdown == CountdownStyle.Detailed) },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Banked resets", set.ShowBankedResets, "toggle", "banked",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Use banked resets", set.AllowUseBankedResets, "toggle", "usebanked",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Style",
                new[]
                {
                    ("Ring", "style:ring", set.TaskbarStyle == TaskbarStyle.Ring),
                    ("Num", "style:num", set.TaskbarStyle == TaskbarStyle.Number),
                    ("%", "style:pct", set.TaskbarStyle == TaskbarStyle.Percentage),
                    ("Bar", "style:bar", set.TaskbarStyle == TaskbarStyle.Bar),
                },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Layout",
                new[]
                {
                    ("Side by side", "layout:side", set.StripLayout == StripLayout.SideBySide),
                    ("Stacked", "layout:stacked", set.StripLayout == StripLayout.Stacked),
                },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Taskbar strip", set.ShowTaskbarStrip, "toggle", "strip",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "System tray icon", set.ShowTrayIcon, "toggle", "tray",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Start with Windows", state.StartupEnabled, "toggle", "startup",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Daily update check", set.DailyUpdateCheck, "toggle", "updates",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "T3 Code source", set.UseT3CodeSource, "toggle", "t3",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Multi-account Codex", set.MultiAccountCodex, "toggle", "multicodex",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            y += 6 * s;
            g.DrawLine(divPen, pad, y, pad + innerW, y);
            y += 8 * s;

            g.DrawString($"Bar Tab v{UpdateChecker.CurrentVersionString}", regular11, mutedBrush,
                new RectangleF(pad, y, innerW - 192 * s, 26 * s), fmtLeft);
            var quitBtn = new Rectangle(pad + innerW - (int)(62 * s), (int)y, (int)(62 * s), (int)(26 * s));
            DrawButton(g, quitBtn, "Quit", semibold11, hoverFill, fg, border, hoverKey == "quit", s);
            AddClippedHit(hits, bodyClip, quitBtn, "quit");
            var diagBtn = new Rectangle(quitBtn.Left - (int)(6 * s) - (int)(118 * s), (int)y, (int)(118 * s), (int)(26 * s));
            DrawButton(g, diagBtn, state.DiagnosticsCopied ? "Copied" : "Copy diagnostics", semibold11, hoverFill, fg, border,
                hoverKey == "diagnostics", s);
            AddClippedHit(hits, bodyClip, diagBtn, "diagnostics");
            y += 28 * s;
        }
        else if (state.Tab == FlyoutTab.SettingsProviders)
        {
            var list = state.ConfigurableProviders;
            for (int i = 0; i < list.Count; i++)
            {
                var (key, kind, name) = list[i];
                bool enabled = set.IsEnabled(key);
                bool showBucket = ShouldShowBucketPicker(state, key, out var snap);
                float cardH = showBucket ? 64 * s : 34 * s;
                var rowRect = new RectangleF(pad, y, innerW, cardH);
                DrawingUtils.FillRoundRect(g, rowRect, 5 * s, cardBg);
                DrawingUtils.DrawRoundRect(g, rowRect, 5 * s, border, 1f);

                int btnSz = (int)(22 * s);
                int by = (int)(y + (34 * s - btnSz) / 2f);
                var upBtn = new Rectangle(pad + (int)(6 * s), by, btnSz, btnSz);
                var dnBtn = new Rectangle(upBtn.Right + (int)(3 * s), by, btnSz, btnSz);
                DrawButton(g, upBtn, "\u25B2", regular11, hoverFill, i > 0 ? fg : muted, border, i > 0 && hoverKey == $"up:{key}", s);
                DrawButton(g, dnBtn, "\u25BC", regular11, hoverFill, i < list.Count - 1 ? fg : muted, border, i < list.Count - 1 && hoverKey == $"down:{key}", s);
                if (i > 0) AddClippedHit(hits, bodyClip, upBtn, "up", key);
                if (i < list.Count - 1) AddClippedHit(hits, bodyClip, dnBtn, "down", key);

                float badgeX = dnBtn.Right + 8 * s;
                float badgeSz = 18 * s;
                DrawingUtils.DrawProviderIcon(g, new RectangleF(badgeX, y + (34 * s - badgeSz) / 2f, badgeSz, badgeSz),
                    kind, 0, light, !enabled, s);

                bool supportsKey = Settings.SupportsApiKey(key);
                float nameMaxW = supportsKey ? innerW - 196 * s : innerW - 140 * s;
                g.DrawString(name, regular12, enabled ? fgBrush : mutedBrush,
                    new RectangleF(badgeX + badgeSz + 8 * s, y, nameMaxW, 34 * s), fmtLeft);

                var swRect = new RectangleF(pad + innerW - 44 * s, y + (34 * s - 20 * s) / 2f, 36 * s, 20 * s);
                if (supportsKey)
                {
                    bool hasKey = state.HasApiKey?.Invoke(key) ?? KeyStore.HasKey(key);
                    int keyW = (int)(50 * s);
                    int keyH = (int)(22 * s);
                    var keyBtn = new Rectangle((int)(swRect.X - keyW - 8 * s), (int)(y + (34 * s - keyH) / 2f), keyW, keyH);
                    DrawButton(g, keyBtn, hasKey ? "Key set" : "Key", semibold11, hoverFill, hasKey ? fg : muted, border, hoverKey == $"apikey:{key}", s);
                    AddClippedHit(hits, bodyClip, keyBtn, "apikey", key);
                }
                DrawingUtils.DrawToggleSwitch(g, swRect, enabled, hoverKey == $"provider:{key}", light, s);
                AddClippedHit(hits, bodyClip, Rectangle.Round(swRect), "provider", key);

                if (showBucket)
                {
                    float divY = y + 34 * s;
                    g.DrawLine(divPen, pad + 8 * s, divY, pad + innerW - 8 * s, divY);

                    string? selId = set.GetSelectedBucket(key);
                    string bucketLabel = "Auto";
                    if (!string.IsNullOrWhiteSpace(selId))
                    {
                        var matched = snap?.Windows.FirstOrDefault(w => string.Equals(w.Id, selId, StringComparison.OrdinalIgnoreCase));
                        bucketLabel = matched?.Label ?? selId;
                    }

                    g.DrawString("Taskbar", regular11, mutedBrush,
                        new RectangleF(pad + 10 * s, divY + 2 * s, 70 * s, 26 * s), fmtLeft);

                    int pickH = (int)(22 * s);
                    int pickW = (int)(innerW - 96 * s);
                    var pickRect = new Rectangle(pad + innerW - pickW - (int)(8 * s), (int)(divY + 4 * s), pickW, pickH);
                    DrawBucketButton(g, pickRect, bucketLabel, semibold11, hoverFill, selId is not null ? fg : muted, border, hoverKey == $"bucket:{key}", s);
                    AddClippedHit(hits, bodyClip, pickRect, "bucket", key);
                }

                y += cardH + 5 * s;
            }
        }
        else if (state.Tab == FlyoutTab.SettingsAlerts)
        {
            DrawToggleRow(g, pad, innerW, ref y, rowH, "Background refresh", set.BackgroundRefresh, "toggle", "bgrefresh",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Interval",
                new[]
                {
                    ("5m", "interval:5", set.BackgroundIntervalMinutes == 5),
                    ("10m", "interval:10", set.BackgroundIntervalMinutes == 10),
                    ("15m", "interval:15", set.BackgroundIntervalMinutes == 15),
                    ("30m", "interval:30", set.BackgroundIntervalMinutes == 30),
                },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Near limit alert", set.AlertNearLimit, "toggle", "alertnear",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            bool showLeft = set.Magnitude == DisplayMagnitude.Left;
            DrawSegmentedRow(g, pad, innerW, ref y, rowH, "Threshold",
                new[]
                {
                    (showLeft ? "25%" : "75%", "thresh:75", set.AlertThresholdUsedPercent == 75),
                    (showLeft ? "20%" : "80%", "thresh:80", set.AlertThresholdUsedPercent == 80),
                    (showLeft ? "10%" : "90%", "thresh:90", set.AlertThresholdUsedPercent == 90),
                },
                regular12, semibold11, fgBrush, mutedBrush, cardBg, border, hoverFill, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Reached limit alert", set.AlertReached, "toggle", "alertreached",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Reset alert", set.AlertReset, "toggle", "alertreset",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Pace alert", set.AlertPace, "toggle", "alertpace",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);

            DrawToggleRow(g, pad, innerW, ref y, rowH, "Auto-use reset at 100%", set.AutoUseBankedResetAtLimit, "toggle", "autobanked",
                regular12, fgBrush, light, bodyClip, hoverKey, hits, s);
        }
    }

    private static void DrawToggleRow(
        Graphics g, int pad, int innerW, ref float y, float rowH, string label, bool value, string action, string arg,
        Font labelFont, Brush fgBrush, bool light, Rectangle bodyClip, string? hoverKey, List<FlyoutHit> hits, float s)
    {
        using var fmtLeft = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(label, labelFont, fgBrush, new RectangleF(pad, y, innerW - 50 * s, rowH), fmtLeft);
        var swRect = new RectangleF(pad + innerW - 36 * s, y + (rowH - 20 * s) / 2f, 36 * s, 20 * s);
        DrawingUtils.DrawToggleSwitch(g, swRect, value, hoverKey == $"{action}:{arg}", light, s);
        AddClippedHit(hits, bodyClip, Rectangle.Round(swRect), action, arg);
        y += rowH;
    }

    private static void DrawSegmentedRow(
        Graphics g, int pad, int innerW, ref float y, float rowH, string label,
        (string Text, string Token, bool Active)[] options,
        Font labelFont, Font optFont, Brush fgBrush, Brush mutedBrush,
        Color cardBg, Color border, Color hoverFill, Rectangle bodyClip, string? hoverKey, List<FlyoutHit> hits, float s)
    {
        using var fmtLeft = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        using var fmtCenter = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };

        int segH = (int)MathF.Round(24f * s);
        int optW = (int)MathF.Round((options.Length <= 2 ? 78f : (options.Length == 3 ? 48f : 44f)) * s);
        int totalW = optW * options.Length;
        int startX = pad + innerW - totalW;
        int sy = (int)MathF.Round(y + (rowH - segH) / 2f);

        g.DrawString(label, labelFont, fgBrush, new RectangleF(pad, y, startX - pad - 8 * s, rowH), fmtLeft);

        var outer = new RectangleF(startX, sy, totalW, segH);
        DrawingUtils.FillRoundRect(g, outer, 4 * s, hoverFill);
        DrawingUtils.DrawRoundRect(g, new RectangleF(outer.X + 0.5f, outer.Y + 0.5f, outer.Width - 1f, outer.Height - 1f), 4 * s, border, 1f);

        for (int i = 0; i < options.Length; i++)
        {
            var r = new Rectangle(startX + i * optW, sy, optW, segH);
            string[] parts = options[i].Token.Split(':');
            string act = parts[0], arg = parts[1];
            bool hov = hoverKey == options[i].Token;
            if (options[i].Active)
            {
                var inner = new RectangleF(r.X + 1.5f, r.Y + 1.5f, r.Width - 3f, r.Height - 3f);
                DrawingUtils.FillRoundRect(g, inner, 3 * s, cardBg);
                DrawingUtils.DrawRoundRect(g, inner, 3 * s, border, 1f);
            }
            else if (hov)
            {
                DrawingUtils.FillRoundRect(g, new RectangleF(r.X + 1.5f, r.Y + 1.5f, r.Width - 3f, r.Height - 3f), 3 * s, hoverFill);
            }
            g.DrawString(options[i].Text, optFont, options[i].Active ? fgBrush : mutedBrush, r, fmtCenter);
            AddClippedHit(hits, bodyClip, r, act, arg);
        }

        y += rowH;
    }

    private static void DrawIconButton(Graphics g, Rectangle rect, string glyph, Font glyphFont, Brush fgBrush, Color hoverFill, Color border, bool hovered, float s)
    {
        if (hovered)
        {
            DrawingUtils.FillRoundRect(g, rect, 4 * s, hoverFill);
            DrawingUtils.DrawRoundRect(g, new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f), 4 * s, border, 1f);
        }
        using var center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        g.DrawString(glyph, glyphFont, fgBrush, rect, center);
    }

    private static void DrawButton(Graphics g, Rectangle rect, string text, Font font, Color hoverFill, Color textColor, Color border, bool hovered, float s, bool solidAccent = false)
    {
        float r = 4 * s;
        if (solidAccent)
        {
            Color bg = hovered ? Color.FromArgb(220, hoverFill) : hoverFill;
            DrawingUtils.FillRoundRect(g, rect, r, bg);
        }
        else
        {
            if (hovered) DrawingUtils.FillRoundRect(g, rect, r, hoverFill);
            DrawingUtils.DrawRoundRect(g, new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f), r, border, 1f);
        }
        using var brush = new SolidBrush(textColor);
        using var center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        g.DrawString(text, font, brush, rect, center);
    }

    private static void DrawBucketButton(Graphics g, Rectangle rect, string label, Font font, Color hoverFill, Color textColor, Color border, bool hovered, float s)
    {
        float r = 4 * s;
        if (hovered) DrawingUtils.FillRoundRect(g, rect, r, hoverFill);
        DrawingUtils.DrawRoundRect(g, new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f), r, border, 1f);

        using var brush = new SolidBrush(textColor);
        using var leftTrim = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        using var rightFmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        float padX = 8 * s;
        g.DrawString(label, font, brush, new RectangleF(rect.X + padX, rect.Y, rect.Width - padX * 2 - 12 * s, rect.Height), leftTrim);
        g.DrawString("\u25BE", font, brush, new RectangleF(rect.X, rect.Y, rect.Width - 6 * s, rect.Height), rightFmt);
    }

    private static void AddClippedHit(List<FlyoutHit> hits, Rectangle clip, Rectangle rect, string action, string? arg = null)
    {
        var inter = Rectangle.Intersect(clip, rect);
        if (inter.Width > 0 && inter.Height > 0)
            hits.Add(new FlyoutHit(inter, action, arg));
    }
}
