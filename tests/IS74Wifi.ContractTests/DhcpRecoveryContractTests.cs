using System.Net;
using System.Net.NetworkInformation;
using IS74Wifi.App;
using IS74Wifi.Core;

internal static class DhcpRecoveryContractTests
{
    public static async Task RunAsync()
    {
        using var temp = TempDirectory.Create();
        var clock = new Clock();
        var wifi = new NetworkPathSnapshot("wifi", "Wi-Fi", NetworkInterfaceType.Wireless80211,
            true, 13, null, null, [], "Campus Wi-Fi", false, HardwareInterface: true, DhcpEnabled: true);
        var apipa = wifi with { SourceIPv4 = IPAddress.Parse("169.254.1.2") };
        var healthy = wifi with { SourceIPv4 = IPAddress.Parse("10.11.52.104") };
        Assert(wifi.NeedsDhcpRecovery && apipa.NeedsDhcpRecovery, "missing IP and APIPA must be eligible");
        Assert(!wifi.CanAutomaticallyAuthorize && !apipa.CanAutomaticallyAuthorize, "DHCP must not bypass authorization gate");
        Assert(!healthy.NeedsDhcpRecovery && healthy.CanAutomaticallyAuthorize, "healthy path must not be renewed");
        Assert(!(wifi with { DhcpEnabled = false }).NeedsDhcpRecovery &&
               !(wifi with { DhcpEnabled = null }).NeedsDhcpRecovery &&
               !(wifi with { HardwareInterface = false }).NeedsDhcpRecovery &&
               !(wifi with { IsUp = false }).NeedsDhcpRecovery &&
               !(wifi with { Ssid = null }).NeedsDhcpRecovery &&
               !(wifi with { InterfaceType = NetworkInterfaceType.Ethernet }).NeedsDhcpRecovery,
            "static, unknown, virtual, disconnected or non-WLAN paths must not be renewed");

        IReadOnlyList<NetworkPathSnapshot> current = [wifi];
        var calls = 0;
        using var gate = new ManualResetEventSlim(false);
        var recovery = new DhcpRecoveryCoordinator(() => current, _ =>
        {
            Interlocked.Increment(ref calls);
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return 121;
        }, new DiagnosticLogger(new AppPaths(temp.Path)), clock);
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() == TimeSpan.FromSeconds(5), "initial delay must be five seconds");
        clock.Advance(4);
        recovery.Observe(current, default);
        Assert(calls == 0 && recovery.GetDelay() == TimeSpan.FromSeconds(1), "renewed too early");
        clock.Advance(1);
        recovery.Observe(current, default);
        try
        {
            await Until(() => Volatile.Read(ref calls) == 1);
            clock.Advance(100);
            recovery.Observe(current, default);
            Assert(calls == 1, "overlapping renewals");
            current = [];
            recovery.Observe(current, default);
            current = [wifi];
            recovery.Observe(current, default);
            Assert(calls == 1, "adapter reappearance overlapped pending native call");
        }
        finally { gate.Set(); }
        await Until(() => recovery.GetDelay() == TimeSpan.Zero);
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() == TimeSpan.FromSeconds(10), "first retry delay");
        clock.Advance(10);
        recovery.Observe(current, default);
        await Until(() => Volatile.Read(ref calls) == 2 && recovery.GetDelay() == TimeSpan.Zero);
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() == TimeSpan.FromSeconds(30), "second retry delay");
        clock.Advance(30);
        recovery.Observe(current, default);
        await Until(() => Volatile.Read(ref calls) == 3 && recovery.GetDelay() == TimeSpan.Zero);
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() == TimeSpan.FromSeconds(60), "retry cap");
        current = [healthy];
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() is null, "healthy address must clear recovery episode");
        current = [wifi];
        recovery.Observe(current, default);
        clock.Advance(5);
        // Binding changes after observation, before the queued call.
        current = [wifi with { Ssid = "Other Wi-Fi" }];
        recovery.Observe([wifi], default);
        await Until(() => recovery.GetDelay() == TimeSpan.Zero);
        Assert(calls == 3, "stale Wi-Fi binding reached native renew");
        recovery.Observe(current, default);
        Assert(recovery.GetDelay() == TimeSpan.FromSeconds(5), "new association needs new grace period");

        await AgentSchedulingAsync(wifi, healthy, new AppPaths(temp.Path));

        var ui = new InteractiveNetworkPathStatus("Wi-Fi", PathAuthorizationStatus.WaitingForIPv4,
            false, null, null, false);
        Assert(InteractiveTerminalUi.FormatPathPaneStatus(ui).StateText == "ожидание IP",
            "waiting adapter must have a distinct status");
        Assert(StatusService.FormatPathStatus(PathAuthorizationStatus.WaitingForIPv4).Contains("IPv4"),
            "report must show waiting address");
    }

    private static async Task AgentSchedulingAsync(NetworkPathSnapshot missing, NetworkPathSnapshot healthy, AppPaths paths)
    {
        var clock = new Clock();
        IReadOnlyList<NetworkPathSnapshot> current = [missing];
        var logger = new DiagnosticLogger(paths);
        var json = new JsonFileStore();
        var state = new PathAuthorizationStateStore(paths, json, new RuntimeStateStore(paths, json), clock);
        var probes = 0;
        var recovery = new DhcpRecoveryCoordinator(() => current, _ => 0, logger, clock);
        var agent = new PathAwareAgentCoordinator(() => new StoredSecrets("token", "9123456789"),
            () => "device", () => current, state, new NetworkPathProbe((path, _, _) =>
            {
                Assert(path.CanAutomaticallyAuthorize, "invalid IPv4 reached bound HTTP probe");
                probes++;
                return Task.FromResult(new InternetProbeResult(true, true, HttpStatusCode.Found, null,
                    TransportFailureKind.None, TimeSpan.Zero));
            }), new NoAuthorization(), new AppSettings(), logger, clock, dhcpRecovery: recovery);
        await agent.TickAsync();
        Assert(probes == 0 && agent.GetSleepDelay() == TimeSpan.FromSeconds(5),
            "no-path five-minute wait must be shortened for pending DHCP");
        Assert(!agent.CanUploadTelemetry(), "imminent DHCP recovery must not be delayed by upload");
        current = [healthy];
        await agent.TickAsync();
        Assert(probes == 1 && recovery.GetDelay() is null, "restored address must re-enter normal bound probing");
    }

    private sealed class NoAuthorization : IPathAuthorizationRunner
    {
        public Task<AuthorizationOutcome> RunAsync(NetworkPathSnapshot path, AuthorizationRequest request,
            PathAuthorizationExecutionContext? executionContext = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("unexpected authorization");
    }

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("DHCP test worker");
            await Task.Delay(10);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
}
