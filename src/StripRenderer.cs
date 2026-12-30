using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace BarTab;

// Provider is null for the idle tile shown when no providers are enabled.
internal sealed record StripCell(Rectangle Bounds, ProviderSnapshot? Provider);

internal static class StripRenderer
{
    private sealed class Ctx : IDisposable
    {
        public required Graphics G;
        public required float S;
        public required bool Light;
        public required DisplayMagnitude Magnitude;
        public required Settings Settings;
        public required Color Fg, Track, MutedFg;
        public required StringFormat Center, Left;
        private readonly Dictionary<float, Font> _fonts = new();

        public Font TextFont(float px)
        {
            if (!_fonts.TryGetValue(px, out var f))
                _fonts[px] = f = new Font(DrawingUtils.SemiboldFamilyName, px, GraphicsUnit.Pixel);
            return f;
        }

        public float TextWidth(string text, float px) =>
            G.MeasureString(text, TextFont(px), PointF.Empty, Left).Width;

        public float IconUnitWidth(float iconSize, int badge) =>
            iconSize + (badge > 0 ? TextWidth(badge.ToString(), iconSize * 0.62f) + 1.5f * S : 0f);

        public void DrawIconUnit(ProviderKind kind, float x, float centerY, float size, int badge, bool muted)
        {
            ProviderIcons.Draw(G, new RectangleF(x, centerY - size / 2f, size, size), kind, Light, muted);
            if (badge > 0)
            {
                float bpx = size * 0.62f;
                Color bcol = muted ? MutedFg : Fg;
                using var brush = new SolidBrush(bcol);
                G.DrawString(badge.ToString(), TextFont(bpx), brush,
                    new RectangleF(x + size + 1f * S, centerY + size * 0.5f - bpx, size, bpx * 1.25f), Left);
            }
        }

        public void Dispose()
        {
            foreach (var f in _fonts.Values) f.Dispose();
            Center.Dispose();
            Left.Dispose();
        }
    }

    public static (Bitmap Bitmap, List<StripCell> Cells) Render(
        IReadOnlyList<ProviderSnapshot> providers,
        Settings settings,
        int height,
        bool light,
        int hoverIndex,
        int activeIndex = -1) =>
        Render(providers, settings.TaskbarStyle, settings.StripLayout, settings.Magnitude, settings, height, light, hoverIndex, activeIndex);

    public static (Bitmap Bitmap, List<StripCell> Cells) Render(
        IReadOnlyList<ProviderSnapshot> providers,
        TaskbarStyle style,
        StripLayout layout,
        DisplayMagnitude magnitude,
        Settings settings,
        int height,
        bool light,
        int hoverIndex,
        int activeIndex = -1)
    {
        float s = MathF.Max(1f, height / 48f);
        using var probe = new Bitmap(1, 1);
        using var pg = Graphics.FromImage(probe);
        pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        Color fg = light ? Color.FromArgb(26, 26, 26) : Color.White;
        using var measure = NewCtx(pg, s, light, magnitude, settings, fg);

        var badges = AccountNumbers(providers);
        var cells = providers.Count == 0
            ? new List<StripCell> { new(new Rectangle(0, 0, (int)MathF.Round(34f * s), height), null) }
            : layout == StripLayout.Stacked
                ? StackedCells(measure, providers, badges, style, height)
                : SideCells(measure, providers, badges, style, height);

        int width = Math.Max(1, cells.Max(c => c.Bounds.Right));
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        // Alpha 1 keeps the full strip hit-testable without being visible.
        g.Clear(Color.FromArgb(1, 0, 0, 0));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var ctx = NewCtx(g, s, light, magnitude, settings, fg);

        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            if (i == activeIndex || i == hoverIndex)
            {
                Color tint = i == activeIndex
                    ? (light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(42, 255, 255, 255))
                    : (light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255));
                float inset = layout == StripLayout.Stacked && cell.Provider is not null ? 1f * s : 4f * s;
                var back = new RectangleF(cell.Bounds.X + 2f * s, cell.Bounds.Y + inset, cell.Bounds.Width - 4f * s, cell.Bounds.Height - inset * 2f);
                DrawingUtils.FillRoundRect(g, back, 4f * s, tint);
            }

            if (cell.Provider is null)
            {
                float markSz = 18f * s;
                DrawingUtils.DrawAppMark(g, new RectangleF(
                    cell.Bounds.X + (cell.Bounds.Width - markSz) / 2f,
                    (height - markSz) / 2f,
                    markSz, markSz), muted: true);
                continue;
            }

            if (layout == StripLayout.Stacked) DrawStacked(ctx, cell, badges[i], style);
            else DrawSide(ctx, cell, badges[i], style);
        }

        return (bmp, cells);
    }

    private static Ctx NewCtx(Graphics g, float s, bool light, DisplayMagnitude mag, Settings settings, Color fg) => new()
    {
        G = g,
        S = s,
        Light = light,
        Magnitude = mag,
        Settings = settings,
        Fg = fg,
        Track = Color.FromArgb(light ? 46 : 66, fg),
        MutedFg = Color.FromArgb(light ? 120 : 140, fg),
        Center = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
        },
        Left = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces,
        },
    };

    private static (double? FillPct, Color Color, string Label, bool Muted) ReadingVisual(Ctx c, ProviderSnapshot p, TaskbarStyle style)
    {
        var chosen = p.DisplayWindow(c.Settings.GetSelectedBucket(p.Key));
        bool muted = !p.HasValidReading || p.IsStale;
        if (chosen is null)
            return (null, c.MutedFg, "\u2014", true);

        double val = c.Magnitude == DisplayMagnitude.Left ? chosen.PercentLeft : chosen.ClampedUsed;
        int rounded = (int)Math.Round(Math.Clamp(val, 0, 100));
        string label = style == TaskbarStyle.Number ? $"{rounded}" : $"{rounded}%";
        // A window on pace to run out before it resets shows at least the warning colour.
        double level = chosen.RunsOutAt is null ? chosen.PercentLeft : Math.Min(chosen.PercentLeft, 50);
        Color col = DrawingUtils.RemainingLevelColor(level, c.Light);
        if (p.IsStale) col = Color.FromArgb(155, col);
        return (val, col, label, muted);
    }

    // ---- Side by side: one taskbar-button-sized tile per provider ----

    private static float RingExtra(Ctx c, int badge) =>
        badge > 0 ? 2.5f * c.S + c.TextWidth(badge.ToString(), 9f * c.S) : 0f;

    private static List<StripCell> SideCells(Ctx c, IReadOnlyList<ProviderSnapshot> providers, int[] badges, TaskbarStyle style, int height)
    {
        float s = c.S, pad = 9f * s, gap = 5f * s;
        var cells = new List<StripCell>(providers.Count);
        float x = 0;
        for (int i = 0; i < providers.Count; i++)
        {
            float iconW = c.IconUnitWidth(16f * s, badges[i]);
            var vis = ReadingVisual(c, providers[i], style);
            float w = style switch
            {
                TaskbarStyle.Ring => MathF.Max(40f * s, 24f * s + RingExtra(c, badges[i]) + 14f * s),
                TaskbarStyle.Bar => MathF.Max(40f * s, iconW + 16f * s),
                _ => MathF.Max(40f * s, pad + iconW + gap + c.TextWidth(vis.Label, 13f * s) + pad),
            };
            int left = (int)MathF.Round(x);
            cells.Add(new StripCell(new Rectangle(left, 0, (int)MathF.Round(x + w) - left, height), providers[i]));
            x += w;
        }
        return cells;
    }

    private static void DrawSide(Ctx c, StripCell cell, int badge, TaskbarStyle style)
    {
        float s = c.S, mid = cell.Bounds.Height / 2f, tileMid = cell.Bounds.X + cell.Bounds.Width / 2f;
        var p = cell.Provider!;
        var (fillPct, level, label, muted) = ReadingVisual(c, p, style);

        switch (style)
        {
            case TaskbarStyle.Ring:
            {
                float r = 11.5f * s, cx = tileMid - RingExtra(c, badge) / 2f;
                DrawRing(c, cx, mid, r, 2.4f * s, fillPct, level);
                float innerSz = 12f * s;
                ProviderIcons.Draw(c.G, new RectangleF(cx - innerSz / 2f, mid - innerSz / 2f, innerSz, innerSz), p.Kind, c.Light, muted);
                if (badge > 0) DrawBadgeAt(c, badge, cx + r + 2f * s, mid + r, muted);
                break;
            }
            case TaskbarStyle.Bar:
            {
                float iw = c.IconUnitWidth(16f * s, badge);
                c.DrawIconUnit(p.Kind, tileMid - iw / 2f, mid - 3.5f * s, 16f * s, badge, muted);
                DrawBar(c, tileMid - 11f * s, mid + 8.5f * s, 22f * s, 4f * s, fillPct, level);
                break;
            }
            default:
            {
                float gx = cell.Bounds.X + 9f * s;
                c.DrawIconUnit(p.Kind, gx, mid, 16f * s, badge, muted);
                float tx = gx + c.IconUnitWidth(16f * s, badge) + 5f * s;
                using var brush = new SolidBrush(level);
                c.G.DrawString(label, c.TextFont(13f * s), brush,
                    new RectangleF(tx, mid - cell.Bounds.Height / 2f + s, cell.Bounds.Right - tx, cell.Bounds.Height), c.Left);
                break;
            }
        }
    }

    // ---- Stacked: two smaller rows per column ----

    private static float RowContentWidth(Ctx c, ProviderSnapshot p, int badge, TaskbarStyle style)
    {
        float s = c.S;
        float iconW = c.IconUnitWidth(12f * s, badge) + 4f * s;
        var vis = ReadingVisual(c, p, style);
        return iconW + style switch
        {
            TaskbarStyle.Ring => 12f * s,
            TaskbarStyle.Bar => 15f * s,
            _ => c.TextWidth(vis.Label, 11f * s),
        };
    }

    private static List<StripCell> StackedCells(Ctx c, IReadOnlyList<ProviderSnapshot> providers, int[] badges, TaskbarStyle style, int height)
    {
        float s = c.S, pad = 6f * s, rowH = 20f * s;
        float[] centers = { height * 0.29f, height * 0.71f };
        var cells = new List<StripCell>(providers.Count);
        float x = 0;
        for (int i = 0; i < providers.Count; i += 2)
        {
            int count = Math.Min(2, providers.Count - i);
            float w = pad * 2 + Enumerable.Range(i, count).Max(k => RowContentWidth(c, providers[k], badges[k], style));
            int left = (int)MathF.Round(x), right = (int)MathF.Round(x + w);
            for (int k = 0; k < count; k++)
            {
                float cy = count == 1 ? height / 2f : centers[k];
                cells.Add(new StripCell(Rectangle.Round(new RectangleF(left, cy - rowH / 2f, right - left, rowH)), providers[i + k]));
            }
            x += w;
        }
        return cells;
    }

    private static void DrawStacked(Ctx c, StripCell cell, int badge, TaskbarStyle style)
    {
        float s = c.S, cy = cell.Bounds.Y + cell.Bounds.Height / 2f, x = cell.Bounds.X + 6f * s;
        var p = cell.Provider!;
        var (fillPct, level, label, muted) = ReadingVisual(c, p, style);

        c.DrawIconUnit(p.Kind, x, cy, 12f * s, badge, muted);
        x += c.IconUnitWidth(12f * s, badge) + 4f * s;

        switch (style)
        {
            case TaskbarStyle.Ring:
                DrawRing(c, x + 6f * s, cy, 5.5f * s, 2f * s, fillPct, level);
                break;
            case TaskbarStyle.Bar:
                DrawBar(c, x, cy - 1.75f * s, 15f * s, 3.5f * s, fillPct, level);
                break;
            default:
                using (var brush = new SolidBrush(level))
                    c.G.DrawString(label, c.TextFont(11f * s), brush,
                        new RectangleF(x, cy - 10f * s + 0.5f * s, cell.Bounds.Right - x, 20f * s), c.Left);
                break;
        }
    }

    // ---- Shared marks ----

    private static void DrawRing(Ctx c, float cx, float cy, float r, float stroke, double? pct, Color level)
    {
        var ring = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);
        using var trackPen = new Pen(c.Track, stroke);
        c.G.DrawEllipse(trackPen, ring);
        if (pct is not double v || v <= 0.5) return;
        float sweep = (float)(360.0 * Math.Clamp(v, 0, 100) / 100.0);
        using var levelPen = new Pen(level, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        c.G.DrawArc(levelPen, ring, -90f, sweep);
    }

    private static void DrawBar(Ctx c, float x, float y, float w, float h, double? pct, Color level)
    {
        float radius = 1.4f * c.S;
        DrawingUtils.FillRoundRect(c.G, new RectangleF(x, y, w, h), radius, c.Track);
        if (pct is not double v || v <= 0.5) return;
        float fillW = MathF.Max(h, (float)(w * Math.Clamp(v, 0, 100) / 100.0));
        DrawingUtils.FillRoundRect(c.G, new RectangleF(x, y, fillW, h), radius, level);
    }

    private static void DrawBadgeAt(Ctx c, int badge, float x, float baselineY, bool muted)
    {
        float px = 9f * c.S;
        using var brush = new SolidBrush(muted ? c.MutedFg : c.Fg);
        c.G.DrawString(badge.ToString(), c.TextFont(px), brush, new RectangleF(x, baselineY - px, px * 2f, px * 1.3f), c.Left);
    }

    // The small number that tells accounts of one provider apart: the one in the account's name ("Codex 2 - Work"),
    // else the lowest free one with the default account first. Reordering the strip doesn't change it.
    internal static int[] AccountNumbers(IReadOnlyList<ProviderSnapshot> providers)
    {
        var result = new int[providers.Count];
        foreach (var group in providers.Select((p, i) => (p, i)).GroupBy(x => x.p.Kind).Where(g => g.Count() > 1))
        {
            var accounts = group.OrderBy(x => x.p.Key, StringComparer.OrdinalIgnoreCase).ToList();
            var taken = new HashSet<int>();
            foreach (var (p, i) in accounts)
                if (NumberInName(p.Name) is int own && taken.Add(own)) result[i] = own;
            int next = 1;
            foreach (var (_, i) in accounts.Where(x => result[x.i] == 0))
            {
                while (!taken.Add(next)) next++;
                result[i] = next;
            }
        }
        return result;
    }

    // A digit standing on its own, so "Codex 2 - Work" and "Codex (2)" count and "GPT-5" doesn't.
    private static int? NumberInName(string name) =>
        name.Split(' ', '(', ')', '#', ':', ',').FirstOrDefault(w => w.Length == 1 && w[0] is >= '1' and <= '9') is string digit
            ? digit[0] - '0'
            : null;
}
