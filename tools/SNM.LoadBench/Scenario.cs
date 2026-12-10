using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SNM.Contracts;
using SNM.Contracts.Dtos;
using SNM.Contracts.Protocol;
using SNM.Master.Data;
using SNM.Master.Data.Entities;

namespace SNM.LoadBench;

public sealed class Scenario(BenchOptions options)
{
    private sealed class Agent(int id, HubConnection connection)
    {
        public readonly int Id = id;
        public readonly HubConnection Connection = connection;
        public readonly long[] Stamps = new long[256];
        public readonly int[] Markers = new int[256];
        public uint LastSent;
        public Task Loop = Task.CompletedTask;
    }
    private sealed class Viewer(int nodes, HubConnection connection)
    {
        public readonly HubConnection Connection = connection;
        public readonly uint[] LastSeq = new uint[nodes + 1];
        public readonly bool[] Seen = new bool[nodes + 1];
        public readonly TaskCompletionSource<int> Snapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Agent?[] _agents = new Agent?[options.Agents + 1];
    private readonly List<Viewer> _viewers = [];
    private readonly ProtocolCounters _agentBytes = new(), _publicBytes = new(), _adminBytes = new();
    private readonly LatencyHistogram _latency = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly List<object> _resources = [];
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromMinutes(6));
    private readonly CancellationTokenSource _stopHeartbeats = new();
    private long _sent, _batchMessages, _unmatched, _measureStart;
    private int _errorsCount;
    private volatile bool _measuring, _tearingDown;
    private long _peakMaster, _peakGenerator;
    private const long MemoryLimit = 2L * 1024 * 1024 * 1024;

    private void Error(string text)
    {
        if (_tearingDown) return;
        Interlocked.Increment(ref _errorsCount);
        if (_errors.Count < 20) _errors.Enqueue(text);
    }
    private HubConnection Connect(Uri origin, string path, ProtocolCounters counters, string? key = null, string? token = null)
    {
        var builder = new HubConnectionBuilder().WithUrl(new Uri(origin, path), o =>
        {
            o.Transports = HttpTransportType.WebSockets; o.SkipNegotiation = true;
            o.WebSocketConfiguration = ws => ws.Proxy = null;
            o.HttpMessageHandlerFactory = _ => new HttpClientHandler { UseProxy = false };
            if (key is not null) o.Headers[ProtocolConstants.AgentKeyHeader] = key;
            if (token is not null) o.AccessTokenProvider = () => Task.FromResult<string?>(token);
        }).ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Error));
        IHubProtocol protocol = key is not null ? new SnmMessagePackHubProtocol() : new MessagePackHubProtocol();
        builder.Services.Replace(ServiceDescriptor.Singleton<IHubProtocol>(new CountingProtocol(protocol, counters)));
        var connection = builder.Build();
        connection.Closed += error => { Error($"Unexpected {path} disconnect ({error?.GetType().Name ?? "closed"})"); return Task.CompletedTask; };
        return connection;
    }
    private async Task HeartbeatsAsync(Agent a)
    {
        try
        {
            // Stagger senders so the test is not an artificial synchronized burst.
            await Task.Delay(a.Id * 37 % 2000, _stopHeartbeats.Token);
            uint seq = 0; long previous = 0;
            while (!_stopHeartbeats.IsCancellationRequested)
            {
                seq++; long stamp = Stopwatch.GetTimestamp(); int slot = (int)(seq % 256);
                a.Markers[slot] = (int)seq; Volatile.Write(ref a.Stamps[slot], stamp);
                await a.Connection.SendAsync(AgentHubMethods.Heartbeat, new HeartbeatDto
                {
                    Seq = seq, ElapsedMs = previous == 0 ? 0 : (uint)Math.Clamp(Stopwatch.GetElapsedTime(previous, stamp).TotalMilliseconds, 1, 60000),
                    Cpu = (ushort)(100 + seq), MemUsedMb = 512, DiskUsedMb = [2048],
                    NetRxBytes = 1_000_000 + seq * 2048UL, NetTxBytes = 500_000 + seq * 1024UL,
                }, _deadline.Token);
                a.LastSent = seq; Interlocked.Increment(ref _sent); previous = stamp;
                await Task.Delay(2000, _stopHeartbeats.Token);
            }
        }
        catch (OperationCanceledException) when (_stopHeartbeats.IsCancellationRequested || _deadline.IsCancellationRequested) { }
        catch (Exception ex) { Error($"Agent {a.Id} send failed ({ex.GetType().Name})"); }
    }
    private void Observe(Viewer viewer, PublicNodeLiveDto live, bool batch)
    {
        if (live.Id < 1 || live.Id > options.Agents || live.Cpu < 101) return;
        uint seq = (uint)(live.Cpu - 100);
        if (seq <= viewer.LastSeq[live.Id]) return;
        viewer.LastSeq[live.Id] = seq;
        if (!batch || !_measuring) return;
        var agent = _agents[live.Id]!; int slot = (int)(seq % 256);
        long stamp = Volatile.Read(ref agent.Stamps[slot]);
        if (agent.Markers[slot] != seq || stamp == 0) { Interlocked.Increment(ref _unmatched); return; }
        if (stamp < Interlocked.Read(ref _measureStart)) return;
        viewer.Seen[live.Id] = true;
        _latency.Record(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
    }
    private async Task SampleResourcesAsync(Process master, Process generator, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            master.Refresh(); generator.Refresh();
            if (master.HasExited) { Error("Master exited during run"); _deadline.Cancel(); return; }
            long m = master.WorkingSet64, g = generator.WorkingSet64;
            if (m > MemoryLimit || g > MemoryLimit) { Error("2 GiB per-process working-set safety limit reached"); _deadline.Cancel(); return; }
            if (_measuring)
            {
                _peakMaster = Math.Max(_peakMaster, m); _peakGenerator = Math.Max(_peakGenerator, g);
                _resources.Add(new { atUtc = DateTime.UtcNow, masterWorkingSetBytes = m, generatorWorkingSetBytes = g,
                    masterCpuSeconds = master.TotalProcessorTime.TotalSeconds, generatorCpuSeconds = generator.TotalProcessorTime.TotalSeconds });
            }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
        }
    }
    private static string Repository()
    {
        for (var p = new DirectoryInfo(Environment.CurrentDirectory); p is not null; p = p.Parent)
            if (File.Exists(Path.Combine(p.FullName, "ServerNodeMonitor.slnx"))) return p.FullName;
        throw new InvalidOperationException("Run from within the repository.");
    }
    private static async Task<string[]> SeedAsync(string file, int count)
    {
        var opts = new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options;
        await using var db = new SnmDbContext(opts); await db.Database.MigrateAsync();
        var keys = new string[count + 1]; var now = DateTime.UtcNow;
        for (int id = 1; id <= count; id++)
        {
            keys[id] = SNM.Master.Auth.Tokens.NewAgentKey();
            db.Nodes.Add(new Node { Id = id, PublicName = $"load-node-{id}", AgentKey = keys[id], SortOrder = id,
                Enabled = true, PublicVisible = true, AlertsEnabled = false, CreatedAt = now, UpdatedAt = now });
        }
        db.Settings.Add(new Setting { Key = "alert.enabled", Value = "false", UpdatedAt = now });
        await db.SaveChangesAsync(); return keys;
    }
    public async Task<int> RunAsync()
    {
        string repo = Repository(); string masterDll = Path.Combine(repo, "src/SNM.Master/bin/Release/net10.0/snm-master.dll");
        if (!File.Exists(masterDll)) throw new InvalidOperationException("Build the Release Master first.");
        string runId = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{options.Agents}a-{options.Viewers}v-{Guid.NewGuid():N}";
        string output = Path.Combine(options.Output, runId); Directory.CreateDirectory(output);
        string temp = Path.Combine(Path.GetTempPath(), "snm-load-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
        string dbFile = Path.Combine(temp, "snm.db"); Process? master = null; HubConnection? admin = null; Task monitor = Task.CompletedTask;
        using var stopMonitor = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);
        using var generator = Process.GetCurrentProcess(); using var log = new StreamWriter(Path.Combine(output, "master.log"));
        object result = new { passed = false, error = "Run did not complete" }; bool passed = false; int logChars = 0;
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; _deadline.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            Console.WriteLine($"RUN {runId}: seeding disposable database");
            var keys = await SeedAsync(dbFile, options.Agents);
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            Uri origin = BenchOptions.LoopbackUri(port);
            var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.Combine(repo, "src/SNM.Master"), UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(masterDll);
            foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("SNM_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Snm__", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Kestrel__", StringComparison.OrdinalIgnoreCase)).ToArray()) psi.Environment.Remove(key);
            string password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
            psi.Environment["DOTNET_ENVIRONMENT"] = "Production"; psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production"; psi.Environment["SNM_LISTEN"] = origin.ToString();
            psi.Environment["SNM_DATA_DIR"] = temp; psi.Environment["SNM_ADMIN_PASSWORD"] = password; psi.Environment["SNM_GEOIP_ENABLED"] = "false";
            psi.Environment["Snm__Dev__WebSourceDir"] = ""; psi.Environment["Logging__LogLevel__Default"] = "Warning";
            master = Process.Start(psi) ?? throw new InvalidOperationException("Cannot start Master");
            void Capture(object sender, DataReceivedEventArgs e) { if (e.Data is null) return; lock (log) if (logChars < 2_000_000) { log.WriteLine(e.Data); logChars += e.Data.Length; } }
            master.OutputDataReceived += Capture; master.ErrorDataReceived += Capture; master.BeginOutputReadLine(); master.BeginErrorReadLine();
            monitor = SampleResourcesAsync(master, generator, stopMonitor.Token);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(5) };
            bool ready = false;
            for (int i = 0; i < 150 && !ready; i++)
            {
                _deadline.Token.ThrowIfCancellationRequested();
                try { ready = (await http.GetAsync("healthz", _deadline.Token)).IsSuccessStatusCode; } catch (HttpRequestException) { }
                if (!ready) await Task.Delay(200, _deadline.Token);
            }
            if (!ready) throw new InvalidOperationException("Master startup timeout");
            using var login = await http.PostAsJsonAsync("api/auth/login", new { username = "admin", password }, _deadline.Token); login.EnsureSuccessStatusCode();
            var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>(_deadline.Token);
            string token = loginBody.GetProperty("data").GetProperty("accessToken").GetString()!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var setup = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(1, options.Agents), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = _deadline.Token }, async (id, ct) =>
            {
                var connection = Connect(origin, HubRoutes.Agent, _agentBytes, keys[id]); var agent = new Agent(id, connection); _agents[id] = agent;
                await connection.StartAsync(ct);
                var cfg = await connection.InvokeAsync<AgentConfigDto>(AgentHubMethods.Register, new RegisterDto
                {
                    AgentVersion = "load-fixture", Hostname = $"fixture-{id}", Os = "Debian 12", Arch = "x64", CpuCores = 2, MemTotalMb = 2048,
                    Disks = [new DiskInfoDto { Mount = "/", Fs = "ext4", TotalMb = 20480 }], Ips = [], UptimeSec = 3600, IntervalMs = 2000, NetIfs = "fixture0",
                }, ct);
                if (cfg.IntervalMs != 2000) throw new InvalidOperationException("Unexpected heartbeat interval");
                agent.Loop = HeartbeatsAsync(agent);
            });
            double connectMs = setup.Elapsed.TotalMilliseconds;
            Console.WriteLine($"RUN {runId}: {options.Agents} Agents registered in {connectMs:F0} ms");
            for (int v = 0; v < options.Viewers; v++)
            {
                var connection = Connect(origin, HubRoutes.Public, _publicBytes); var viewer = new Viewer(options.Agents, connection); _viewers.Add(viewer);
                connection.On<PublicSnapshotDto>(PublicHubMethods.Snapshot, s => { foreach (var n in s.Nodes) Observe(viewer, n.Live, false); viewer.Snapshot.TrySetResult(s.Nodes.Length); });
                connection.On<PublicBatchDto>(PublicHubMethods.Batch, b => { if (_measuring) Interlocked.Increment(ref _batchMessages); foreach (var n in b.Items) Observe(viewer, n, true); });
                await connection.StartAsync(_deadline.Token);
                if (await viewer.Snapshot.Task.WaitAsync(TimeSpan.FromSeconds(20), _deadline.Token) != options.Agents) throw new InvalidOperationException("Incomplete visitor snapshot");
            }
            admin = Connect(origin, HubRoutes.Admin, _adminBytes, token: token); admin.On<AdminSnapshotDto>(AdminHubMethods.Snapshot, _ => { }); admin.On<AdminBatchDto>(AdminHubMethods.Batch, _ => { });
            await admin.StartAsync(_deadline.Token); await Task.Delay(8000, _deadline.Token);
            master.Refresh(); generator.Refresh(); var mc = master.TotalProcessorTime; var gc = generator.TotalProcessorTime;
            var ab = _agentBytes.Read(); var pb = _publicBytes.Read(); long before = Interlocked.Read(ref _sent);
            Interlocked.Exchange(ref _measureStart, Stopwatch.GetTimestamp()); _measuring = true;
            Console.WriteLine($"RUN {runId}: measuring {options.Seconds} seconds with {options.Viewers} viewers");
            await Task.Delay(options.Seconds * 1000, _deadline.Token);
            _measuring = false; double duration = Stopwatch.GetElapsedTime(Interlocked.Read(ref _measureStart)).TotalSeconds;
            long sent = Interlocked.Read(ref _sent) - before; var agentWire = _agentBytes.Read(); var publicWire = _publicBytes.Read();
            master.Refresh(); generator.Refresh(); double masterCpu = (master.TotalProcessorTime - mc).TotalSeconds / duration * 100, generatorCpu = (generator.TotalProcessorTime - gc).TotalSeconds / duration * 100;
            _stopHeartbeats.Cancel(); await Task.WhenAll(_agents.Skip(1).Select(a => a!.Loop));
            AdminSnapshotDto? terminal = null; bool terminalMatched = false, viewersMatched = false;
            for (int i = 0; i < 25; i++)
            {
                terminal = await admin.InvokeAsync<AdminSnapshotDto>(AdminHubMethods.GetSnapshot, _deadline.Token);
                terminalMatched = terminal.Nodes.Length == options.Agents && terminal.Nodes.All(n => n.Seq == _agents[n.Id]!.LastSent && n.Status == NodeStatus.Online);
                viewersMatched = _viewers.All(v => _agents.Skip(1).All(a => v.LastSeq[a!.Id] == a.LastSent));
                if (terminalMatched && viewersMatched) break;
                await Task.Delay(400, _deadline.Token);
            }
            using var db = new SnmDbContext(new DbContextOptionsBuilder<SnmDbContext>().UseSqlite($"Data Source={dbFile};Pooling=False").Options);
            int persistedNodes = await db.Metrics1m.Select(m => m.NodeId).Distinct().CountAsync(_deadline.Token);
            long persistedSamples = await db.Metrics1m.SumAsync(m => (long)m.Samples, _deadline.Token);
            using var infoResponse = await http.GetAsync("api/system/info", _deadline.Token); infoResponse.EnsureSuccessStatusCode();
            var info = (await infoResponse.Content.ReadFromJsonAsync<JsonElement>(_deadline.Token)).GetProperty("data");
            int covered = _viewers.Sum(v => v.Seen.Skip(1).Count(x => x)); double rateFraction = sent / (options.Agents * duration / 2);
            bool minuteCovered = persistedNodes == options.Agents;
            passed = _errorsCount == 0 && terminalMatched && viewersMatched && covered == options.Agents * options.Viewers &&
                _latency.Count > 0 && _latency.Percentile(.95) <= 5000 && _latency.Overflow == 0 && rateFraction >= .9 && (options.Seconds < 65 || minuteCovered);
            stopMonitor.Cancel(); await monitor;
            result = new
            {
                passed, options.Agents, options.Viewers, requestedSeconds = options.Seconds, measuredSeconds = duration, registrationMs = connectMs,
                heartbeatTransportSends = sent, heartbeatTransportSendsPerSecond = sent / duration, targetRateFraction = rateFraction,
                publicBatchMessages = _batchMessages, latencySamples = _latency.Count, latencyP50Ms = _latency.Percentile(.5), latencyP95Ms = _latency.Percentile(.95), latencyP99Ms = _latency.Percentile(.99),
                unmatchedCorrelations = _unmatched, latencyOverflowOver60s = _latency.Overflow, coveredNodeViewerPairs = covered, terminalMatched, viewersMatched,
                masterCpuPercentOneCore = masterCpu, masterCpuPercentMachine = masterCpu / Environment.ProcessorCount,
                generatorCpuPercentOneCore = generatorCpu, masterPeakSampledWorkingSetBytes = _peakMaster, generatorPeakSampledWorkingSetBytes = _peakGenerator,
                agentSignalRBytesSent = agentWire.Sent - ab.Sent, publicSignalRBytesReceived = publicWire.Received - pb.Received,
                persistedMetricNodes = persistedNodes, persistedMetricSamples = persistedSamples, minutePersistenceCovered = minuteCovered, minutePersistenceRequired = options.Seconds >= 65,
                dbBytes = info.GetProperty("dbSizeBytes").GetInt64(), walBytes = info.GetProperty("walSizeBytes").GetInt64(),
                errors = _errors.ToArray(), errorsCount = _errorsCount,
            };
        }
        catch (Exception ex) { passed = false; Error($"{ex.GetType().Name}: {ex.Message}"); result = new { passed = false, options.Agents, options.Viewers, options.Seconds, errorsCount = _errorsCount, errors = _errors.ToArray() }; }
        finally
        {
            _measuring = false; _tearingDown = true; _stopHeartbeats.Cancel(); _deadline.Cancel(); stopMonitor.Cancel();
            try { await monitor; } catch { }
            try { await Task.WhenAll(_agents.Skip(1).Where(a => a is not null).Select(a => a!.Loop)); } catch { }
            var connections = _agents.Skip(1).Where(a => a is not null).Select(a => a!.Connection).Concat(_viewers.Select(v => v.Connection)).ToList(); if (admin is not null) connections.Add(admin);
            await Parallel.ForEachAsync(connections, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (c, _) => { try { await c.DisposeAsync(); } catch { } });
            if (master is not null) { if (!master.HasExited) master.Kill(entireProcessTree: true); await master.WaitForExitAsync(); master.Dispose(); }
            var report = new { schemaVersion = 1, runId, atUtc = DateTime.UtcNow, transport = "loopback WebSockets + MessagePack; no TLS/proxy/browser rendering", registrationConcurrency = 16, adminObserverConnections = 1,
                host = new { logicalCpus = Environment.ProcessorCount, os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(), runtime = RuntimeInformation.FrameworkDescription },
                masterDllSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(masterDll))), result,
                caveats = new[] { "Simulator and Master share one host.", "Send completion is not an acceptance acknowledgement.", "Batches coalesce intermediate live values; terminal equality is not a no-loss proof.", "Protocol bytes exclude transport framing; memory peaks are 1s samples.", "Master is terminated after sampling; persisted samples omit the last unflushed bucket." } };
            await File.WriteAllTextAsync(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(report, BenchProgram.Json));
            await File.WriteAllTextAsync(Path.Combine(output, "resources.json"), JsonSerializer.Serialize(_resources, BenchProgram.Json));
            await log.FlushAsync();
            if (Path.GetDirectoryName(temp) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(temp).StartsWith("snm-load-", StringComparison.Ordinal))
                try { Directory.Delete(temp, true); } catch (IOException) { Console.Error.WriteLine("Temporary fixture directory retained: " + temp); }
            Console.WriteLine($"REPORT {Path.Combine(output, "summary.json")} PASSED={passed}");
            Console.CancelKeyPress -= cancel;
            _deadline.Dispose(); _stopHeartbeats.Dispose();
        }
        return passed ? 0 : 1;
    }
}
