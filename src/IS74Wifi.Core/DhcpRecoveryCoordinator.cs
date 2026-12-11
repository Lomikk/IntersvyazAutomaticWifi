namespace IS74Wifi.Core;

/// <summary>Nonblocking recovery of selected, associated DHCP Wi-Fi adapters.</summary>
public sealed class DhcpRecoveryCoordinator(
    Func<IReadOnlyList<NetworkPathSnapshot>> enumerate,
    Func<NetworkPathSnapshot, uint> renew,
    DiagnosticLogger logger,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, Episode> episodes = new(StringComparer.OrdinalIgnoreCase);

    // Calls are serialized by the agent. Native work runs off the agent thread.
    // Keep an in-flight call even if the interface disappears: never overlap renewals.
    public void Observe(IReadOnlyList<NetworkPathSnapshot> paths, CancellationToken token)
    {
        lock (gate) ObserveCore(paths, token);
    }

    private void ObserveCore(IReadOnlyList<NetworkPathSnapshot> paths, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var missing = paths.Where(path => path.NeedsDhcpRecovery)
            .GroupBy(path => path.AdapterId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in episodes.Keys.ToArray())
        {
            var episode = episodes[key];
            if (episode.Work is { IsCompleted: false }) continue;
            if (!missing.TryGetValue(key, out var path) || !SameBinding(path, episode.Path))
            {
                episodes.Remove(key);
                logger.Write(DiagnosticLevel.Info, $"dhcp.recovery end adapter={key}");
                continue;
            }
            if (episode.Work is not null)
            {
                episode.Work = null;
                episode.Next = now + RetryDelays[Math.Min(episode.Attempts - 1, RetryDelays.Length - 1)];
            }
        }
        foreach (var path in missing.Values)
        {
            if (!episodes.TryGetValue(path.AdapterId, out var episode))
            {
                episodes[path.AdapterId] = new Episode(path, now + InitialDelay);
                logger.Write(DiagnosticLevel.Info, $"dhcp.recovery waiting adapter={path.AdapterId} delay-ms=5000");
                continue;
            }
            if (episode.Work is not null || episode.Next > now || token.IsCancellationRequested) continue;
            episode.Attempts++;
            episode.Work = Task.Run(() =>
            {
                if (token.IsCancellationRequested) return;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    // A queued task must not renew an already recovered or changed path.
                    if (!enumerate().Any(candidate => candidate.NeedsDhcpRecovery && SameBinding(candidate, path)) ||
                        token.IsCancellationRequested) return;
                    logger.Write(DiagnosticLevel.Info, $"dhcp.recovery start adapter={path.AdapterId} ifIndex={path.InterfaceIndex}");
                    var code = renew(path);
                    logger.Write(code == 0 ? DiagnosticLevel.Info : DiagnosticLevel.Warn,
                        $"dhcp.recovery result adapter={path.AdapterId} code={code} elapsed-ms={elapsed.ElapsedMilliseconds}");
                }
                catch (Exception ex)
                {
                    logger.Write(DiagnosticLevel.Warn,
                        $"dhcp.recovery failed adapter={path.AdapterId} error={ex.GetType().Name} elapsed-ms={elapsed.ElapsedMilliseconds}");
                }
            });
        }
    }

    public TimeSpan? GetDelay()
    {
        lock (gate) return GetDelayCore();
    }

    private TimeSpan? GetDelayCore()
    {
        if (episodes.Count == 0) return null;
        var now = clock.GetUtcNow();
        return episodes.Values.Min(episode => episode.Work is not null
            ? (episode.Work.IsCompleted ? TimeSpan.Zero : TimeSpan.FromSeconds(1))
            : episode.Next > now ? episode.Next - now : TimeSpan.Zero);
    }

    public static bool SameBinding(NetworkPathSnapshot a, NetworkPathSnapshot b) =>
        string.Equals(a.AdapterId, b.AdapterId, StringComparison.OrdinalIgnoreCase) &&
        a.InterfaceIndex == b.InterfaceIndex &&
        string.Equals(a.Ssid, b.Ssid, StringComparison.Ordinal);

    private sealed class Episode(NetworkPathSnapshot path, DateTimeOffset next)
    {
        public NetworkPathSnapshot Path { get; } = path;
        public DateTimeOffset Next { get; set; } = next;
        public int Attempts { get; set; }
        public Task? Work { get; set; }
    }
}
