using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SNM.Contracts;
using SNM.Master.Background;
using SNM.Master.Data;
using SNM.Master.Data.Entities;
using SNM.Master.Runtime;
using SNM.Master.Services;
using Xunit.Abstractions;

namespace SNM.Master.Tests;

// Run against both revisions; query counts are deterministic, timings are indicative only.
public sealed class PerformanceBaselineTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(100)] [InlineData(500)] [InlineData(1000)]
    public async Task RegistryAndMinuteFlush(int count)
    {
        var file = Path.Combine(Path.GetTempPath(), "snm-perf-" + Guid.NewGuid().ToString("N") + ".db");
        var counter = new Counter();
        var options = new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={file};Pooling=False")
            .AddInterceptors(counter).Options;
        var factory = new Factory(options);
        try
        {
            var now = DateTime.UtcNow;
            var settings = new SettingsService(factory, NullLogger<SettingsService>.Instance);
            var today = BillingPeriod.LocalToday(now, BillingPeriod.ResolveTimeZone(null, settings.Snapshot.TimeZoneId));
            var start = BillingPeriod.PeriodStart(today, 1);
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
                for (var id = 1; id <= count; id++)
                {
                    db.Nodes.Add(new Node { Id = id, PublicName = $"fixture-{id}", AgentKey = $"fixture-key-{id}", TrafficResetDay = 1 });
                    db.TrafficStates.Add(new TrafficState { NodeId = id, PrevRx = 100, PrevTx = 200 });
                    db.TrafficDaily.Add(new TrafficDaily { NodeId = id, Date = today, RxBytes = 10, TxBytes = 20 });
                    db.TrafficMonthly.Add(new TrafficMonthly { NodeId = id, PeriodStart = start, PeriodEnd = start.AddMonths(1), RxBytes = 10, TxBytes = 20 });
                }
                await db.SaveChangesAsync();
            }
            counter.Count = 0;
            var sw = Stopwatch.StartNew();
            var registry = new NodeRegistry(factory, settings, NullLogger<NodeRegistry>.Instance);
            await registry.LoadAsync(default);
            var loadMs = sw.Elapsed.TotalMilliseconds; var loadQueries = counter.Count;
            foreach (var n in registry.All)
            {
                n.Traffic.Dirty = true; n.Traffic.DayRx += 7; n.Traffic.PerRx += 7;
                n.FlushQueue.Enqueue(new Metric1m { NodeId = n.Id, Ts = 100, Samples = 1, RxBytes = 7 });
            }
            counter.Count = 0; sw.Restart();
            await new MinuteFlushService(factory, new DbWriteLock(), registry, NullLogger<MinuteFlushService>.Instance).FlushAsync(now, false, default);
            var flushMs = sw.Elapsed.TotalMilliseconds; var flushCommands = counter.Count;
            await using (var db = factory.CreateDbContext())
            {
                Assert.Equal(count, await db.Metrics1m.CountAsync());
                Assert.Equal(count * 17L, await db.TrafficDaily.SumAsync(x => x.RxBytes));
                Assert.Equal(count * 17L, await db.TrafficMonthly.SumAsync(x => x.RxBytes));
            }
            var json = JsonSerializer.Serialize(new { count, loadQueries, flushCommands, loadMs, flushMs });
            output.WriteLine(json);
            if (Environment.GetEnvironmentVariable("SNM_PERF_OUTPUT") is { Length: > 0 } dir)
            { Directory.CreateDirectory(dir); await File.WriteAllTextAsync(Path.Combine(dir, $"database-{count}.json"), json); }
        }
        finally { File.Delete(file); }
    }
    private sealed class Factory(DbContextOptions<SnmDbContext> options) : IDbContextFactory<SnmDbContext>
    { public SnmDbContext CreateDbContext() => new(options); }
    private sealed class Counter : DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { Count++; return ValueTask.FromResult(r); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData e, InterceptionResult<int> r, CancellationToken ct = default)
        { Count++; return ValueTask.FromResult(r); }
    }
}
