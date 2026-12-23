namespace BarTab;

// Projects when a limit runs out at the current rate of use. Samples stay in memory only,
// are cleared when a window resets, and are dropped when a provider is turned off.
internal sealed class PaceTracker
{
    public static readonly TimeSpan Lookback = TimeSpan.FromHours(6);
    public static readonly TimeSpan MinSpan = TimeSpan.FromMinutes(30);
    public const double MinDelta = 2.0;
    private const int MaxSamples = 64;

    public readonly record struct Sample(DateTimeOffset At, double Used);

    private sealed class Track
    {
        public readonly List<Sample> Samples = new();
        public DateTimeOffset? ResetsAt;
    }

    private readonly Dictionary<string, Track> _tracks = new(StringComparer.OrdinalIgnoreCase);

    // Records a reading of one window and returns when it runs out at the current pace,
    // or null when it is not on track to run out before it resets.
    public DateTimeOffset? Observe(string providerKey, QuotaWindow w, DateTimeOffset at)
    {
        string key = $"{providerKey}|{w.Id}";
        if (!_tracks.TryGetValue(key, out var t))
            _tracks[key] = t = new Track();

        double used = w.ClampedUsed;
        bool reset = (t.ResetsAt is DateTimeOffset pr && w.ResetsAt is DateTimeOffset nr && nr > pr.AddMinutes(5))
            || (t.Samples.Count > 0 && used < t.Samples[^1].Used - 5);
        if (reset) t.Samples.Clear();
        t.ResetsAt = w.ResetsAt;

        if (t.Samples.Count == 0 || at > t.Samples[^1].At)
            t.Samples.Add(new Sample(at, used));
        t.Samples.RemoveAll(s => at - s.At > Lookback);
        if (t.Samples.Count > MaxSamples)
            t.Samples.RemoveRange(0, t.Samples.Count - MaxSamples);

        return Project(t.Samples, w.ResetsAt);
    }

    public void Drop(string providerKey)
    {
        foreach (string k in _tracks.Keys.Where(k => k.StartsWith(providerKey + "|", StringComparison.OrdinalIgnoreCase)).ToList())
            _tracks.Remove(k);
    }

    public static DateTimeOffset? Project(IReadOnlyList<Sample> samples, DateTimeOffset? resetsAt)
    {
        if (resetsAt is not DateTimeOffset reset || samples.Count < 2) return null;
        var last = samples[^1];
        if (last.Used >= 99.5 || reset <= last.At) return null;

        // Compare against the oldest sample in the lookback that is far enough back to be meaningful.
        Sample? first = null;
        foreach (var s in samples)
        {
            var span = last.At - s.At;
            if (span >= MinSpan && span <= Lookback) { first = s; break; }
        }
        if (first is not Sample f) return null;

        double delta = last.Used - f.Used;
        if (delta < MinDelta) return null;
        double ratePerHour = delta / (last.At - f.At).TotalHours;
        var runsOut = last.At + TimeSpan.FromHours((100.0 - last.Used) / ratePerHour);
        return runsOut < reset ? runsOut : null;
    }
}
