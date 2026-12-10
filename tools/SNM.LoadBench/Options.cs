namespace SNM.LoadBench;

public sealed record BenchOptions(int Agents, int Viewers, int Seconds, string Output)
{
    public static BenchOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || args[i] is not ("--agents" or "--viewers" or "--seconds" or "--output") || !values.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException("Only --agents, --viewers, --seconds and --output are accepted; external targets are not supported.");
        }
        int Number(string key, int fallback, int min, int max)
        {
            if (!values.TryGetValue(key, out var text)) return fallback;
            if (!int.TryParse(text, out int n) || n < min || n > max) throw new ArgumentException($"{key}: expected {min}..{max}");
            return n;
        }
        return new(Number("--agents", 100, 1, 1000), Number("--viewers", 1, 1, 50), Number("--seconds", 70, 10, 120),
            Path.GetFullPath(values.GetValueOrDefault("--output", "artifacts/load-results")));
    }
    public static Uri LoopbackUri(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new Uri($"http://127.0.0.1:{port}");
    }
}

public sealed class LatencyHistogram
{
    private readonly long[] _bins = new long[60001];
    private long _count, _overflow;
    public long Count => Interlocked.Read(ref _count);
    public long Overflow => Interlocked.Read(ref _overflow);
    public void Record(double ms)
    {
        if (!double.IsFinite(ms) || ms < 0) return;
        int index = (int)Math.Min(60000, Math.Ceiling(ms));
        Interlocked.Increment(ref _bins[index]); Interlocked.Increment(ref _count);
        if (ms > 60000) Interlocked.Increment(ref _overflow);
    }
    public int? Percentile(double percentile)
    {
        if (!double.IsFinite(percentile) || percentile < 0 || percentile > 1) throw new ArgumentOutOfRangeException(nameof(percentile));
        long count = Count; if (count == 0) return null;
        long target = Math.Max(1, (long)Math.Ceiling(count * percentile)), seen = 0;
        for (int i = 0; i < _bins.Length; i++) { seen += Interlocked.Read(ref _bins[i]); if (seen >= target) return i; }
        return 60000;
    }
}
