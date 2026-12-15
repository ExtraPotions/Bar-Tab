using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace BarTab;

// Multi-line Fluent taskbar tooltip showing every separate limit for a hovered provider.
internal sealed class Tooltip : Win32Window
{
    private bool _visible;

    public Tooltip(IntPtr owner) =>
        Create("BarTabTip", "BarTabTip", Native.WS_POPUP,
            Native.WS_EX_LAYERED | Native.WS_EX_TOPMOST | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, owner);

    public void Show(IReadOnlyList<string> lines, int centerX, int edgeY, bool above, float scale, bool light, RECT bounds)
    {
        if (lines.Count == 0) { Hide(); return; }

        using var titleFont = new Font(DrawingUtils.SemiboldFamilyName, 12f * scale, GraphicsUnit.Pixel);
        using var bodyFont = new Font(DrawingUtils.TextFamilyName, 11.5f * scale, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };

        float maxW = 0, totalH = 0;
        float lineGap = 3f * scale;
        var heights = new float[lines.Count];

        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < lines.Count; i++)
            {
                var f = i == 0 ? titleFont : bodyFont;
                var sz = pg.MeasureString(lines[i], f, PointF.Empty, fmt);
                maxW = MathF.Max(maxW, sz.Width);
                heights[i] = sz.Height;
                totalH += sz.Height + (i > 0 ? lineGap : 0);
            }
        }

        float padX = 10f * scale, padY = 8f * scale, radius = 6f * scale;
        int w = (int)MathF.Ceiling(maxW + padX * 2);
        int h = (int)MathF.Ceiling(totalH + padY * 2);

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Color bg = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
            Color border = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(60, 255, 255, 255);
            Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
            Color muted = light ? Color.FromArgb(95, 95, 95) : Color.FromArgb(195, 195, 195);

            DrawingUtils.FillRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius, bg);
            DrawingUtils.DrawRoundRect(g, new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius, border, 1f);

            using var titleBrush = new SolidBrush(fg);
            using var bodyBrush = new SolidBrush(muted);
            float y = padY;
            for (int i = 0; i < lines.Count; i++)
            {
                g.DrawString(lines[i], i == 0 ? titleFont : bodyFont, i == 0 ? titleBrush : bodyBrush, padX, y, fmt);
                y += heights[i] + lineGap;
            }
        }

        int margin = (int)(4 * scale);
        int maxX = Math.Max(bounds.Left + margin, bounds.Right - w - margin);
        int maxY = Math.Max(bounds.Top + margin, bounds.Bottom - h - margin);
        var pos = new POINT
        {
            X = Math.Clamp(centerX - w / 2, bounds.Left + margin, maxX),
            Y = Math.Clamp(above ? edgeY - h : edgeY, bounds.Top + margin, maxY),
        };
        Layered.Apply(Handle, bmp, pos);
        if (!_visible)
        {
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            _visible = true;
        }
    }

    public void Hide()
    {
        if (!_visible) return;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        _visible = false;
    }
}
