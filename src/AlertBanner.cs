using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace BarTab;

// Compact Fluent usage alert card (near limit, reached 100%, or reset).
// Click to dismiss immediately; auto-dismisses after 8 seconds without stealing focus.
internal sealed class AlertBanner : Win32Window
{
    private const int TimerDismiss = 1;
    private bool _visible;

    public bool IsVisible => _visible;
    public Action? OnDismissed { get; set; }

    public AlertBanner(IntPtr owner) =>
        Create("BarTabAlert", "BarTabAlert", Native.WS_POPUP,
            Native.WS_EX_LAYERED | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);

    public static Bitmap Render(UsageAlert alert, DisplayMagnitude magnitude, float scale, bool light)
    {
        string title = $"{alert.ProviderName} · {alert.WindowLabel}";
        string status = alert.Kind switch
        {
            UsageAlertKind.BankedResetUsed => alert.CustomStatus ?? "Reset applied",
            UsageAlertKind.Reset => "Reset",
            UsageAlertKind.Reached => magnitude == DisplayMagnitude.Left ? "0% left" : "100% used",
            UsageAlertKind.RunsOut => alert.CustomStatus ?? "Runs out soon",
            _ => magnitude == DisplayMagnitude.Left
                ? $"{Formatters.FormatPercentNumber(100.0 - alert.UsedPercent)} left"
                : $"{Formatters.FormatPercentNumber(alert.UsedPercent)} used",
        };
        Color statusColor = alert.Kind switch
        {
            UsageAlertKind.BankedResetUsed => DrawingUtils.RemainingLevelColor(100, light),
            UsageAlertKind.Reset => DrawingUtils.RemainingLevelColor(100, light),
            UsageAlertKind.Reached => DrawingUtils.RemainingLevelColor(0, light),
            UsageAlertKind.RunsOut => DrawingUtils.RemainingLevelColor(Math.Min(100.0 - alert.UsedPercent, 50), light),
            _ => DrawingUtils.RemainingLevelColor(100.0 - alert.UsedPercent, light),
        };

        using var titleFont = new Font(DrawingUtils.SemiboldFamilyName, 12.5f * scale, GraphicsUnit.Pixel);
        using var left = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };

        SizeF titleSz, statusSz;
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            titleSz = pg.MeasureString(title, titleFont, PointF.Empty, left);
            statusSz = pg.MeasureString(status, titleFont, PointF.Empty, left);
        }

        float padX = 12f * scale, padY = 9f * scale, gap = 10f * scale, markSz = 16f * scale, radius = 6f * scale;
        int w = (int)MathF.Ceiling(padX * 2 + markSz + gap + titleSz.Width + gap + statusSz.Width);
        int h = (int)MathF.Ceiling(MathF.Max(markSz, MathF.Max(titleSz.Height, statusSz.Height)) + padY * 2);

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color bg = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
        Color border = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;

        DrawingUtils.FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius, bg);
        DrawingUtils.DrawRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius, border, 1f);

        DrawingUtils.DrawAppMark(g, new RectangleF(padX, (h - markSz) / 2f, markSz, markSz), light, muted: false);
        using (var fgBrush = new SolidBrush(fg))
            g.DrawString(title, titleFont, fgBrush, new RectangleF(padX + markSz + gap, 0, titleSz.Width + 4, h), left);
        using (var stBrush = new SolidBrush(statusColor))
            g.DrawString(status, titleFont, stBrush, new RectangleF(padX + markSz + gap + titleSz.Width + gap, 0, statusSz.Width + 4, h), left);

        return bmp;
    }

    public void Show(UsageAlert alert, DisplayMagnitude magnitude, int rightEdgeX, int edgeY, bool above, float scale, bool light, RECT bounds)
    {
        using var bmp = Render(alert, magnitude, scale, light);
        int margin = (int)(8 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - bmp.Width - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - bmp.Height - margin);
        var pos = new POINT
        {
            X = Math.Clamp(rightEdgeX - bmp.Width, bounds.Left + margin, maxX),
            Y = Math.Clamp(above ? edgeY - bmp.Height : edgeY, bounds.Top + margin, maxY),
        };
        Layered.Apply(Handle, bmp, pos);
        if (!_visible)
        {
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            _visible = true;
        }
        Native.SetTimer(Handle, (UIntPtr)TimerDismiss, 8000, IntPtr.Zero);
    }

    public void Hide()
    {
        if (Handle != IntPtr.Zero) Native.KillTimer(Handle, (UIntPtr)TimerDismiss);
        if (!_visible) return;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
    }

    protected override IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                return Native.MA_NOACTIVATE;
            case Native.WM_LBUTTONUP:
            case Native.WM_RBUTTONUP:
            case Native.WM_TIMER when (int)wParam == TimerDismiss:
                Hide();
                OnDismissed?.Invoke();
                return IntPtr.Zero;
        }
        return null;
    }
}
