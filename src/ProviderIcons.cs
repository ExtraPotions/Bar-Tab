using System.Drawing;
using System.Drawing.Drawing2D;

namespace BarTab;

// Pure GDI+ vector provider icons with brand color palettes tuned for both dark and light
// Windows 11 surfaces (softened when muted/stale).
internal static class ProviderIcons
{
    public static void Draw(Graphics g, RectangleF rect, ProviderKind kind, bool light, bool muted)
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

            int alpha = muted ? 135 : 255;
            switch (kind)
            {
                case ProviderKind.Claude:
                    DrawClaude(g, light
                        ? Color.FromArgb(alpha, 204, 98, 60)
                        : Color.FromArgb(alpha, 226, 125, 90));
                    break;
                case ProviderKind.Codex:
                    DrawCodex(g, light
                        ? Color.FromArgb(alpha, 16, 163, 127)
                        : Color.FromArgb(alpha, 56, 206, 168));
                    break;
                case ProviderKind.Cursor:
                    DrawCursor(g, light, alpha);
                    break;
                case ProviderKind.Antigravity:
                    DrawAntigravity(g, light, alpha);
                    break;
                case ProviderKind.GrokBuild:
                    DrawGrok(g, light
                        ? Color.FromArgb(alpha, 108, 70, 214)
                        : Color.FromArgb(alpha, 174, 138, 250));
                    break;
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    // 12-spoke tapered sunburst with solid hub (Claude terracotta).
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

    // 6-fold interlocking hexagonal blossom knot (Codex / OpenAI teal).
    private static void DrawCodex(Graphics g, Color color)
    {
        using var pen = new Pen(color, 1.8f)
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

            float hx0 = cx + (float)Math.Cos(rad) * hexR;
            float hy0 = cy + (float)Math.Sin(rad) * hexR;
            float hx1 = cx + (float)Math.Cos(nextRad) * hexR;
            float hy1 = cy + (float)Math.Sin(nextRad) * hexR;

            double arcCenterRad = (baseDeg + 30.0) * Math.PI / 180.0;
            float acx = cx + (float)Math.Cos(arcCenterRad) * loopOffset;
            float acy = cy + (float)Math.Sin(arcCenterRad) * loopOffset;

            float startAngle = (float)(baseDeg - 72.0);
            g.DrawArc(pen, acx - loopR, acy - loopR, loopR * 2f, loopR * 2f, startAngle, 204f);

            double strutRad = (baseDeg + 90.0) * Math.PI / 180.0;
            float sx = hx0 + (float)Math.Cos(strutRad) * 6.2f;
            float sy = hy0 + (float)Math.Sin(strutRad) * 6.2f;
            g.DrawLine(pen, hx0, hy0, sx, sy);
            g.DrawLine(pen, hx0, hy0, hx1, hy1);
        }
    }

    // Faceted isometric 3D cube with directional cursor caret (Cursor cobalt/azure).
    private static void DrawCursor(Graphics g, bool light, int alpha)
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

        Color topCol = light ? Color.FromArgb(alpha, 128, 174, 245) : Color.FromArgb(alpha, 92, 138, 214);
        Color leftCol = light ? Color.FromArgb(alpha, 66, 118, 214) : Color.FromArgb(alpha, 118, 168, 245);
        Color rightCol = light ? Color.FromArgb(alpha, 38, 86, 184) : Color.FromArgb(alpha, 168, 208, 255);
        Color caretCol = light ? Color.FromArgb(alpha, 24, 62, 148) : Color.FromArgb(alpha, 224, 240, 255);

        using (var topBrush = new SolidBrush(topCol))
            g.FillPolygon(topBrush, new[] { top, topRight, center, topLeft });
        using (var leftBrush = new SolidBrush(leftCol))
            g.FillPolygon(leftBrush, new[] { topLeft, center, bottom, botLeft });
        using (var rightBrush = new SolidBrush(rightCol))
            g.FillPolygon(rightBrush, new[] { topRight, botRight, bottom, center });
        using (var caretBrush = new SolidBrush(caretCol))
            g.FillPolygon(caretBrush, new[] { top, topRight, center });
    }

    // Sweeping tapered arch / floating A-wing with Google 4-color spectrum (Antigravity).
    private static void DrawAntigravity(Graphics g, bool light, int alpha)
    {
        using var path = new GraphicsPath();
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
        path.AddBezier(
            new PointF(20.2f, 20.2f),
            new PointF(19.6f, 21.4f),
            new PointF(17.6f, 21.1f),
            new PointF(16.6f, 19.3f));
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
        path.AddBezier(
            new PointF(7.4f, 19.3f),
            new PointF(6.4f, 21.1f),
            new PointF(4.4f, 21.4f),
            new PointF(3.8f, 20.2f));
        path.CloseFigure();

        using var brush = new LinearGradientBrush(
            new PointF(3.5f, 20.5f),
            new PointF(20.5f, 4.0f),
            Color.FromArgb(alpha, 234, 67, 53),
            Color.FromArgb(alpha, 66, 133, 244));

        var blend = new ColorBlend
        {
            Positions = new[] { 0.0f, 0.34f, 0.66f, 1.0f },
            Colors = light
                ? new[]
                {
                    Color.FromArgb(alpha, 226, 62, 48),  // Red
                    Color.FromArgb(alpha, 236, 168, 4),  // Amber-Yellow
                    Color.FromArgb(alpha, 38, 156, 72),  // Green
                    Color.FromArgb(alpha, 52, 118, 232), // Blue
                }
                : new[]
                {
                    Color.FromArgb(alpha, 255, 108, 94),  // Coral-Red
                    Color.FromArgb(alpha, 255, 209, 72),  // Warm Yellow
                    Color.FromArgb(alpha, 82, 204, 116),  // Bright Green
                    Color.FromArgb(alpha, 106, 168, 255), // Bright Blue
                },
        };
        brush.InterpolationColors = blend;
        g.FillPath(brush, path);
    }

    // Slashed orbit ring (Grok Build violet-indigo).
    private static void DrawGrok(Graphics g, Color color)
    {
        using var ringPen = new Pen(color, 2.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        g.DrawArc(ringPen, 4.6f, 5.2f, 14.8f, 14.8f, 30f, 285f);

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
