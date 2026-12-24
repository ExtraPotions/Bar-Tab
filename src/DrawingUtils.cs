using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;

namespace BarTab;

internal static class DrawingUtils
{
    public static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }

    public static bool TransparencyEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("EnableTransparency") is not int v || v != 0;
    }

    // Configures native Windows 11 Acrylic backdrop (DWMSBT_TRANSIENTWINDOW) and rounded corners.
    public static bool ApplyDwmBackdrop(IntPtr hwnd, bool light, bool acrylic)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            int dark = light ? 0 : 1;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int corner = Native.DWMWCP_ROUND;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            int borderColor = light ? 0x00D8D8DC : 0x0046464C; // COLORREF (0x00BBGGRR)
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

            // "Show accent color on title bars" would otherwise tint the top of the transparent header.
            int captionColor = Native.DWMWA_COLOR_NONE;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Native.DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int backdrop = acrylic ? Native.DWMSBT_TRANSIENTWINDOW : Native.DWMSBT_NONE;
            int hr = Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            return hr == 0 && acrylic;
        }
        catch (Exception) { return false; }
    }

    // Matches Juice Bar's Fluent taskbar level colors based on remaining percentage.
    public static Color RemainingLevelColor(double percentLeft, bool light) => percentLeft switch
    {
        <= 20.0 => light ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 153, 164),
        <= 50.0 => light ? Color.FromArgb(157, 93, 0) : Color.FromArgb(252, 225, 0),
        _ => light ? Color.FromArgb(15, 123, 15) : Color.FromArgb(108, 203, 95),
    };

    // Follows Windows' system accent palette (AccentLight2 in dark mode, AccentDark1 in light mode).
    public static Color AccentColor(bool light)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 20)
            {
                int slot = light ? 4 : 1; // slot 1 = AccentLight2, slot 4 = AccentDark1
                int offset = slot * 4;
                return Color.FromArgb(255, pal[offset], pal[offset + 1], pal[offset + 2]);
            }
        }
        catch (Exception) { }
        return light ? Color.FromArgb(0, 103, 192) : Color.FromArgb(96, 205, 255);
    }

    private static readonly Lazy<string> GlyphFamily = new(() =>
        FirstInstalled("Segoe Fluent Icons", "Segoe MDL2 Assets"));

    private static readonly Lazy<string> TextFamily = new(() =>
        FirstInstalled("Segoe UI Variable Text", "Segoe UI"));

    private static readonly Lazy<string> SemiboldFamily = new(() =>
        FirstInstalled("Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI"));

    public static string GlyphFamilyName => GlyphFamily.Value;
    public static string TextFamilyName => TextFamily.Value;
    public static string SemiboldFamilyName => SemiboldFamily.Value;

    private static string FirstInstalled(params string[] names)
    {
        using var fonts = new InstalledFontCollection();
        var installed = fonts.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.FirstOrDefault(installed.Contains) ?? names[^1];
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = MathF.Min(radius * 2f, MathF.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0.5f)
        {
            p.AddRectangle(r);
            return p;
        }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRoundRect(Graphics g, RectangleF r, float radius, Color fill)
    {
        using var path = RoundRect(r, radius);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
    }

    public static void DrawRoundRect(Graphics g, RectangleF r, float radius, Color stroke, float width = 1f)
    {
        using var path = RoundRect(r, radius);
        using var pen = new Pen(stroke, width);
        g.DrawPath(pen, path);
    }

    // Rounded-rectangle toggle switch (never a checkbox, never a pill).
    public static void DrawToggleSwitch(Graphics g, RectangleF rect, bool on, bool hovered, bool light, float scale)
    {
        float trackRadius = 4f * scale;
        float knobRadius = 3f * scale;
        Color accent = AccentColor(light);
        Color trackFill = on
            ? (hovered ? Color.FromArgb(225, accent) : accent)
            : (light
                ? Color.FromArgb(hovered ? 32 : 18, 0, 0, 0)
                : Color.FromArgb(hovered ? 44 : 26, 255, 255, 255));
        Color trackBorder = on
            ? accent
            : (light ? Color.FromArgb(110, 0, 0, 0) : Color.FromArgb(120, 255, 255, 255));

        FillRoundRect(g, rect, trackRadius, trackFill);
        DrawRoundRect(g, new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f), trackRadius, trackBorder, 1f);

        float pad = 3f * scale;
        float knobSize = rect.Height - pad * 2f;
        float knobX = on ? rect.Right - pad - knobSize : rect.X + pad;
        var knobRect = new RectangleF(knobX, rect.Y + pad, knobSize, knobSize);
        Color knobFill = on
            ? (light ? Color.White : Color.FromArgb(20, 20, 20))
            : (light ? Color.FromArgb(95, 95, 95) : Color.FromArgb(215, 215, 215));
        FillRoundRect(g, knobRect, knobRadius, knobFill);
    }

    // Brand-colored provider vector icon with optional duplicate-account index badge (1, 2, ...).
    public static void DrawProviderIcon(Graphics g, RectangleF rect, ProviderKind kind, int duplicateIndex, bool light, bool muted, float scale)
    {
        if (duplicateIndex <= 0)
        {
            ProviderIcons.Draw(g, rect, kind, light, muted);
            return;
        }

        // Shift icon slightly left and tuck a crisp small account number at bottom-right (matching Juice Bar).
        float iconSz = rect.Height * 0.90f;
        var iconRect = new RectangleF(rect.X, rect.Y + (rect.Height - iconSz) / 2f, iconSz, iconSz);
        ProviderIcons.Draw(g, iconRect, kind, light, muted);

        Color numFg = light
            ? Color.FromArgb(muted ? 120 : 225, 24, 24, 24)
            : Color.FromArgb(muted ? 130 : 238, 255, 255, 255);
        using var font = new Font(SemiboldFamilyName, MathF.Max(8f, rect.Height * 0.56f), GraphicsUnit.Pixel);
        using var brush = new SolidBrush(numFg);
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Far,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        };
        g.DrawString(duplicateIndex.ToString(), font, brush,
            new RectangleF(rect.X, rect.Y, rect.Width + 2f * scale, rect.Height + 1f * scale), fmt);
    }

    // Compact 3-bar Bar Tab glyph for idle taskbar tile and tray icon.
    public static void DrawAppMark(Graphics g, RectangleF rect, bool light, bool muted)
    {
        float pad = rect.Width * 0.14f;
        float barW = rect.Width - pad * 2f;
        float barH = MathF.Max(2f, rect.Height * 0.16f);
        float gap = (rect.Height - pad * 2f - barH * 3f) / 2f;
        float r = MathF.Max(1f, barH * 0.35f);
        Color track = light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255);

        (float Ratio, Color Color)[] bars =
        {
            (0.85f, muted ? Color.FromArgb(140, 140, 140) : RemainingLevelColor(85, light)),
            (0.52f, muted ? Color.FromArgb(120, 120, 120) : RemainingLevelColor(45, light)),
            (0.24f, muted ? Color.FromArgb(100, 100, 100) : RemainingLevelColor(15, light)),
        };

        for (int i = 0; i < bars.Length; i++)
        {
            float y = rect.Y + pad + i * (barH + gap);
            FillRoundRect(g, new RectangleF(rect.X + pad, y, barW, barH), r, track);
            FillRoundRect(g, new RectangleF(rect.X + pad, y, barW * bars[i].Ratio, barH), r, bars[i].Color);
        }
    }
}
