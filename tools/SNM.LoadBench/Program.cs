using System.Text.Json;

namespace SNM.LoadBench;

public static class BenchProgram
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.SequenceEqual(["--self-test"]))
            {
                var o = BenchOptions.Parse([]); var histogram = new LatencyHistogram();
                foreach (int n in Enumerable.Range(1, 100)) histogram.Record(n);
                if (histogram.Percentile(.95) != 95 || !BenchOptions.LoopbackUri(12345).IsLoopback || o.Agents > 1000) return 1;
                try { BenchOptions.Parse(["--url", "https://example.invalid"]); return 1; } catch (ArgumentException) { }
                Console.WriteLine("PASS: loopback-only target, bounded inputs, histogram percentiles"); return 0;
            }
            var options = BenchOptions.Parse(args);
            return await new Scenario(options).RunAsync();
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
