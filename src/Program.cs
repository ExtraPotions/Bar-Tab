using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace BarTab;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "--list" or "--render" or "--startup")
        {
            AttachParentConsole();
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            return args[0] switch
            {
                "--list" => List(args.Contains("--t3")),
                "--render" => Render(args.Length > 1 ? args[1] : "preview.png"),
                _ => Startup(args.Length > 1 ? args[1] : ""),
            };
        }

        using var mutex = new Mutex(true, @"Local\ExtraPotions.BarTab", out bool first);
        if (!first && args.Length > 0 && args[0] == Updater.AfterUpdateArg)
        {
            // Started by an update: wait for the previous copy to exit and release the mutex.
            try { first = mutex.WaitOne(20000); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first) return 0;
        Updater.CleanupOld();

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"fatal: {e.ExceptionObject}");
        using var app = new Controller();
        Win32Window.RunMessageLoop();
        return 0;
    }

    private static int List(bool forceT3)
    {
        var settings = Settings.Load();
        if (forceT3) settings.UseT3CodeSource = true;

        using var usage = new UsageManager();
        usage.RefreshAllAsync(settings, force: true, allowAlerts: false).GetAwaiter().GetResult();
        var snaps = usage.GetOrderedSnapshots(settings);
        var now = DateTimeOffset.UtcNow;

        foreach (var s in snaps)
        {
            string plan = string.IsNullOrWhiteSpace(s.Plan) ? "" : $" [{s.Plan}]";
            Console.WriteLine($"{s.Name}{plan} ({s.Source}){(s.IsStale ? "  OUT OF DATE" : "")}");
            if (!s.HasValidReading)
            {
                Console.WriteLine($"  {s.FailureMessage ?? "Unavailable"}");
                continue;
            }
            foreach (var w in s.Windows)
            {
                string pct = Formatters.FormatWindowPercent(w, settings.Magnitude);
                string? reset = Formatters.FormatResetLine(w, now, settings.Countdown);
                Console.WriteLine($"  {w.Label,-32} {pct,-12} {reset ?? ""}");
            }
            if (s.BankedResets is BankedResets b)
                Console.WriteLine($"  {Formatters.FormatBankedResets(b, s.Kind)}");
        }
        foreach (var t in TaskbarLocator.Enumerate())
            Console.WriteLine($"taskbar {t.DeviceName}{(t.IsPrimary ? " (main)" : "")}  anchor {TaskbarLocator.Locate(t.Handle)}");
        Console.WriteLine($"display: {settings.Magnitude}  countdown: {settings.Countdown}  style: {settings.TaskbarStyle}  layout: {settings.StripLayout}  strip: {(settings.ShowTaskbarStrip ? "on" : "off")}  tray: {(settings.ShowTrayIcon ? "on" : "off")}  t3: {(settings.UseT3CodeSource ? "on" : "off")}  startup: {(Controller.StartupEnabled() ? "on" : "off")}");
        return 0;
    }

    // Exports a high-DPI preview sheet showing taskbar strips, usage flyout (dark + light),
    // and Settings tabs (General, Providers, Alerts) for visual inspection and docs.
    private static int Render(string path)
    {
        // Invented accounts and figures, at a fixed local time so the sheet looks the same in every time zone.
        var noon = new DateTime(2027, 2, 3, 12, 0, 0);
        var now = new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon));
        var sample = new List<ProviderSnapshot>
        {
            new("claude", ProviderKind.Claude, "Claude", "Pro", "CLI",
                new[]
                {
                    new QuotaWindow("five_hour", "5-hour", 20, now.AddHours(2).AddMinutes(30)),
                    new QuotaWindow("seven_day", "Weekly", 35, now.AddDays(3).AddHours(21)),
                    new QuotaWindow("fable", "Weekly · Fable", 45, now.AddDays(3).AddHours(21)),
                },
                null, now.AddMinutes(-2)),
            new("codex", ProviderKind.Codex, "Codex", "Plus", "CLI",
                new[]
                {
                    new QuotaWindow("weekly", "Weekly", 10, now.AddDays(5).AddHours(6)),
                },
                null, now.AddSeconds(-15)),
            new("codex:work", ProviderKind.Codex, "Codex (work)", "Business", "CLI",
                new[]
                {
                    new QuotaWindow("5h", "5-hour", 5, now.AddHours(4)),
                    new QuotaWindow("weekly", "Weekly", 60, now.AddDays(4).AddHours(2), RunsOutAt: now.AddDays(2)),
                },
                new BankedResets(1, now.AddDays(12), CanConsume: true), now.AddSeconds(-15)),
            new("copilot", ProviderKind.Copilot, "GitHub Copilot", "Pro", "gh CLI",
                new[]
                {
                    new QuotaWindow("chat", "Chat", 25, now.AddDays(26)),
                    new QuotaWindow("completions", "Completions", 5, now.AddDays(26)),
                },
                null, now.AddMinutes(-1)),
            new("antigravity", ProviderKind.Antigravity, "Antigravity", null, "CLI",
                new[]
                {
                    new QuotaWindow("gemini_w", "Gemini · Weekly", 30, now.AddDays(6).AddHours(1)),
                    new QuotaWindow("3p_w", "Claude & GPT · Weekly", 85, now.AddDays(1).AddHours(5)),
                },
                null, now.AddMinutes(-3)),
            new("openrouter", ProviderKind.OpenRouter, "OpenRouter", "Pay-as-you-go", "API key",
                new[]
                {
                    new QuotaWindow("credits", "Credits ($7.00 left)", 30, null),
                },
                null, now.AddMinutes(-24), ProviderFailureKind.Offline, "Offline", IsStale: true),
        };

        var configurable = new List<(string, ProviderKind, string)>
        {
            ("claude", ProviderKind.Claude, "Claude"),
            ("codex", ProviderKind.Codex, "Codex"),
            ("codex:work", ProviderKind.Codex, "Codex (work)"),
            ("copilot", ProviderKind.Copilot, "GitHub Copilot"),
            ("antigravity", ProviderKind.Antigravity, "Antigravity"),
            ("openrouter", ProviderKind.OpenRouter, "OpenRouter"),
            ("ollama", ProviderKind.Ollama, "Ollama"),
            ("amp", ProviderKind.Amp, "Amp"),
            ("kiro", ProviderKind.Kiro, "Kiro"),
            ("zai", ProviderKind.Zai, "Z.ai"),
            ("opencode", ProviderKind.OpenCode, "OpenCode"),
        };

        var settings = new Settings
        {
            Magnitude = DisplayMagnitude.Left,
            Countdown = CountdownStyle.Detailed,
            TaskbarStyle = TaskbarStyle.Bar,
            ShowTaskbarStrip = true,
            ShowTrayIcon = true,
            ShowBankedResets = true,
            AllowUseBankedResets = true,
            AutoUseBankedResetAtLimit = false,
            UseT3CodeSource = true,
            BackgroundRefresh = true,
            BackgroundIntervalMinutes = 15,
            AlertNearLimit = true,
            AlertThresholdUsedPercent = 80,
            AlertReached = true,
            AlertReset = true,
        };
        settings.SetEnabled("copilot", true);
        settings.SetEnabled("openrouter", true);
        settings.SetSelectedBucket("antigravity", "gemini_w");

        const float scale = 1.5f;
        bool SampleHasKey(string k) => k is "openrouter" or "zai";
        var darkUsage = FlyoutPanel.Render(new FlyoutState(FlyoutTab.Usage, sample, configurable, settings, true, null, now, HasApiKey: SampleHasKey), scale, false, 1800, acrylic: true).Bitmap;
        var lightUsage = FlyoutPanel.Render(new FlyoutState(FlyoutTab.Usage, sample, configurable, settings, true, null, now, HasApiKey: SampleHasKey), scale, true, 1800, acrylic: true).Bitmap;
        var darkGen = FlyoutPanel.Render(new FlyoutState(FlyoutTab.SettingsGeneral, sample, configurable, settings, true, null, now, HasApiKey: SampleHasKey), scale, false, 1800, acrylic: true).Bitmap;
        var darkProv = FlyoutPanel.Render(new FlyoutState(FlyoutTab.SettingsProviders, sample, configurable, settings, true, null, now, HasApiKey: SampleHasKey), scale, false, 1800, acrylic: true).Bitmap;
        var darkAlerts = FlyoutPanel.Render(new FlyoutState(FlyoutTab.SettingsAlerts, sample, configurable, settings, true, null, now, HasApiKey: SampleHasKey), scale, false, 1800, acrylic: true).Bitmap;

        int tbH = (int)(48 * scale);
        var styles = Enum.GetValues<TaskbarStyle>();
        var darkSideStrips = styles.Select(st => StripRenderer.Render(sample, st, StripLayout.SideBySide, DisplayMagnitude.Left, settings, tbH, false, 1).Bitmap).ToArray();
        var darkStackStrips = styles.Select(st => StripRenderer.Render(sample, st, StripLayout.Stacked, DisplayMagnitude.Left, settings, tbH, false, 1).Bitmap).ToArray();
        var lightSideStrips = styles.Select(st => StripRenderer.Render(sample, st, StripLayout.SideBySide, DisplayMagnitude.Left, settings, tbH, true, 1).Bitmap).ToArray();
        var lightStackStrips = styles.Select(st => StripRenderer.Render(sample, st, StripLayout.Stacked, DisplayMagnitude.Left, settings, tbH, true, 1).Bitmap).ToArray();

        try
        {
            int pad = 28;
            int colW = darkUsage.Width;
            int stripRowH = tbH + 12;
            int rightColH = darkGen.Height + pad + darkProv.Height + pad + darkAlerts.Height;
            int mainH = Math.Max(Math.Max(darkUsage.Height, lightUsage.Height), rightColH);
            int stripGap = 24;
            int neededStripW = Math.Max(
                darkSideStrips.Sum(b => b.Width) + stripGap * (darkSideStrips.Length - 1) + 32,
                darkStackStrips.Sum(b => b.Width) + stripGap * (darkStackStrips.Length - 1) + 32);
            int sheetW = Math.Max(pad * 4 + colW * 3, pad * 2 + neededStripW);
            int sheetH = pad * 3 + stripRowH * 4 + mainH;

            using var sheet = new Bitmap(sheetW, sheetH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(sheet))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bgBrush = new LinearGradientBrush(
                    new Rectangle(0, 0, sheetW, sheetH),
                    Color.FromArgb(20, 24, 30),
                    Color.FromArgb(28, 22, 26),
                    35f))
                {
                    g.FillRectangle(bgBrush, 0, 0, sheetW, sheetH);
                }
                using (var band1 = new LinearGradientBrush(
                    new Rectangle(0, 0, sheetW, sheetH),
                    Color.FromArgb(48, 72, 128, 170),
                    Color.FromArgb(0, 72, 128, 170),
                    15f))
                {
                    g.FillRectangle(band1, 0, 0, sheetW, sheetH);
                }

                void DrawStripRow(Bitmap[] strips, int rowIndex, bool light)
                {
                    int ry = pad + rowIndex * stripRowH;
                    using var tbBrush = new SolidBrush(light ? Color.FromArgb(232, 236, 238, 242) : Color.FromArgb(220, 30, 30, 34));
                    g.FillRectangle(tbBrush, pad, ry, sheetW - pad * 2, tbH);
                    int sx = pad + 16;
                    foreach (var st in strips)
                    {
                        g.DrawImage(st, sx, ry);
                        sx += st.Width + stripGap;
                    }
                }

                // All 4 styles (Ring, Number, Percentage, Bar) x 2 layouts (Side by side, Stacked), dark & light
                DrawStripRow(darkSideStrips, 0, false);
                DrawStripRow(darkStackStrips, 1, false);
                DrawStripRow(lightSideStrips, 2, true);
                DrawStripRow(lightStackStrips, 3, true);

                void DrawAcrylicPanel(Bitmap panel, int px, int py, bool light)
                {
                    var rect = new RectangleF(px, py, panel.Width, panel.Height);
                    float r = 8f * scale;
                    Color frost = light ? Color.FromArgb(198, 244, 246, 250) : Color.FromArgb(182, 28, 30, 34);
                    Color border = light ? Color.FromArgb(46, 0, 0, 0) : Color.FromArgb(56, 255, 255, 255);
                    DrawingUtils.FillRoundRect(g, rect, r, frost);
                    g.DrawImage(panel, px, py);
                    DrawingUtils.DrawRoundRect(g, new RectangleF(px + 0.5f, py + 0.5f, panel.Width - 1f, panel.Height - 1f), r, border, 1f);
                }

                int y0 = pad * 2 + stripRowH * 4;
                int xOff = (sheetW - (colW * 3 + pad * 2)) / 2;
                DrawAcrylicPanel(darkUsage, xOff, y0, false);
                DrawAcrylicPanel(lightUsage, xOff + colW + pad, y0, true);
                DrawAcrylicPanel(darkGen, xOff + (colW + pad) * 2, y0, false);
                DrawAcrylicPanel(darkProv, xOff + (colW + pad) * 2, y0 + darkGen.Height + pad, false);
                DrawAcrylicPanel(darkAlerts, xOff + (colW + pad) * 2, y0 + darkGen.Height + pad + darkProv.Height + pad, false);
            }
            string fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            sheet.Save(fullPath, ImageFormat.Png);
            Console.WriteLine($"rendered to {fullPath}");
        }
        finally
        {
            darkUsage.Dispose(); lightUsage.Dispose(); darkGen.Dispose(); darkProv.Dispose(); darkAlerts.Dispose();
            foreach (var b in darkSideStrips) b.Dispose();
            foreach (var b in darkStackStrips) b.Dispose();
            foreach (var b in lightSideStrips) b.Dispose();
            foreach (var b in lightStackStrips) b.Dispose();
        }
        return 0;
    }

    private static int Startup(string mode)
    {
        if (mode is "on" or "off") Controller.SetStartup(mode == "on");
        Console.WriteLine($"start with windows: {(Controller.StartupEnabled() ? "on" : "off")}");
        return 0;
    }

    private static readonly object LogGate = new();

    // %APPDATA%\BarTab\bartab.log, restarted once it passes 256 KB. Never logs tokens or usage payloads.
    public static void Log(string message)
    {
        try
        {
            lock (LogGate)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BarTab");
                string path = Path.Combine(dir, "bartab.log");
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch (Exception) { }
    }

    private static void AttachParentConsole()
    {
        const int STD_OUTPUT_HANDLE = -11;
        var h = Native.GetStdHandle(STD_OUTPUT_HANDLE);
        if (h == IntPtr.Zero || h == new IntPtr(-1) || Native.GetFileType(h) == 0)
            Native.AttachConsole(-1);
    }
}
