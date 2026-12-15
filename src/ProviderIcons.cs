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
                    DrawClaude(g, light ? Color.FromArgb(alpha, 204, 98, 60) : Color.FromArgb(alpha, 226, 125, 90));
                    break;
                case ProviderKind.Codex:
                    DrawCodex(g, light ? Color.FromArgb(alpha, 16, 163, 127) : Color.FromArgb(alpha, 56, 206, 168));
                    break;
                case ProviderKind.Cursor:
                    DrawCursor(g, light, alpha);
                    break;
                case ProviderKind.Antigravity:
                    DrawAntigravity(g, light, alpha);
                    break;
                case ProviderKind.GrokBuild:
                    DrawGrok(g, light ? Color.FromArgb(alpha, 108, 70, 214) : Color.FromArgb(alpha, 174, 138, 250));
                    break;
                case ProviderKind.Copilot:
                    DrawCopilot(g, light ? Color.FromArgb(alpha, 9, 105, 218) : Color.FromArgb(alpha, 88, 166, 255));
                    break;
                case ProviderKind.Gemini:
                    DrawGemini(g, light, alpha);
                    break;
                case ProviderKind.Ollama:
                    DrawOllama(g, light ? Color.FromArgb(alpha, 52, 58, 70) : Color.FromArgb(alpha, 224, 228, 238));
                    break;
                case ProviderKind.Amp:
                    DrawAmp(g, light ? Color.FromArgb(alpha, 214, 72, 38) : Color.FromArgb(alpha, 255, 122, 89));
                    break;
                case ProviderKind.Kiro:
                    DrawKiro(g, light ? Color.FromArgb(alpha, 118, 66, 214) : Color.FromArgb(alpha, 166, 128, 255));
                    break;
                case ProviderKind.OpenRouter:
                    DrawOpenRouter(g, light ? Color.FromArgb(alpha, 14, 152, 138) : Color.FromArgb(alpha, 82, 214, 198));
                    break;
                case ProviderKind.Zai:
                    DrawZai(g, light ? Color.FromArgb(alpha, 28, 108, 224) : Color.FromArgb(alpha, 82, 168, 255));
                    break;
                case ProviderKind.OpenCode:
                    DrawOpenCode(g, light ? Color.FromArgb(alpha, 74, 86, 104) : Color.FromArgb(alpha, 176, 188, 208));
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
        for (int i = 0; i < 12; i++)
        {
            double angle = (i * 30.0 - 12.0) * Math.PI / 180.0;
            float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
            float px = -sin, py = cos;
            float outer = (i % 2 == 0) ? 10.4f : 8.8f;
            float inner = 2.4f, wInner = 0.75f, wOuter = (i % 2 == 0) ? 1.15f : 0.95f;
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
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        const float cx = 12f, cy = 12f, hexR = 3.3f, loopOffset = 5.4f, loopR = 4.15f;
        for (int i = 0; i < 6; i++)
        {
            double baseDeg = i * 60.0 - 90.0;
            double rad = baseDeg * Math.PI / 180.0;
            double nextRad = (baseDeg + 60.0) * Math.PI / 180.0;
            float hx0 = cx + (float)Math.Cos(rad) * hexR, hy0 = cy + (float)Math.Sin(rad) * hexR;
            float hx1 = cx + (float)Math.Cos(nextRad) * hexR, hy1 = cy + (float)Math.Sin(nextRad) * hexR;
            double arcCenterRad = (baseDeg + 30.0) * Math.PI / 180.0;
            float acx = cx + (float)Math.Cos(arcCenterRad) * loopOffset, acy = cy + (float)Math.Sin(arcCenterRad) * loopOffset;
            g.DrawArc(pen, acx - loopR, acy - loopR, loopR * 2f, loopR * 2f, (float)(baseDeg - 72.0), 204f);
            double strutRad = (baseDeg + 90.0) * Math.PI / 180.0;
            g.DrawLine(pen, hx0, hy0, hx0 + (float)Math.Cos(strutRad) * 6.2f, hy0 + (float)Math.Sin(strutRad) * 6.2f);
            g.DrawLine(pen, hx0, hy0, hx1, hy1);
        }
    }

    // Faceted isometric 3D cube with directional cursor caret (Cursor cobalt/azure).
    private static void DrawCursor(Graphics g, bool light, int alpha)
    {
        const float cx = 12f, cy = 12f, r = 9.8f;
        PointF V(double deg) => new(cx + (float)Math.Cos(deg * Math.PI / 180.0) * r, cy + (float)Math.Sin(deg * Math.PI / 180.0) * r);
        PointF top = V(-90), topRight = V(-30), botRight = V(30), bottom = V(90), botLeft = V(150), topLeft = V(210), center = new(cx, cy);

        Color topCol = light ? Color.FromArgb(alpha, 128, 174, 245) : Color.FromArgb(alpha, 92, 138, 214);
        Color leftCol = light ? Color.FromArgb(alpha, 66, 118, 214) : Color.FromArgb(alpha, 118, 168, 245);
        Color rightCol = light ? Color.FromArgb(alpha, 38, 86, 184) : Color.FromArgb(alpha, 168, 208, 255);
        Color caretCol = light ? Color.FromArgb(alpha, 24, 62, 148) : Color.FromArgb(alpha, 224, 240, 255);

        using (var b = new SolidBrush(topCol)) g.FillPolygon(b, new[] { top, topRight, center, topLeft });
        using (var b = new SolidBrush(leftCol)) g.FillPolygon(b, new[] { topLeft, center, bottom, botLeft });
        using (var b = new SolidBrush(rightCol)) g.FillPolygon(b, new[] { topRight, botRight, bottom, center });
        using (var b = new SolidBrush(caretCol)) g.FillPolygon(b, new[] { top, topRight, center });
    }

    // Sweeping tapered arch / floating A-wing with Google 4-color spectrum (Antigravity).
    private static void DrawAntigravity(Graphics g, bool light, int alpha)
    {
        using var path = new GraphicsPath();
        path.AddBezier(new PointF(3.8f, 20.2f), new PointF(6.2f, 11.4f), new PointF(9.2f, 3.2f), new PointF(12.0f, 3.2f));
        path.AddBezier(new PointF(12.0f, 3.2f), new PointF(14.8f, 3.2f), new PointF(17.8f, 11.4f), new PointF(20.2f, 20.2f));
        path.AddBezier(new PointF(20.2f, 20.2f), new PointF(19.6f, 21.4f), new PointF(17.6f, 21.1f), new PointF(16.6f, 19.3f));
        path.AddBezier(new PointF(16.6f, 19.3f), new PointF(14.5f, 15.2f), new PointF(13.3f, 12.6f), new PointF(12.0f, 12.6f));
        path.AddBezier(new PointF(12.0f, 12.6f), new PointF(10.7f, 12.6f), new PointF(9.5f, 15.2f), new PointF(7.4f, 19.3f));
        path.AddBezier(new PointF(7.4f, 19.3f), new PointF(6.4f, 21.1f), new PointF(4.4f, 21.4f), new PointF(3.8f, 20.2f));
        path.CloseFigure();

        using var brush = new LinearGradientBrush(new PointF(3.5f, 20.5f), new PointF(20.5f, 4.0f),
            Color.FromArgb(alpha, 234, 67, 53), Color.FromArgb(alpha, 66, 133, 244));
        brush.InterpolationColors = new ColorBlend
        {
            Positions = new[] { 0.0f, 0.34f, 0.66f, 1.0f },
            Colors = light
                ? new[] { Color.FromArgb(alpha, 226, 62, 48), Color.FromArgb(alpha, 236, 168, 4), Color.FromArgb(alpha, 38, 156, 72), Color.FromArgb(alpha, 52, 118, 232) }
                : new[] { Color.FromArgb(alpha, 255, 108, 94), Color.FromArgb(alpha, 255, 209, 72), Color.FromArgb(alpha, 82, 204, 116), Color.FromArgb(alpha, 106, 168, 255) },
        };
        g.FillPath(brush, path);
    }

    // Slashed orbit ring (Grok Build violet-indigo).
    private static void DrawGrok(Graphics g, Color color)
    {
        using var ringPen = new Pen(color, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(ringPen, 4.6f, 5.2f, 14.8f, 14.8f, 30f, 285f);
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[] { new PointF(3.2f, 19.8f), new PointF(18.6f, 3.2f), new PointF(21.0f, 3.8f), new PointF(5.4f, 21.2f) });
    }

    // Pilot visor goggles + dual eyes (GitHub Copilot).
    private static void DrawCopilot(Graphics g, Color color)
    {
        using var pen = new Pen(color, 2.0f) { LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        using var visor = DrawingUtils.RoundRect(new RectangleF(3.0f, 7.2f, 18.0f, 10.6f), 4.2f);
        g.DrawPath(pen, visor);
        // Helmet brow curve
        g.DrawArc(pen, 5.4f, 3.4f, 13.2f, 7.6f, 185f, 170f);
        // Dual visor eyes
        g.FillRectangle(brush, 7.4f, 10.5f, 2.6f, 4.2f);
        g.FillRectangle(brush, 14.0f, 10.5f, 2.6f, 4.2f);
    }

    // 4-point Gemini star diamond (blue-violet gradient).
    private static void DrawGemini(Graphics g, bool light, int alpha)
    {
        using var path = new GraphicsPath();
        path.AddBezier(new PointF(12, 2.2f), new PointF(12.8f, 8.8f), new PointF(15.2f, 11.2f), new PointF(21.8f, 12));
        path.AddBezier(new PointF(21.8f, 12), new PointF(15.2f, 12.8f), new PointF(12.8f, 15.2f), new PointF(12, 21.8f));
        path.AddBezier(new PointF(12, 21.8f), new PointF(11.2f, 15.2f), new PointF(8.8f, 12.8f), new PointF(2.2f, 12));
        path.AddBezier(new PointF(2.2f, 12), new PointF(8.8f, 11.2f), new PointF(11.2f, 8.8f), new PointF(12, 2.2f));
        path.CloseFigure();

        using var brush = new LinearGradientBrush(new PointF(2, 2), new PointF(22, 22),
            light ? Color.FromArgb(alpha, 46, 116, 236) : Color.FromArgb(alpha, 96, 165, 255),
            light ? Color.FromArgb(alpha, 136, 76, 224) : Color.FromArgb(alpha, 180, 132, 255));
        g.FillPath(brush, path);
    }

    // Minimalist Ollama llama silhouette.
    private static void DrawOllama(Graphics g, Color color)
    {
        using var pen = new Pen(color, 1.9f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        // Ears
        g.DrawArc(pen, 5.2f, 2.8f, 4.6f, 8.4f, 160f, 220f);
        g.DrawArc(pen, 14.2f, 2.8f, 4.6f, 8.4f, 160f, 220f);
        // Face outline
        using var head = DrawingUtils.RoundRect(new RectangleF(4.8f, 8.2f, 14.4f, 12.4f), 5.4f);
        g.DrawPath(pen, head);
        // Eyes
        g.FillEllipse(brush, 8.2f, 12.4f, 2.2f, 2.2f);
        g.FillEllipse(brush, 13.6f, 12.4f, 2.2f, 2.2f);
    }

    // Bold Amp bolt-chevron mark.
    private static void DrawAmp(Graphics g, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[]
        {
            new PointF(13.8f, 2.4f),
            new PointF(4.6f, 13.4f),
            new PointF(11.2f, 13.4f),
            new PointF(9.6f, 21.6f),
            new PointF(19.4f, 10.4f),
            new PointF(12.8f, 10.4f),
        });
    }

    // Kiro geometric ghost/shield silhouette.
    private static void DrawKiro(Graphics g, Color color)
    {
        using var path = new GraphicsPath();
        path.AddArc(4.8f, 3.0f, 14.4f, 13.0f, 180f, 180f);
        path.AddLine(19.2f, 9.5f, 19.2f, 19.8f);
        path.AddLine(19.2f, 19.8f, 15.6f, 17.6f);
        path.AddLine(15.6f, 17.6f, 12.0f, 20.6f);
        path.AddLine(12.0f, 20.6f, 8.4f, 17.6f);
        path.AddLine(8.4f, 17.6f, 4.8f, 19.8f);
        path.CloseFigure();
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    // OpenRouter branching 3-node router mark.
    private static void DrawOpenRouter(Graphics g, Color color)
    {
        using var pen = new Pen(color, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(color);
        g.DrawLine(pen, 5.2f, 12.0f, 17.8f, 6.2f);
        g.DrawLine(pen, 5.2f, 12.0f, 17.8f, 17.8f);
        g.FillEllipse(brush, 3.0f, 9.6f, 4.8f, 4.8f);
        g.FillEllipse(brush, 15.8f, 3.8f, 4.8f, 4.8f);
        g.FillEllipse(brush, 15.8f, 15.4f, 4.8f, 4.8f);
    }

    // Z.ai bold geometric Z mark.
    private static void DrawZai(Graphics g, Color color)
    {
        using var pen = new Pen(color, 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, new[]
        {
            new PointF(5.2f, 5.4f),
            new PointF(18.8f, 5.4f),
            new PointF(5.2f, 18.6f),
            new PointF(18.8f, 18.6f),
        });
    }

    // OpenCode nested minimal frame mark.
    private static void DrawOpenCode(Graphics g, Color color)
    {
        using var pen = new Pen(color, 2.2f);
        using var outer = DrawingUtils.RoundRect(new RectangleF(3.6f, 3.6f, 16.8f, 16.8f), 2.5f);
        g.DrawPath(pen, outer);
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, 8.6f, 8.6f, 6.8f, 6.8f);
    }
}
