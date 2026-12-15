using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using SNM.Agent.Collectors;
using SNM.Agent.Collectors.Linux;
using SNM.Agent.Collectors.Shared;
using SNM.Agent.Net;
using SNM.Agent.Sampling;
using SNM.Contracts.Dtos;

namespace SNM.Agent.Tests;

public class P2AgentHardeningTests
{
    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("0.1.2.3", true)]
    [InlineData("::", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("fe80::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void Probe_runner_disallows_unspecified_and_link_local_addresses(string ip, bool disallowed)
    {
        Assert.Equal(disallowed, ProbeRunner.IsDisallowedProbeAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void Probe_runner_selects_ipv4_first_with_ipv6_fallback_and_filters_disallowed()
    {
        var candidates = ProbeRunner.SelectCandidates([
            IPAddress.Parse("169.254.169.254"),
            IPAddress.Parse("fe80::1"),
            IPAddress.Parse("2606:4700:4700::1111"),
            IPAddress.Parse("1.1.1.1"),
            IPAddress.Parse("8.8.8.8"),
        ]);

        Assert.Equal([IPAddress.Parse("1.1.1.1"), IPAddress.Parse("2606:4700:4700::1111")], candidates);
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("fe80::1")]
    [InlineData("")]
    public async Task Probe_runner_rejects_disallowed_or_empty_target_without_throwing(string address)
    {
        var target = new ProbeTargetDto { Id = 9, Revision = "r1", Kind = 1, Address = address, Port = 80, IntervalSec = 10, TimeoutMs = 1000 };
        var result = await ProbeRunner.MeasureAsync(target, CancellationToken.None);
        Assert.Equal(2, result.Status);
        Assert.Equal(-1, result.Microseconds);
    }

    [Theory]
    [InlineData(null, "(system)")]
    [InlineData("", "(system)")]
    [InlineData("none", "none")]
    [InlineData("socks5://user:p%40ss@10.0.0.1:1080", "socks5://10.0.0.1:1080")]
    [InlineData("http://admin:secret@proxy.internal:8080", "http://proxy.internal:8080")]
    [InlineData("http://proxy.internal:8080", "http://proxy.internal:8080")]
    public void Proxy_parser_mask_strips_credentials(string? raw, string expected)
    {
        var masked = ProxyParser.Mask(raw);
        Assert.Equal(expected, masked);
        Assert.DoesNotContain("secret", masked);
        Assert.DoesNotContain("p%40ss", masked);
    }

    [Theory]
    [InlineData(OperationalStatus.Up, true, true)]
    [InlineData(OperationalStatus.Up, false, true)]
    [InlineData(OperationalStatus.Unknown, true, true)]
    [InlineData(OperationalStatus.Unknown, false, false)]
    [InlineData(OperationalStatus.Down, true, false)]
    public void Ip_discovery_allows_unknown_status_for_linux_tunnels_only(OperationalStatus status, bool isLinux, bool usable)
    {
        Assert.Equal(usable, IpDiscovery.IsInterfaceStatusUsable(status, isLinux));
    }

    [Theory]
    [InlineData("/", "overlay", true)]
    [InlineData("/system", "ext4", true)]
    [InlineData("/devdata", "ext4", true)]
    [InlineData("/procdata", "xfs", true)]
    [InlineData("/sys", "ext4", false)]
    [InlineData("/sys/fs/cgroup", "ext4", false)]
    [InlineData("/dev", "ext4", false)]
    [InlineData("/dev/shm", "ext4", false)]
    [InlineData("/proc", "ext4", false)]
    [InlineData("/var/lib/docker/overlay2/abc", "overlay", false)]
    public void Disk_filter_counts_container_overlay_and_checks_mount_boundaries(string mount, string fs, bool expected)
    {
        Assert.Equal(expected, DiskFilter.IsCounted(mount, fs));
    }

    [Fact]
    public void Explicit_disk_include_keeps_btrfs_subvolumes_sharing_a_device()
    {
        var mounts = ProcMountsDiskSampler.ParseMounts([
            "/dev/nvme0n1p2 / btrfs rw,subvol=/@ 0 0",
            "/dev/nvme0n1p2 /home btrfs rw,subvol=/@home 0 0",
            "/dev/nvme0n1p2 /home btrfs rw,subvol=/@home 0 0",
        ]);

        var autoSelected = ProcMountsDiskSampler.Select(mounts, null);
        Assert.Single(autoSelected);
        Assert.Equal("/", autoSelected[0].Mount);

        var explicitSelected = ProcMountsDiskSampler.Select(mounts, ["/", "/home"]);
        Assert.Equal(["/", "/home"], explicitSelected.Select(m => m.Mount).ToArray());
    }

    [Fact]
    public void Subinterface_detection_excludes_vlan_but_keeps_bond_master()
    {
        var root = Path.Combine(Path.GetTempPath(), "snm-p2-sysfs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vlan = Path.Combine(root, "eth0.100");
            Directory.CreateDirectory(Path.Combine(vlan, "lower_eth0"));
            Assert.True(ProcNetDevSampler.IsSubInterfaceOfCountedLower(vlan));

            var bond = Path.Combine(root, "bond0");
            Directory.CreateDirectory(Path.Combine(bond, "lower_eth0", "master"));
            Assert.False(ProcNetDevSampler.IsSubInterfaceOfCountedLower(bond));

            var plain = Path.Combine(root, "eth0");
            Directory.CreateDirectory(plain);
            Assert.False(ProcNetDevSampler.IsSubInterfaceOfCountedLower(plain));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Cgroup_memory_and_cpu_quota_cap_container_capacity()
    {
        Assert.Null(LinuxCgroup.ParseMemoryLimitBytes("max"));
        Assert.Null(LinuxCgroup.ParseMemoryLimitBytes("9223372036854771712"));
        Assert.Equal(512UL * 1024 * 1024, LinuxCgroup.ParseMemoryLimitBytes((512UL * 1024 * 1024).ToString()));

        var inactive = LinuxCgroup.ParseInactiveFileBytes(["active_file 100", "inactive_file 67108864"]);
        Assert.Equal(67_108_864UL, inactive);

        var host = new MemorySample(TotalMb: 16384, UsedMb: 8000, SwapTotalMb: 2048, SwapUsedMb: 128);
        var limited = LinuxCgroup.ApplyMemoryLimit(host, 512UL * 1024 * 1024, 256UL * 1024 * 1024, inactive);
        Assert.Equal(512u, limited.TotalMb);
        Assert.Equal(192u, limited.UsedMb);

        // Limit above host capacity keeps host values intact
        var uncapped = LinuxCgroup.ApplyMemoryLimit(host, 32768UL * 1024 * 1024, 1024UL * 1024 * 1024);
        Assert.Equal(host, uncapped);

        Assert.False(LinuxCgroup.TryParseCpuMax("max 100000", out _, out _));
        Assert.True(LinuxCgroup.TryParseCpuMax("150000 100000", out var q, out var p));
        Assert.Equal((ushort)2, LinuxCgroup.ApplyCpuQuota(16, q, p));
        Assert.Equal((ushort)1, LinuxCgroup.ApplyCpuQuota(1, q, p));
    }

    [Fact]
    public void Sample_builder_does_not_commit_inventory_until_status_send_succeeds()
    {
        var disks = new FakeDiskSampler([new DiskInfoDto { Mount = "/", Fs = "ext4", TotalMb = 1000 }]);
        var sampler = new SampleBuilder(new FakeCollectorSet(disks));
        sampler.ResetBaseline();

        // Simulate hot-plugging a second disk
        disks.Current =
        [
            new DiskInfoDto { Mount = "/", Fs = "ext4", TotalMb = 1000 },
            new DiskInfoDto { Mount = "/data", Fs = "xfs", TotalMb = 2000 },
        ];

        var pending = sampler.PrepareStatusIfNeeded(due: false);
        Assert.NotNull(pending);
        Assert.Equal(2, pending!.Value.Report.Disks!.Length);

        // Before CommitStatus (e.g. ReportStatus failed), heartbeat still uses the old 1-disk inventory
        var hbBefore = sampler.BuildHeartbeat(1, 1000);
        Assert.Single(hbBefore.DiskUsedMb!);

        // And the next tick still sees the uncommitted change
        var retry = sampler.PrepareStatusIfNeeded(due: false);
        Assert.NotNull(retry);

        // Once committed, heartbeat switches to 2 disks and no redundant change is reported
        sampler.CommitStatus(retry!.Value);
        var hbAfter = sampler.BuildHeartbeat(2, 1000);
        Assert.Equal(2, hbAfter.DiskUsedMb!.Length);
        Assert.Null(sampler.PrepareStatusIfNeeded(due: false));
    }

    [Fact]
    public void WebSocket_auth_rejection_classifier_detects_401_and_403()
    {
        var ex401 = new WebSocketException("The server returned status code '401' when status code '101' was expected.");
        var ex403 = new WebSocketException("The server returned status code '403' when status code '101' was expected.");
        var exInner = new WebSocketException("Handshake failed", new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));
        var ex502 = new WebSocketException("The server returned status code '502' when status code '101' was expected.");

        Assert.True(AgentSession.IsAuthRejectedWebSocketException(ex401));
        Assert.True(AgentSession.IsAuthRejectedWebSocketException(ex403));
        Assert.True(AgentSession.IsAuthRejectedWebSocketException(exInner));
        Assert.False(AgentSession.IsAuthRejectedWebSocketException(ex502));
    }

    private sealed class FakeDiskSampler(DiskInfoDto[] initial) : IDiskSampler
    {
        public DiskInfoDto[] Current { get; set; } = initial;
        public DiskInfoDto[] Inventory() => Current;
        public uint[] UsedMb(DiskInfoDto[] inventory) => inventory.Select((_, i) => (uint)(100 + i)).ToArray();
    }

    private sealed class FakeCollectorSet(IDiskSampler disk) : ICollectorSet
    {
        public ICpuSampler Cpu { get; } = new FakeCpu();
        public IMemorySampler Memory { get; } = new FakeMem();
        public ILoadSampler Load { get; } = new FakeLoad();
        public INetSampler Net { get; } = new FakeNet();
        public IDiskSampler Disk => disk;
        public IIpDiscovery Ips { get; } = new FakeIps();
        public ISystemInfo System { get; } = new FakeSys();

        private sealed class FakeCpu : ICpuSampler { public ushort Sample() => 123; }
        private sealed class FakeMem : IMemorySampler { public MemorySample Sample() => new(1024, 512, 0, 0); }
        private sealed class FakeLoad : ILoadSampler { public ushort Load1x100() => 50; }
        private sealed class FakeNet : INetSampler { public NetSample Sample() => new(1000, 2000, ["eth0"]); }
        private sealed class FakeIps : IIpDiscovery { public string[] Discover() => ["10.0.0.2"]; }
        private sealed class FakeSys : ISystemInfo
        {
            public string Hostname => "host";
            public string Os => "Linux";
            public string Kernel => "6.8";
            public string Arch => "x64";
            public string CpuModel => "CPU";
            public ushort CpuCores => 4;
            public string Virt => "";
            public uint UptimeSec() => 100;
            public ushort ProcCount() => 42;
        }
    }
}
