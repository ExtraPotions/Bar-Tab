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

            // "Show accent color on title bars" would otherwise paint the top of the frameless flyout.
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

    // Bar Tab's receipt icon as assets/icon.svg draws it at 28 px and below, in the SVG's own units.
    // shortcut: the detailed design the SVG uses above 28 px is not ported; port it if the mark grows past that.
    public static void DrawAppMark(Graphics g, RectangleF rect, bool muted = false)
    {
        Color Tone(int rgb)
        {
            var c = Color.FromArgb(255, Color.FromArgb(rgb));
            int grey = (int)(c.R * 0.299f + c.G * 0.587f + c.B * 0.114f);
            return muted ? Color.FromArgb(grey, grey, grey) : c;
        }

        var state = g.Save();
        try
        {
            float s = MathF.Min(rect.Width, rect.Height) / 128f;
            g.TranslateTransform(rect.X + (rect.Width - 128f * s) / 2f, rect.Y + (rect.Height - 128f * s) / 2f);
            g.ScaleTransform(s, s);
            using (var fit = new Matrix(0.795f, 0, 0, 0.795f, -15.5031f, -15.1056f)) g.MultiplyTransform(fit);

            using var receipt = new GraphicsPath();
            receipt.AddArc(44, 24, 40, 40, 180, 90);
            receipt.AddArc(116, 24, 40, 40, 270, 90);
            receipt.AddArc(148, 155.4f, 8, 8, 0, 44);
            for (int i = 0; i < 4; i++) // torn edge: four tips with a notch between each pair
            {
                float tip = 142 - 28 * i;
                receipt.AddArc(tip - 3.5f, 167.46f, 7, 7, 42.02f, 95.96f);
                if (i < 3) receipt.AddArc(tip - 17, 162.34f, 6, 6, -42.84f, -94.32f);
            }
            receipt.AddArc(44, 155.4f, 8, 8, 136, 44);
            receipt.CloseFigure();

            using (var body = new LinearGradientBrush(new PointF(0, 24), new PointF(0, 174.46f), Tone(0x7D2056), Tone(0x4C113B)))
                g.FillPath(body, receipt);

            var inside = g.Save();
            g.SetClip(receipt, CombineMode.Intersect);
            using (var rim = new LinearGradientBrush(new PointF(40, 30), new PointF(160, 170), Tone(0xFFE8F1), Tone(0xB83278)))
            {
                rim.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Tone(0xFFE8F1), Tone(0xFFB8D0), Tone(0xFF7EA8), Tone(0xB83278) },
                    Positions = new[] { 0f, 0.3f, 0.62f, 1f },
                };
                using var rimPen = new Pen(rim, 38) { LineJoin = LineJoin.Round };
                g.DrawPath(rimPen, receipt);
            }
            g.Restore(inside);

            FillRoundRect(g, new RectangleF(64, 50, 72, 19), 5, Color.White);
            FillRoundRect(g, new RectangleF(64, 82, 48, 19), 5, Color.White);
            FillRoundRect(g, new RectangleF(64, 114, 26, 19), 5, Color.White);

            using var edge = new Pen(Tone(0x4C113B), 7) { LineJoin = LineJoin.Round };
            g.DrawPath(edge, receipt);
        }
        finally
        {
            g.Restore(state);
        }
    }
}
