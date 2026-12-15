using System.Drawing;
using System.Drawing.Drawing2D;

namespace BarTab;

// Pure GDI+ vector provider icons (no external bitmaps), scaled cleanly for both
// 16-18 px taskbar tiles and 18-20 px flyout/settings rows.
internal static class ProviderIcons
{
    public static void Draw(Graphics g, RectangleF rect, ProviderKind kind, Color color)
    {
        var state = g.Save();
        try
        {
            g.TranslateTransform(rect.X, rect.Y);
            float s = MathF.Min(rect.Width, rect.Height) / 24f;
            float ox = (rect.Width - 24f * s) / 2f;
            float oy = (rect.Height - 24f * s) / 2f;
            g.TranslateTransform(ox, oy);
            g.ScaleTransform(s, s);

            switch (kind)
            {
                case ProviderKind.Claude:
                    DrawClaude(g, color);
                    break;
                case ProviderKind.Codex:
                    DrawCodex(g, color);
                    break;
                case ProviderKind.Cursor:
                    DrawCursor(g, color);
                    break;
                case ProviderKind.Antigravity:
                    DrawAntigravity(g, color);
                    break;
                case ProviderKind.GrokBuild:
                    DrawGrok(g, color);
                    break;
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    // 12-spoke tapered sunburst with solid hub (Claude).
    private static void DrawClaude(Graphics g, Color color)
    {
        using var brush = new SolidBrush(color);
        const float cx = 12f, cy = 12f;
        const int rays = 12;
        for (int i = 0; i < rays; i++)
        {
            double angle = (i * 30.0 - 12.0) * Math.PI / 180.0;
            float cos = (float)Math.Cos(angle);
            float sin = (float)Math.Sin(angle);
            float px = -sin, py = cos;

            float outer = (i % 2 == 0) ? 10.4f : 8.8f;
            float inner = 2.4f;
            float wInner = 0.75f;
            float wOuter = (i % 2 == 0) ? 1.15f : 0.95f;

            var pts = new[]
            {
                new PointF(cx + cos * inner - px * wInner, cy + sin * inner - py * wInner),
                new PointF(cx + cos * outer - px * wOuter, cy + sin * outer - py * wOuter),
                new PointF(cx + cos * (outer + 0.6f), cy + sin * (outer + 0.6f)),
                new PointF(cx + cos * outer + px * wOuter, cy + sin * outer + py * wOuter),
                new PointF(cx + cos * inner + px * wInner, cy + sin * inner + py * wInner),
            };
            g.FillPolygon(brush, pts);
        }
        g.FillEllipse(brush, cx - 3.0f, cy - 3.0f, 6.0f, 6.0f);
    }

    // 6-fold interlocking hexagonal blossom knot (Codex / OpenAI).
    private static void DrawCodex(Graphics g, Color color)
    {
        using var pen = new Pen(color, 1.75f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };

        const float cx = 12f, cy = 12f;
        const float hexR = 3.3f;
        const float loopOffset = 5.4f;
        const float loopR = 4.15f;

        for (int i = 0; i < 6; i++)
        {
            double baseDeg = i * 60.0 - 90.0;
            double rad = baseDeg * Math.PI / 180.0;
            double nextRad = (baseDeg + 60.0) * Math.PI / 180.0;

            // Inner hexagon edge segment extending cleanly into the outer petal arc.
            float hx0 = cx + (float)Math.Cos(rad) * hexR;
            float hy0 = cy + (float)Math.Sin(rad) * hexR;
            float hx1 = cx + (float)Math.Cos(nextRad) * hexR;
            float hy1 = cy + (float)Math.Sin(nextRad) * hexR;

            double arcCenterRad = (baseDeg + 30.0) * Math.PI / 180.0;
            float acx = cx + (float)Math.Cos(arcCenterRad) * loopOffset;
            float acy = cy + (float)Math.Sin(arcCenterRad) * loopOffset;

            // Outer petal arc (~205 degrees)
            float startAngle = (float)(baseDeg - 72.0);
            g.DrawArc(pen, acx - loopR, acy - loopR, loopR * 2f, loopR * 2f, startAngle, 204f);

            // Strut connecting the inner hexagon edge out to the petal
            double strutRad = (baseDeg + 90.0) * Math.PI / 180.0;
            float sx = hx0 + (float)Math.Cos(strutRad) * 6.2f;
            float sy = hy0 + (float)Math.Sin(strutRad) * 6.2f;
            g.DrawLine(pen, hx0, hy0, sx, sy);
            g.DrawLine(pen, hx0, hy0, hx1, hy1);
        }
    }

    // Faceted isometric 3D cube with directional cursor caret (Cursor).
    private static void DrawCursor(Graphics g, Color color)
    {
        const float cx = 12f, cy = 12f, r = 9.8f;
        PointF Vertex(double deg)
        {
            double rad = deg * Math.PI / 180.0;
            return new PointF(cx + (float)Math.Cos(rad) * r, cy + (float)Math.Sin(rad) * r);
        }

        var top = Vertex(-90);
        var topRight = Vertex(-30);
        var botRight = Vertex(30);
        var bottom = Vertex(90);
        var botLeft = Vertex(150);
        var topLeft = Vertex(210);
        var center = new PointF(cx, cy);

        // Top face (softest tone)
        using (var topBrush = new SolidBrush(Color.FromArgb((int)(color.A * 0.42f), color.R, color.G, color.B)))
            g.FillPolygon(topBrush, new[] { top, topRight, center, topLeft });

        // Left face (medium tone)
        using (var leftBrush = new SolidBrush(Color.FromArgb((int)(color.A * 0.68f), color.R, color.G, color.B)))
            g.FillPolygon(leftBrush, new[] { topLeft, center, bottom, botLeft });

        // Right face (brightest tone)
        using (var rightBrush = new SolidBrush(Color.FromArgb((int)(color.A * 0.96f), color.R, color.G, color.B)))
            g.FillPolygon(rightBrush, new[] { topRight, botRight, bottom, center });

        // Crisp inner directional cursor triangle on the upper-right facet
        using (var caretBrush = new SolidBrush(color))
            g.FillPolygon(caretBrush, new[] { top, topRight, center });
    }

    // Sweeping tapered arch / floating A-wing (Antigravity).
    private static void DrawAntigravity(Graphics g, Color color)
    {
        using var path = new GraphicsPath();
        // Outer sweeping arch from left foot up to rounded peak and down to right foot
        path.AddBezier(
            new PointF(3.8f, 20.2f),
            new PointF(6.2f, 11.4f),
            new PointF(9.2f, 3.2f),
            new PointF(12.0f, 3.2f));
        path.AddBezier(
            new PointF(12.0f, 3.2f),
            new PointF(14.8f, 3.2f),
            new PointF(17.8f, 11.4f),
            new PointF(20.2f, 20.2f));
        // Right rounded foot
        path.AddBezier(
            new PointF(20.2f, 20.2f),
            new PointF(19.6f, 21.4f),
            new PointF(17.6f, 21.1f),
            new PointF(16.6f, 19.3f));
        // Inner floating arch curve
        path.AddBezier(
            new PointF(16.6f, 19.3f),
            new PointF(14.5f, 15.2f),
            new PointF(13.3f, 12.6f),
            new PointF(12.0f, 12.6f));
        path.AddBezier(
            new PointF(12.0f, 12.6f),
            new PointF(10.7f, 12.6f),
            new PointF(9.5f, 15.2f),
            new PointF(7.4f, 19.3f));
        // Left rounded foot
        path.AddBezier(
            new PointF(7.4f, 19.3f),
            new PointF(6.4f, 21.1f),
            new PointF(4.4f, 21.4f),
            new PointF(3.8f, 20.2f));
        path.CloseFigure();

        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    // Slashed orbit ring (Grok Build).
    private static void DrawGrok(Graphics g, Color color)
    {
        using var ringPen = new Pen(color, 2.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        // Open orbit circle (gap at upper-right where the diagonal slash breaks out)
        g.DrawArc(ringPen, 4.6f, 5.2f, 14.8f, 14.8f, 30f, 285f);

        // Bold diagonal ascending slash cutting across the orbit
        using var slashPath = new GraphicsPath();
        slashPath.AddPolygon(new[]
        {
            new PointF(3.2f, 19.8f),
            new PointF(18.6f, 3.2f),
            new PointF(21.0f, 3.8f),
            new PointF(5.4f, 21.2f),
        });
        using var brush = new SolidBrush(color);
        g.FillPath(brush, slashPath);
    }
}
