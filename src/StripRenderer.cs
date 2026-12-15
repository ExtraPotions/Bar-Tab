using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace BarTab;

// Provider is null for the idle tile shown when no providers are enabled.
internal sealed record StripCell(Rectangle Bounds, ProviderSnapshot? Provider);

internal static class StripRenderer
{
    public static (Bitmap Bitmap, List<StripCell> Cells) Render(
        IReadOnlyList<ProviderSnapshot> providers,
        TaskbarStyle style,
        DisplayMagnitude magnitude,
        int height,
        bool light,
        int hoverIndex,
        int activeIndex = -1)
    {
        float s = MathF.Max(1f, height / 48f);
        int cellPadV = (int)MathF.Round(4f * s);
        int cellH = Math.Max(20, height - cellPadV * 2);
        int gap = (int)MathF.Round(2f * s);
        int outerPad = (int)MathF.Round(4f * s);

        if (providers.Count == 0)
        {
            int tileW = (int)MathF.Round(34f * s);
            int totalW = outerPad * 2 + tileW;
            var bmp = new Bitmap(totalW, height, PixelFormat.Format32bppPArgb);
            var cellRect = new Rectangle(outerPad, cellPadV, tileW, cellH);
            using var g = CreateGraphics(bmp);
            DrawTileBackplate(g, cellRect, hoverIndex == 0, activeIndex == 0, light, s);
            float markSz = 20f * s;
            DrawingUtils.DrawAppMark(g, new RectangleF(
                cellRect.X + (cellRect.Width - markSz) / 2f,
                cellRect.Y + (cellRect.Height - markSz) / 2f,
                markSz, markSz), light, muted: true);
            return (bmp, new List<StripCell> { new(cellRect, null) });
        }

        // Duplicate-kind numbering (e.g. multiple Codex accounts get C1, C2).
        var dupIndex = ComputeDuplicateIndices(providers);
        int perTileW = (int)MathF.Round((style == TaskbarStyle.Bar ? 34f : 38f) * s);
        int width = outerPad * 2 + providers.Count * perTileW + Math.Max(0, providers.Count - 1) * gap;

        var resultBmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var cells = new List<StripCell>(providers.Count);
        using (var g = CreateGraphics(resultBmp))
        {
            using var pctFont = new Font(DrawingUtils.SemiboldFamilyName, 10.5f * s, GraphicsUnit.Pixel);
            using var center = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
            };

            Color trackColor = light ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(44, 255, 255, 255);
            Color mutedText = light ? Color.FromArgb(120, 26, 26, 26) : Color.FromArgb(140, 255, 255, 255);

            int x = outerPad;
            for (int i = 0; i < providers.Count; i++)
            {
                var p = providers[i];
                var rect = new Rectangle(x, cellPadV, perTileW, cellH);
                cells.Add(new StripCell(rect, p));

                DrawTileBackplate(g, rect, i == hoverIndex, i == activeIndex, light, s);

                var tight = p.MostConstrainedWindow;
                bool muted = !p.HasValidReading || p.IsStale;

                float badgeSz = 18f * s;
                float iconW = dupIndex[i] > 0 ? 23f * s : badgeSz;
                float badgeX = rect.X + (rect.Width - iconW) / 2f;
                float badgeY = rect.Y + 4f * s;
                DrawingUtils.DrawProviderIcon(g, new RectangleF(badgeX, badgeY, iconW, badgeSz),
                    p.Kind, dupIndex[i], light, muted, s);

                if (style == TaskbarStyle.Bar)
                {
                    float barW = 24f * s;
                    float barH = 5f * s;
                    float barX = rect.X + (rect.Width - barW) / 2f;
                    float barY = rect.Bottom - barH - 5f * s;
                    float barR = 2f * s;
                    var trackRect = new RectangleF(barX, barY, barW, barH);
                    DrawingUtils.FillRoundRect(g, trackRect, barR, trackColor);

                    if (tight is not null)
                    {
                        double pctVal = magnitude == DisplayMagnitude.Left ? tight.PercentLeft : tight.ClampedUsed;
                        float ratio = (float)Math.Clamp(pctVal / 100.0, 0.0, 1.0);
                        float fillW = MathF.Max(ratio > 0.005f ? 3f * s : 0f, barW * ratio);
                        if (fillW > 0.5f)
                        {
                            Color fill = p.IsStale
                                ? Color.FromArgb(150, DrawingUtils.RemainingLevelColor(tight.PercentLeft, light))
                                : DrawingUtils.RemainingLevelColor(tight.PercentLeft, light);
                            DrawingUtils.FillRoundRect(g, new RectangleF(barX, barY, fillW, barH), barR, fill);
                        }
                    }
                }
                else
                {
                    string text = tight is not null ? Formatters.FormatShortPercent(tight, magnitude) : "--";
                    Color fg = tight is null
                        ? mutedText
                        : (p.IsStale
                            ? Color.FromArgb(165, DrawingUtils.RemainingLevelColor(tight.PercentLeft, light))
                            : DrawingUtils.RemainingLevelColor(tight.PercentLeft, light));
                    using var brush = new SolidBrush(fg);
                    var textRect = new RectangleF(rect.X, rect.Bottom - 15f * s, rect.Width, 13f * s);
                    g.DrawString(text, pctFont, brush, textRect, center);
                }

                x += perTileW + gap;
            }
        }

        return (resultBmp, cells);
    }

    private static int[] ComputeDuplicateIndices(IReadOnlyList<ProviderSnapshot> providers)
    {
        var result = new int[providers.Count];
        foreach (var group in providers.Select((p, i) => (p.Kind, i)).GroupBy(x => x.Kind).Where(g => g.Count() > 1))
        {
            int n = 1;
            foreach (var (_, i) in group) result[i] = n++;
        }
        return result;
    }

    private static Graphics CreateGraphics(Bitmap bmp)
    {
        var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        return g;
    }

    private static void DrawTileBackplate(Graphics g, Rectangle rect, bool hovered, bool active, bool light, float s)
    {
        if (!hovered && !active) return;
        Color fill = active
            ? (light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255))
            : (light ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255));
        Color border = light ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);
        float r = 4f * s;
        DrawingUtils.FillRoundRect(g, rect, r, fill);
        DrawingUtils.DrawRoundRect(g, new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f), r, border, 1f);
    }
}
