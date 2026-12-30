using System.Text.Json;
using BarTab;

int passed = 0, failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void AssertEqual<T>(T expected, T actual, string label = "")
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label} expected '{expected}', got '{actual}'".Trim());
}

var now = new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero);

// ---- ClaudeProvider ----

Test("Claude: parses seven_day, model_scoped, plan, and cedar_ember banked resets", () =>
{
    string stdout = """
        {"type":"control_response","response":{"subtype":"success","request_id":"bartab-init","response":{"account":{"apiProvider":"firstParty","subscriptionType":"Claude Pro"}}}}
        {"type":"control_response","response":{"subtype":"success","request_id":"bartab-usage","response":{"subscription_type":"max","rate_limits_available":true,"rate_limits":{"five_hour":null,"seven_day":{"utilization":41,"utilization_precise":40.6,"resets_at":"2026-12-18T09:00:00Z"},"model_scoped":[{"display_name":"Fable","utilization":62,"utilization_precise":61.7,"resets_at":"2026-12-18T09:00:00Z"}],"cedar_ember":{"eligible":true,"grants":[{"id":"g1","resets_left":2,"ends_at":"2026-12-28T00:00:00Z","paused":false,"usable_now":true},{"id":"g2","resets_left":1,"ends_at":"2026-12-01T00:00:00Z","paused":false,"usable_now":true},{"id":"g3","resets_left":3,"ends_at":"2026-12-29T00:00:00Z","paused":true,"usable_now":true}]}}}}}
        """;
    var baseSnap = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = ClaudeProvider.ParseOutput(baseSnap, stdout, "", now);

    Assert(snap.HasValidReading, "expected valid reading");
    AssertEqual("Pro", snap.Plan, "plan");
    AssertEqual(2, snap.Windows.Count, "window count");
    AssertEqual("Weekly", snap.Windows[0].Label);
    AssertEqual(40.6, snap.Windows[0].UsedPercent);
    AssertEqual("Weekly · Fable", snap.Windows[1].Label);
    AssertEqual(61.7, snap.Windows[1].UsedPercent);
    Assert(snap.BankedResets is not null, "expected banked resets");
    AssertEqual(2, snap.BankedResets!.AvailableCount, "active non-paused unexpired count");
    AssertEqual(false, snap.BankedResets.CanConsume);
});

Test("Claude: limits[] repeats of the named windows are dropped, and a limits-only reply gets readable labels", () =>
{
    var baseSnap = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    string Reply(string rateLimits) =>
        $"{{\"type\":\"control_response\",\"response\":{{\"subtype\":\"success\",\"request_id\":\"bartab-usage\",\"response\":{{\"rate_limits\":{rateLimits}}}}}}}";
    const string repeats = """[{"kind":"session","percent":30,"scope":null},{"kind":"weekly_all","percent":12,"scope":null},{"kind":"weekly_scoped","percent":0,"scope":{"model":{"display_name":"Fable"}}},{"kind":"weekly_scoped","percent":7,"scope":{"model":null,"surface":"cowork"}}]""";

    var both = ClaudeProvider.ParseOutput(baseSnap, Reply($$"""{"five_hour":{"utilization":30,"utilization_precise":29.6},"seven_day":{"utilization":12,"utilization_precise":11.8},"model_scoped":[{"display_name":"Fable","utilization":0}],"limits":{{repeats}}}"""), "", now);
    AssertEqual("5-hour, Weekly, Weekly · Fable, weekly_scoped", string.Join(", ", both.Windows.Select(w => w.Label)));
    AssertEqual(29.6, both.Windows[0].UsedPercent, "named window kept, not its repeat");

    var only = ClaudeProvider.ParseOutput(baseSnap, Reply($$"""{"limits":{{repeats}}}"""), "", now);
    AssertEqual("5-hour, Weekly, Weekly · Fable, weekly_scoped", string.Join(", ", only.Windows.Select(w => w.Label)));
});

Test("Claude: non-firstParty account reports NoSubscriptionQuotas", () =>
{
    string stdout = """
        {"type":"control_response","response":{"subtype":"success","request_id":"bartab-init","response":{"account":{"apiProvider":"bedrock"}}}}
        """;
    var baseSnap = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = ClaudeProvider.ParseOutput(baseSnap, stdout, "", now);

    Assert(!snap.HasValidReading, "expected no reading");
    AssertEqual(ProviderFailureKind.NoSubscriptionQuotas, snap.FailureKind);
});

// ---- CodexProvider ----

Test("Codex: parses shortest window first, prolite plan, and consumable banked reset credits", () =>
{
    string stdout = """
        {"id":2,"result":{"account":{"type":"chatgpt","planType":"plus"}}}
        {"id":3,"result":{"rateLimits":{"limitId":"codex","planType":"prolite","primary":{"usedPercent":44,"windowDurationMins":10080,"resetsAt":1797584400},"secondary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":1797310800}},"rateLimitResetCredits":{"availableCount":1,"credits":[{"id":"cred_1","status":"available","expiresAt":1798329600}]}}}
        """;
    var baseSnap = new ProviderSnapshot("codex", ProviderKind.Codex, "Codex", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = CodexProvider.ParseOutput(baseSnap, stdout, "", now);

    Assert(snap.HasValidReading, "expected valid reading");
    AssertEqual("Pro", snap.Plan, "prolite normalizes to Pro");
    AssertEqual(2, snap.Windows.Count, "window count");
    AssertEqual("5-hour", snap.Windows[0].Label, "shortest window first");
    AssertEqual("Weekly", snap.Windows[1].Label);
    AssertEqual(44.0, snap.Windows[1].UsedPercent);
    Assert(snap.BankedResets is not null, "expected banked resets");
    AssertEqual(1, snap.BankedResets!.AvailableCount);
    AssertEqual(true, snap.BankedResets.CanConsume);
    AssertEqual("cred_1", snap.BankedResets.NextCreditId);
});

Test("Codex: apiKey account reports NoSubscriptionQuotas", () =>
{
    string stdout = """{"id":2,"result":{"account":{"type":"apiKey"}}}""";
    var baseSnap = new ProviderSnapshot("codex", ProviderKind.Codex, "Codex", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = CodexProvider.ParseOutput(baseSnap, stdout, "", now);

    Assert(!snap.HasValidReading, "expected no reading");
    AssertEqual(ProviderFailureKind.NoSubscriptionQuotas, snap.FailureKind);
});

// ---- AntigravityProvider ----

Test("Antigravity: parses groups and hides epoch reset on unused bucket", () =>
{
    string json = """
        {"status":"SUCCESS","command":{"data":{"groups":[
          {"name":"Gemini","buckets":[
            {"id":"gemini-5h","window":"5h","remaining_fraction":1.0,"reset_time":"1970-01-01T00:00:00Z"},
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.685,"reset_time":"2026-12-21T12:00:00Z"}
          ]},
          {"name":"Third Party","buckets":[
            {"id":"3p-weekly","window":"weekly","remaining_fraction":0.15,"reset_time":"2026-12-16T06:00:00Z"}
          ]}
        ]}}}
        """;
    var baseSnap = new ProviderSnapshot("antigravity", ProviderKind.Antigravity, "Antigravity", null, "CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = AntigravityProvider.TryParseReport(baseSnap, json, now);

    Assert(snap is not null && snap.HasValidReading, "expected valid Antigravity reading");
    AssertEqual(3, snap!.Windows.Count);
    AssertEqual("Gemini · 5-hour", snap.Windows[0].Label);
    AssertEqual(true, snap.Windows[0].IsUnused);
    AssertEqual(null, snap.Windows[0].ResetsAt);
    AssertEqual("Gemini · Weekly", snap.Windows[1].Label);
    AssertEqual(31.5, snap.Windows[1].UsedPercent);
    AssertEqual("Claude & GPT · Weekly", snap.Windows[2].Label);
    AssertEqual(85.0, snap.Windows[2].UsedPercent);
});

// ---- CopilotProvider ----

Test("Copilot: parses quota snapshots and skips has_quota=false / unlimited", () =>
{
    string json = """
        {
          "copilot_plan": "individual",
          "quota_reset_date_utc": "2027-01-01T00:00:00Z",
          "quota_snapshots": {
            "premium_interactions": {"has_quota": false, "unlimited": false, "percent_remaining": 0.0},
            "chat": {"has_quota": true, "unlimited": false, "percent_remaining": 62.5},
            "completions": {"has_quota": true, "unlimited": true, "percent_remaining": 100.0}
          }
        }
        """;
    var baseSnap = new ProviderSnapshot("copilot", ProviderKind.Copilot, "GitHub Copilot", null, "gh CLI", Array.Empty<QuotaWindow>(), null, null);
    var snap = CopilotProvider.ParseOutput(baseSnap, json, now);

    Assert(snap.HasValidReading, "expected Copilot reading");
    AssertEqual("Pro", snap.Plan);
    AssertEqual(1, snap.Windows.Count);
    AssertEqual("Chat", snap.Windows[0].Label);
    AssertEqual(37.5, snap.Windows[0].UsedPercent);
});

Test("Copilot: a free_limited_copilot SKU is labelled Free although copilot_plan says individual", () =>
{
    string json = """
        {
          "access_type_sku": "free_limited_copilot",
          "copilot_plan": "individual",
          "quota_snapshots": {"chat": {"has_quota": true, "unlimited": false, "percent_remaining": 62.5}}
        }
        """;
    var baseSnap = new ProviderSnapshot("copilot", ProviderKind.Copilot, "GitHub Copilot", null, "gh CLI", Array.Empty<QuotaWindow>(), null, null);
    AssertEqual("Free", CopilotProvider.ParseOutput(baseSnap, json, now).Plan);
});

// ---- T3CodeProvider ----

const string t3Good = """{"checkedAt":"2026-12-15T01:00:00Z","windows":[{"id":"weekly","label":"Weekly","usedPercent":19}]}""";
const string t3Failed = """{"checkedAt":"2026-12-15T01:00:00Z","windows":[],"unavailable":{"reason":"probeFailed","message":"Codex did not answer the usage request."}}""";
string T3Codex2(string limits) => $$"""{"driver":"codex","instanceId":"codex_work","displayName":"Codex 2 - Work","enabled":true,"usageLimits":{{limits}}}""";
const string t3Codex1 = $$"""{"driver":"codex","instanceId":"codex","displayName":"Codex 1 - Home","enabled":true,"usageLimits":{{t3Good}}}""";

T3ReadResult T3Answer(params string[] accounts)
{
    using var doc = JsonDocument.Parse($$"""{"providers":[{{string.Join(",", accounts)}}]}""");
    return new T3ReadResult(true, null, T3CodeProvider.ParseConfig(doc.RootElement, now));
}

Test("T3 Code: an account that is on but has no figures is kept with the reason; off and API accounts are not", () =>
{
    var found = T3Answer(
        t3Codex1,
        T3Codex2(t3Failed),
        """{"driver":"codex","instanceId":"codex_api","displayName":"Codex API key","enabled":true,"usageLimits":{"windows":[],"unavailable":{"reason":"unsupported"}}}""",
        """{"driver":"claudeAgent","instanceId":"claude_work","displayName":"Claude 2","enabled":true,"installed":false,"auth":{"status":"unknown"}}""",
        """{"driver":"cursor","instanceId":"cursor","displayName":"Grok Build","enabled":true,"auth":{"status":"unauthenticated"}}""",
        """{"driver":"antigravity","instanceId":"antigravity","displayName":"Antigravity","enabled":false,"usageLimits":{"windows":[]}}""").Snapshots;

    AssertEqual("codex: 19, codex:work: No figures from T3 Code, claude_work: No figures from T3 Code, grokbuild: Not signed in",
        string.Join(", ", found.Select(s => $"{s.Key}: {(s.HasValidReading ? s.Windows[0].UsedPercent : s.FailureMessage)}")));
});

Test("T3 Code: a failed check or a stopped T3 Code never drops an account; switching it off there does", () =>
{
    using var usage = new UsageManager();
    var settings = new Settings { UseT3CodeSource = true, MultiAccountCodex = false };
    string Codex2After(T3ReadResult res)
    {
        usage.ApplyT3Locked(res, settings, false, new List<UsageAlert>(), new List<string>());
        var s = usage.GetOrderedSnapshots(settings).FirstOrDefault(x => x.Key == "codex:work");
        if (s is null) return "gone";
        return $"{(s.HasValidReading ? s.Windows[0].UsedPercent : "none")}{(s.IsStale ? " out of date" : "")} {s.FailureMessage}".Trim();
    }

    AssertEqual("none No figures from T3 Code", Codex2After(T3Answer(t3Codex1, T3Codex2(t3Failed))), "failed at start");
    AssertEqual("19", Codex2After(T3Answer(t3Codex1, T3Codex2(t3Good))), "checked");
    AssertEqual("19 out of date No figures from T3 Code", Codex2After(T3Answer(t3Codex1, T3Codex2(t3Failed))), "failed later");
    AssertEqual("19 out of date T3 Code not running", Codex2After(new T3ReadResult(false, "T3 Code not running", new())), "T3 Code closed");
    AssertEqual("19 out of date T3 Code not running", Codex2After(T3Answer()), "T3 Code still starting");
    AssertEqual("19", Codex2After(T3Answer(t3Codex1, T3Codex2(t3Good))), "back");
    AssertEqual("gone", Codex2After(T3Answer(t3Codex1)), "switched off in T3 Code");
});

Test("T3 Code: accounts Bar Tab can read itself fall back to their CLI when T3 Code has no figures", () =>
{
    using var usage = new UsageManager();
    var settings = new Settings { UseT3CodeSource = true, MultiAccountCodex = false };
    const string claude = """{"driver":"claudeAgent","instanceId":"claudeAgent","displayName":"Claude","enabled":true}""";
    string Covered(params string[] accounts) => string.Join(", ",
        usage.ApplyT3Locked(T3Answer(accounts), settings, false, new List<UsageAlert>(), new List<string>()).Order());

    AssertEqual("codex, codex:work", Covered(t3Codex1, T3Codex2(t3Failed), claude), "Claude is left to the CLI");
    AssertEqual("codex:work", Covered(T3Codex2(t3Failed)), "no Codex figures at all, so the CLI reads the default one");
});

Test("T3 Code: an account that is turned off stays in Settings under its name and can be turned on again", () =>
{
    using var usage = new UsageManager();
    var settings = new Settings { UseT3CodeSource = true, MultiAccountCodex = false };
    void Answer(params string[] accounts) =>
        usage.ApplyT3Locked(T3Answer(accounts), settings, false, new List<UsageAlert>(), new List<string>());
    string InSettings() => usage.GetConfigurableProviders(settings).FirstOrDefault(x => x.Key == "codex:work").Name ?? "not listed";
    string OnScreen() => usage.GetOrderedSnapshots(settings).FirstOrDefault(x => x.Key == "codex:work") is { } s
        ? $"{s.Name} {(s.HasValidReading ? s.Windows[0].UsedPercent : "waiting")}" : "no";

    Answer(t3Codex1, T3Codex2(t3Good));
    settings.SetEnabled("codex:work", false);
    usage.DropProvider("codex:work");
    AssertEqual("Codex 2 - Work, no", $"{InSettings()}, {OnScreen()}", "just turned off");
    Answer(t3Codex1, T3Codex2(t3Good));
    AssertEqual("Codex 2 - Work, no", $"{InSettings()}, {OnScreen()}", "still off after the next check");
    settings.SetEnabled("codex:work", true);
    AssertEqual("Codex 2 - Work waiting", OnScreen(), "just turned on");
    Answer(t3Codex1, T3Codex2(t3Good));
    AssertEqual("Codex 2 - Work 19", OnScreen(), "on again");
    Answer(t3Codex1);
    AssertEqual("not listed, no", $"{InSettings()}, {OnScreen()}", "removed in T3 Code");
});

Test("Cursor is shown only when T3 Code reports it, and Gemini CLI is gone, also with settings from an older version", () =>
{
    using var usage = new UsageManager();
    var settings = JsonSerializer.Deserialize("""{"EnabledOptionalProviders":["gemini"],"MultiAccountCodex":false}""", SettingsJson.Default.Settings)!;
    string Listed() => string.Join(", ", usage.GetConfigurableProviders(settings).Select(x => x.Key).Where(k => k is "cursor" or "gemini"));
    AssertEqual("", Listed(), "without T3 Code");

    // Someone who only uses Cursor: everything Bar Tab could read itself is off.
    foreach (string key in new[] { "claude", "codex", "antigravity", "grokbuild" }) settings.SetEnabled(key, false);
    settings.UseT3CodeSource = true;
    AssertEqual(true, usage.NeedsT3Locked(settings, now), "T3 Code is asked, although nothing is on yet");
    void Answer(T3ReadResult res) => usage.ApplyT3Locked(res, settings, false, new List<UsageAlert>(), new List<string>());
    Answer(T3Answer($$"""{"driver":"cursor","instanceId":"cursor","displayName":"Cursor","enabled":true,"usageLimits":{{t3Good}}}"""));
    AssertEqual("cursor", Listed(), "reported by T3 Code");
    AssertEqual("False, True", $"{usage.NeedsT3Locked(settings, now.AddMinutes(1))}, {usage.NeedsT3Locked(settings, now.AddMinutes(6))}", "asked again after five minutes");
    Answer(new T3ReadResult(false, "T3 Code not running", new()));
    var kept = usage.GetOrderedSnapshots(settings).Single(s => s.Key == "cursor");
    AssertEqual("T3 Code, 19, out of date", $"{kept.Source}, {kept.Windows[0].UsedPercent}, {(kept.IsStale ? "out of date" : "fresh")}", "T3 Code closed");
});

Test("T3 Code: switching the source off removes everything that came from it", () =>
{
    using var usage = new UsageManager();
    var settings = new Settings { UseT3CodeSource = true, MultiAccountCodex = false };
    usage.ApplyT3Locked(T3Answer(t3Codex1, T3Codex2(t3Good),
        $$"""{"driver":"cursor","instanceId":"cursor","displayName":"Grok Build","enabled":true,"usageLimits":{{t3Good}}}"""),
        settings, false, new List<UsageAlert>(), new List<string>());
    // Everything Bar Tab could read itself is off, so this runs no CLI.
    foreach (string key in new[] { "claude", "antigravity" }) settings.SetEnabled(key, false);
    AssertEqual("codex, codex:work, grokbuild", string.Join(", ", usage.GetOrderedSnapshots(settings).Select(s => s.Key).Order()), "on");

    settings.UseT3CodeSource = false;
    settings.SetEnabled("codex", false);
    usage.RefreshAllAsync(settings, force: true, allowAlerts: false).GetAwaiter().GetResult();
    AssertEqual("", string.Join(", ", usage.GetOrderedSnapshots(settings).Select(s => s.Key)), "off");
    AssertEqual("Codex", string.Join(", ", usage.GetConfigurableProviders(settings)
        .Where(x => x.Kind is ProviderKind.Codex or ProviderKind.GrokBuild).Select(x => x.Name)), "Settings lists what is left");
});

Test("T3 Code: a check gives up when T3 Code opens the connection and then hangs", () =>
{
    string home = Path.Combine(Path.GetTempPath(), $"bartab-tests-{Environment.ProcessId}");
    using var server = new System.Net.HttpListener();
    var before = (Environment.GetEnvironmentVariable("T3CODE_HOME"), Environment.GetEnvironmentVariable("T3_QUOTA_TOKEN_FILE"));
    try
    {
        int port;
        using (var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        }
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () =>
        {
            var ticket = await server.GetContextAsync();
            ticket.Response.Close(System.Text.Encoding.UTF8.GetBytes("""{"ticket":"t"}"""), willBlock: true);
            await (await server.GetContextAsync()).AcceptWebSocketAsync(null); // and never a word after that
        });
        Directory.CreateDirectory(Path.Combine(home, "userdata"));
        File.WriteAllText(Path.Combine(home, "userdata", "server-runtime.json"), $$"""{"port":{{port}}}""");
        File.WriteAllText(Path.Combine(home, "token"), "test");
        Environment.SetEnvironmentVariable("T3CODE_HOME", home);
        Environment.SetEnvironmentVariable("T3_QUOTA_TOKEN_FILE", Path.Combine(home, "token"));

        var check = T3CodeProvider.ReadAsync(forceRefresh: true, CancellationToken.None, answerMs: 300);
        Assert(check.Wait(5_000), "still waiting after 5 s");
        AssertEqual("T3 Code timed out", check.Result.Error, "reason");
    }
    finally
    {
        Environment.SetEnvironmentVariable("T3CODE_HOME", before.Item1);
        Environment.SetEnvironmentVariable("T3_QUOTA_TOKEN_FILE", before.Item2);
        if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
    }
});

// ---- Models & Missing-Never-Means-Zero ----

Test("ProviderSnapshot: failure preserves last valid reading marked stale", () =>
{
    var prior = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", "Pro", "CLI",
        new[] { new QuotaWindow("seven_day", "Weekly", 25, now.AddDays(3)) },
        null, now.AddMinutes(-5));

    var failedSnap = prior.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
    Assert(failedSnap.HasValidReading, "prior reading must be kept");
    AssertEqual(true, failedSnap.IsStale);
    AssertEqual(25.0, failedSnap.Windows[0].UsedPercent);
    AssertEqual("Offline", failedSnap.FailureMessage);
});

Test("ProviderSnapshot: DisplayWindow honors pinned bucket and falls back to tightest", () =>
{
    var snap = new ProviderSnapshot("antigravity", ProviderKind.Antigravity, "Antigravity", null, "T3 Code",
        new[]
        {
            new QuotaWindow("gemini_5h", "Gemini · 5-hour", 10, now.AddHours(4)),
            new QuotaWindow("gemini_w", "Gemini · Weekly", 30, now.AddDays(4)),
            new QuotaWindow("3p_w", "Claude & GPT · Weekly", 85, now.AddDays(4)),
        },
        null, now);

    AssertEqual("3p_w", snap.DisplayWindow(null)?.Id, "Auto selects tightest");
    AssertEqual("gemini_w", snap.DisplayWindow("gemini_w")?.Id, "pinned bucket honored");
    AssertEqual("3p_w", snap.DisplayWindow("missing_id")?.Id, "missing ID falls back to tightest");
});

// ---- Formatters ----

Test("Formatters: Short vs Detailed countdowns and Left vs Used labels", () =>
{
    var w = new QuotaWindow("w", "Weekly", 35.0, now.AddHours(2).AddMinutes(28));
    AssertEqual("65% left", Formatters.FormatWindowPercent(w, DisplayMagnitude.Left));
    AssertEqual("35% used", Formatters.FormatWindowPercent(w, DisplayMagnitude.Used));
    AssertEqual("2h", Formatters.FormatCountdown(w.ResetsAt!.Value, now, CountdownStyle.Short));
    AssertEqual("2h 28m", Formatters.FormatCountdown(w.ResetsAt!.Value, now, CountdownStyle.Detailed));

    var unused = new QuotaWindow("u", "5-hour", 0, DateTimeOffset.FromUnixTimeSeconds(0), IsUnused: true);
    AssertEqual(null, Formatters.FormatResetLine(unused, now, CountdownStyle.Detailed));
});

Test("Formatters: a banked Claude reset says it is used in Claude Code; Codex keeps its own button", () =>
{
    var expires = new DateTimeOffset(new DateTime(2027, 1, 3, 12, 0, 0, DateTimeKind.Local));
    AssertEqual("1 reset available in Claude Code · exp Jan 3", Formatters.FormatBankedResets(new BankedResets(1, expires), ProviderKind.Claude));
    AssertEqual("2 resets available", Formatters.FormatBankedResets(new BankedResets(2, null, CanConsume: true), ProviderKind.Codex));
});

// ---- Settings ----

Test("Settings: optional providers default off, core default on, and JSON round-trips", () =>
{
    var s = new Settings();
    AssertEqual(true, s.IsEnabled("claude"));
    AssertEqual(true, s.IsEnabled("codex"));
    AssertEqual(false, s.IsEnabled("copilot"), "optional providers default off");
    AssertEqual(false, s.IsEnabled("openrouter"), "API key providers default off");

    s.SetEnabled("copilot", true);
    s.SetEnabled("cursor", false);
    s.SetSelectedBucket("antigravity", "gemini_w");
    AssertEqual(true, s.IsEnabled("copilot"));
    AssertEqual(false, s.IsEnabled("cursor"));
    AssertEqual("gemini_w", s.GetSelectedBucket("ANTIGRAVITY"));

    string json = JsonSerializer.Serialize(s, SettingsJson.Default.Settings);
    var round = JsonSerializer.Deserialize(json, SettingsJson.Default.Settings);
    Assert(round is not null, "deserialized null");
    AssertEqual(true, round!.IsEnabled("copilot"));
    AssertEqual(false, round.IsEnabled("cursor"));
    AssertEqual("gemini_w", round.GetSelectedBucket("antigravity"));
});

Test("Settings: MoveProvider reorders cleanly without losing keys", () =>
{
    var s = new Settings();
    var all = new[] { "claude", "codex", "cursor", "antigravity" };
    s.MoveProvider("antigravity", -1, all);
    Assert(s.OrderIndex("antigravity") < s.OrderIndex("cursor"), "antigravity should precede cursor");
});

// ---- ProcessHelper ----

Test("ProcessHelper: ClassifyCliError maps common CLI error strings", () =>
{
    AssertEqual(ProviderFailureKind.NotSignedIn, ProcessHelper.ClassifyCliError("Please sign in first", out _));
    AssertEqual(ProviderFailureKind.SessionExpired, ProcessHelper.ClassifyCliError("HTTP 401 unauthorized", out _));
    AssertEqual(ProviderFailureKind.Offline, ProcessHelper.ClassifyCliError("ENOTFOUND api.example.com", out _));
});

// ---- Rendering smoke test ----

Test("Renderers: all 4 styles x 2 layouts and all 4 flyout tabs render cleanly", () =>
{
    var sample = new List<ProviderSnapshot>
    {
        new("claude", ProviderKind.Claude, "Claude", "Pro", "CLI",
            new[] { new QuotaWindow("seven_day", "Weekly", 35, now.AddDays(6)) }, null, now),
        new("codex", ProviderKind.Codex, "Codex", "Plus", "CLI",
            new[] { new QuotaWindow("5h", "5-hour", 0, now.AddHours(4)), new QuotaWindow("weekly", "Weekly", 60, now.AddDays(4)) },
            new BankedResets(1, now.AddDays(10), CanConsume: true), now),
    };
    var settings = new Settings { AllowUseBankedResets = true };

    foreach (var style in Enum.GetValues<TaskbarStyle>())
    {
        foreach (var layout in Enum.GetValues<StripLayout>())
        {
            var (bmp, cells) = StripRenderer.Render(sample, style, layout, DisplayMagnitude.Left, settings, 48, false, 0);
            using (bmp)
            {
                Assert(bmp.Width > 0 && bmp.Height == 48, $"invalid strip size for {style}/{layout}");
                AssertEqual(2, cells.Count);
            }
        }
    }

    var configurable = new List<(string, ProviderKind, string)>
    {
        ("claude", ProviderKind.Claude, "Claude"),
        ("codex", ProviderKind.Codex, "Codex"),
    };
    foreach (var tab in Enum.GetValues<FlyoutTab>())
    {
        var (bmp, hits, contentH) = FlyoutPanel.Render(
            new FlyoutState(tab, sample, configurable, settings, false, null, now), 1f, false, 640, acrylic: true);
        using (bmp)
        {
            Assert(bmp.Width > 0 && bmp.Height > 0 && contentH > 0, $"invalid flyout size for {tab}");
            Assert(hits.Count > 0, $"expected hit targets for {tab}");
        }
    }
});

Test("Strip: account numbers follow the account, not its place", () =>
{
    ProviderSnapshot Account(string key, string name) => new(key, key.StartsWith("codex") ? ProviderKind.Codex : ProviderKind.Claude,
        name, null, "T3 Code", Array.Empty<QuotaWindow>(), null, null);
    string Numbers(params (string Key, string Name)[] shown) =>
        string.Join(" ", StripRenderer.AccountNumbers(shown.Select(x => Account(x.Key, x.Name)).ToList()));

    AssertEqual("2 0 1", Numbers(("codex:work", "Codex 2 - Work"), ("claude", "Claude"), ("codex", "Codex 1 - Home")), "numbers from the names");
    AssertEqual("3 2 1", Numbers(("codex:work", "Codex (work)"), ("codex:acct2", "Codex (2)"), ("codex", "Codex")), "CLI names, default first");
    AssertEqual("1 2", Numbers(("codex", "Codex"), ("codex:work", "Codex (work)")), "and in the other order");
    AssertEqual("1 2", Numbers(("codex:b", "GPT-5 b 2"), ("codex:a", "GPT-5 a 2")), "a number is never shown twice");
    AssertEqual("0 0", Numbers(("codex:work", "Codex 2 - Work"), ("claude", "Claude")), "one account of each needs none");
});

Test("App mark: receipt with a pink rim, plum body and white bars, grey when muted", () =>
{
    // In a 128 px box the mark uses assets/icon.svg's units: box px = 0.795 * svg unit - 15.5.
    System.Drawing.Color At(bool muted, int x, int y)
    {
        using var bmp = new System.Drawing.Bitmap(128, 128);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            DrawingUtils.DrawAppMark(g, new System.Drawing.RectangleF(0, 0, 128, 128), muted);
        }
        return bmp.GetPixel(x, y);
    }

    AssertEqual(0, (int)At(false, 2, 2).A, "corner outside the receipt");
    var bar = At(false, 64, 32);
    Assert(bar.R > 245 && bar.G > 245 && bar.B > 245, $"top bar should be white, got {bar}");
    var body = At(false, 64, 45);
    Assert(body.R is > 90 and < 130 && body.G < 45 && body.B > body.G, $"body should be plum, got {body}");
    var rim = At(false, 27, 64);
    Assert(rim.R > 230 && rim.G > 140 && rim.B > rim.G, $"rim should be pink, got {rim}");
    var greyRim = At(true, 27, 64);
    Assert(greyRim.R == greyRim.G && greyRim.G == greyRim.B, $"muted rim should be grey, got {greyRim}");
});

// ---- Pace ----

Test("Pace: steady use projects a run-out time before reset", () =>
{
    var pace = new PaceTracker();
    var reset = now.AddDays(3);
    Assert(pace.Observe("claude", new QuotaWindow("w", "Weekly", 40, reset), now) is null, "one sample cannot project");
    var outAt = pace.Observe("claude", new QuotaWindow("w", "Weekly", 50, reset), now.AddHours(2));
    // 10 points in 2 hours = 5/hour; 50 left takes 10 hours.
    AssertEqual(now.AddHours(12), outAt, "runs out");
});

Test("Pace: no projection without enough span, delta, reset time, or when reset comes first", () =>
{
    var reset = now.AddDays(3);
    var tooSoon = new PaceTracker();
    tooSoon.Observe("x", new QuotaWindow("w", "W", 40, reset), now);
    Assert(tooSoon.Observe("x", new QuotaWindow("w", "W", 50, reset), now.AddMinutes(10)) is null, "span under 30 minutes");

    var oneTick = new PaceTracker();
    oneTick.Observe("x", new QuotaWindow("w", "W", 40, reset), now);
    Assert(oneTick.Observe("x", new QuotaWindow("w", "W", 41, reset), now.AddHours(1)) is null, "one-point change is noise");

    var noReset = new PaceTracker();
    noReset.Observe("x", new QuotaWindow("w", "W", 40, null), now);
    Assert(noReset.Observe("x", new QuotaWindow("w", "W", 60, null), now.AddHours(1)) is null, "unknown reset time");

    var slow = new PaceTracker();
    slow.Observe("x", new QuotaWindow("w", "W", 40, now.AddHours(5)), now);
    Assert(slow.Observe("x", new QuotaWindow("w", "W", 45, now.AddHours(5)), now.AddHours(1)) is null, "resets before running out");
});

Test("Pace: a window reset clears samples, and dropping a provider forgets it", () =>
{
    var pace = new PaceTracker();
    pace.Observe("x", new QuotaWindow("w", "W", 80, now.AddHours(3)), now);
    var afterReset = pace.Observe("x", new QuotaWindow("w", "W", 5, now.AddHours(8)), now.AddHours(4));
    Assert(afterReset is null, "fresh window has no pace yet");

    pace.Observe("y", new QuotaWindow("w", "W", 10, now.AddDays(2)), now);
    pace.Drop("y");
    Assert(pace.Observe("y", new QuotaWindow("w", "W", 30, now.AddDays(2)), now.AddHours(2)) is null, "dropped samples are gone");
});

Test("Auto bucket: nearly exhausted window wins over a projection; otherwise earliest run-out wins", () =>
{
    var reset = now.AddDays(3);
    // A weekly limit that is nearly used up must stay on the strip.
    var agy = new ProviderSnapshot("antigravity", ProviderKind.Antigravity, "Antigravity", null, "CLI", new[]
    {
        new QuotaWindow("gemini-5h", "Gemini 5-hour", 0, now.AddHours(4), RunsOutAt: now.AddHours(2)),
        new QuotaWindow("gemini-weekly", "Gemini Weekly", 98, reset),
    }, null, now);
    AssertEqual("gemini-weekly", agy.MostConstrainedWindow?.Id);

    var claude = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", null, "CLI", new[]
    {
        new QuotaWindow("weekly", "Weekly", 60, reset, RunsOutAt: now.AddDays(1)),
        new QuotaWindow("fable", "Weekly · Fable", 70, reset),
    }, null, now);
    AssertEqual("weekly", claude.MostConstrainedWindow?.Id, "the window that runs out first");

    var noPace = claude with { Windows = claude.Windows.Select(w => w with { RunsOutAt = null }).ToList() };
    AssertEqual("fable", noPace.MostConstrainedWindow?.Id, "no pace data keeps the tightest window");
});

Test("Pace: stale readings carry no projection", () =>
{
    var snap = new ProviderSnapshot("claude", ProviderKind.Claude, "Claude", null, "CLI", new[]
    {
        new QuotaWindow("weekly", "Weekly", 60, now.AddDays(3), RunsOutAt: now.AddDays(1)),
    }, null, now);
    var stale = snap.WithFailureKeepingReading(ProviderFailureKind.Offline, "Offline");
    Assert(stale.Windows[0].RunsOutAt is null, "stale window keeps no run-out time");
    Assert(Formatters.FormatRunsOut(snap.Windows[0], now)!.StartsWith("Runs out "), "fresh window formats");
});

// ---- Diagnostics ----

Test("Diagnostics: reports version, plan, failures, windows and pace, but no keys, account names or T3 Code's own texts", () =>
{
    var none = Array.Empty<QuotaWindow>();
    var snaps = new List<ProviderSnapshot>
    {
        new("claude", ProviderKind.Claude, "Claude", "Pro", "CLI", new[]
        {
            new QuotaWindow("weekly", "Weekly", 60, now.AddDays(3), RunsOutAt: now.AddDays(1)),
        }, null, now.AddMinutes(-2)),
        new ProviderSnapshot("codex", ProviderKind.Codex, "Codex (someone@example.com)", null, "CLI", none, null, null)
            .WithFailureKeepingReading(ProviderFailureKind.NotSignedIn, "Not signed in"),
        new ProviderSnapshot("codex:client", ProviderKind.Codex, "Secret client", null, "T3 Code", none, null, null)
            .WithFailureKeepingReading(ProviderFailureKind.Error, "someone@example.com could not be checked"),
    };
    string text = Diagnostics.Build(snaps, new Settings(), null, now);
    Assert(text.StartsWith($"Bar Tab {UpdateChecker.CurrentVersionString}"), "version line first");
    Assert(text.Contains("Claude [Pro] (CLI), checked 2m ago"), "provider line");
    Assert(text.Contains("Weekly: 60% used, resets") && text.Contains("runs out"), "window with pace");
    Assert(text.Contains("Codex 1 (CLI)") && text.Contains("Codex 2 (T3 Code)"), "accounts are numbered");
    Assert(text.Contains("Failed: NotSignedIn - Not signed in"), "Bar Tab's own reason");
    Assert(text.Contains("Failed: Error") && !text.Contains("could not be checked"), "T3 Code's text stays out");
    Assert(!text.Contains("someone") && !text.Contains("client", StringComparison.OrdinalIgnoreCase), "no account names");
    Assert(!text.Contains("key", StringComparison.OrdinalIgnoreCase), "no key material or key labels");
});

// ---- NativeHttp ----

Test("NativeHttp: a redirect is followed without a key, never with one", () =>
{
    using var first = new System.Net.HttpListener();
    using var other = new System.Net.HttpListener();
    string Start(System.Net.HttpListener server, Action<System.Net.HttpListenerContext> answer)
    {
        int port;
        using (var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        }
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () => { while (true) { var c = await server.GetContextAsync(); answer(c); c.Response.Close(); } });
        return $"http://127.0.0.1:{port}/";
    }

    int arrived = 0;
    string target = Start(other, _ => Interlocked.Increment(ref arrived));
    string start = Start(first, c => { c.Response.StatusCode = 302; c.Response.RedirectLocation = target; });

    AssertEqual(302, NativeHttp.SendAsync("GET", start, bearerToken: "k").GetAwaiter().GetResult().StatusCode, "with a key");
    AssertEqual(0, arrived, "requests at the other address");
    AssertEqual(200, NativeHttp.SendAsync("GET", start).GetAwaiter().GetResult().StatusCode, "without a key");
    AssertEqual(1, arrived, "requests at the other address");
});

// ---- Updater ----

Test("Updater: SHA-256 matches the standard test vector", () =>
{
    AssertEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
        NativeCrypto.Sha256Hex("abc"u8.ToArray()), "sha256(abc)");
});

Test("Updater: takes the exe asset only from this repo's releases with a sha256 digest", () =>
{
    string sha = new string('a', 64);
    string Json(string url, string digest) =>
        $$"""{"assets":[{"name":"notes.txt","browser_download_url":"https://example.com/x","digest":"sha256:{{sha}}"},{"name":"BarTab.exe","browser_download_url":"{{url}}","digest":"{{digest}}"}]}""";

    using (var ok = JsonDocument.Parse(Json("https://github.com/ExtraPotions/Bar-Tab/releases/download/v9.9.9/BarTab.exe", $"sha256:{sha}")))
        AssertEqual(("https://github.com/ExtraPotions/Bar-Tab/releases/download/v9.9.9/BarTab.exe", sha), UpdateChecker.ReadExeAsset(ok.RootElement));
    using (var other = JsonDocument.Parse(Json("https://example.com/BarTab.exe", $"sha256:{sha}")))
        AssertEqual(((string?)null, (string?)null), UpdateChecker.ReadExeAsset(other.RootElement), "foreign host");
    using (var noDigest = JsonDocument.Parse(Json("https://github.com/ExtraPotions/Bar-Tab/releases/download/v9.9.9/BarTab.exe", "")))
        AssertEqual(((string?)null, (string?)null), UpdateChecker.ReadExeAsset(noDigest.RootElement), "missing digest");
});

Test("Updater: rejects data that is not an exe or does not match the digest", () =>
{
    var data = new byte[1_200_000];
    data[0] = (byte)'M'; data[1] = (byte)'Z';
    string sha = NativeCrypto.Sha256Hex(data)!;
    Assert(Updater.IsValidExe(data, sha), "matching exe");
    Assert(!Updater.IsValidExe(data, new string('0', 64)), "wrong digest");
    var notExe = (byte[])data.Clone(); notExe[0] = 0;
    Assert(!Updater.IsValidExe(notExe, NativeCrypto.Sha256Hex(notExe)!), "missing MZ header");
    Assert(!Updater.IsValidExe(new byte[] { (byte)'M', (byte)'Z' }, NativeCrypto.Sha256Hex(new byte[] { (byte)'M', (byte)'Z' })!), "too small");
});

// Opt-in: downloads the published v1.0.2 asset (follows GitHub's redirect) and checks it. Nothing is installed.
if (Environment.GetEnvironmentVariable("BARTAB_NETWORK_TESTS") == "1")
{
    Test("Updater (network): v1.0.2 asset downloads and matches its published digest", () =>
    {
        var resp = NativeHttp.SendAsync("GET", "https://api.github.com/repos/ExtraPotions/Bar-Tab/releases/tags/v1.0.2",
            extraHeaders: new Dictionary<string, string> { ["Accept"] = "application/vnd.github+json" }).GetAwaiter().GetResult();
        Assert(resp.IsSuccess, $"release lookup failed: {resp.StatusCode}");
        using var doc = JsonDocument.Parse(resp.Body);
        var (url, sha) = UpdateChecker.ReadExeAsset(doc.RootElement);
        AssertEqual("41b96652cef6572af361ccecdb20f0d7df86927f374284e7c8d33fbb3257cc87", sha, "published digest");
        var bin = NativeHttp.GetBytesAsync(url!, 64 * 1024 * 1024).GetAwaiter().GetResult();
        Assert(bin.IsSuccess && bin.Bytes is not null, $"download failed: {bin.StatusCode}");
        Assert(Updater.IsValidExe(bin.Bytes!, sha!), "downloaded exe matches digest");
    });
}

Console.WriteLine();
Console.WriteLine($"Unit tests complete: {passed} passed, {failed} failed.");
return failed > 0 ? 1 : 0;
