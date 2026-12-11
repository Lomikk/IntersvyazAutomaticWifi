namespace IS74Wifi.Core;

[Flags]
public enum NetworkChangeReason
{
    Unspecified = 1, WindowsAddress = 2, WindowsAvailability = 4, Ncsi = 8,
    Resume = 16, StartupOffline = 32, IpcCaptiveRefresh = 64
}

/// <summary>
/// Schedules independent physical authorization paths. It never treats VPN or
/// other non-hardware adapters as authorization targets and runs at most one
/// SMS authorization flow per tick.
/// </summary>
public sealed class PathAwareAgentCoordinator(
    Func<StoredSecrets?> loadSecrets,
    Func<string> getDeviceId,
    Func<IReadOnlyList<NetworkPathSnapshot>> enumeratePaths,
    PathAuthorizationStateStore state,
    NetworkPathProbe probe,
    IPathAuthorizationRunner authorization,
    AppSettings settings,
    DiagnosticLogger logger,
    TimeProvider? timeProvider = null,
    IAgentNotificationSink? notifications = null,
    PreferredNetworkPathResolver? preferredPathResolver = null,
    NetworkPathTelemetryRecorder? telemetry = null,
    Func<bool>? isVpnActive = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
    Func<IReadOnlyDictionary<string, int>?>? readConnectivityLevels = null,
    DhcpRecoveryCoordinator? dhcpRecovery = null)
{
    private static readonly TimeSpan NoPathRecheck = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PathSettlingRetryDelay = TimeSpan.FromSeconds(1);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // Test-only virtual delays; production retains Task.Delay without new timers.
    private readonly Func<TimeSpan, CancellationToken, Task> waitAsync =
        delayAsync ?? ((duration, token) => Task.Delay(duration, token));
    private NetworkPathIdentity? lastPreferredPath;
    private int connectivityChangePending;
    private readonly Dictionary<string, int?> lastProfileLevels = new(StringComparer.OrdinalIgnoreCase);

    public void NotifyNetworkConnectivityChanged(NetworkChangeReason reason = NetworkChangeReason.Unspecified) =>
        Interlocked.Or(ref connectivityChangePending, (int)reason);

    public TimeSpan GetSleepDelay()
    {
        var now = clock.GetUtcNow();
        var current = CurrentPaths();
        if (current.Count == 0)
        {
            return dhcpRecovery?.GetDelay() is { } recoveryDelay ? Clamp(Min(NoPathRecheck, recoveryDelay)) : NoPathRecheck;
        }

        var delay = PathAuthorizationSchedule.MaximumWait;
        foreach (var path in current)
        {
            var existing = state.Find(path.Identity);
            if (existing is null || existing.Status == PathAuthorizationStatus.Disconnected || PathAuthorizationSchedule.SnapshotChanged(existing, path))
            {
                return TimeSpan.FromMilliseconds(100);
            }

            delay = Min(delay, PathAuthorizationSchedule.GetDelay(existing, path, settings, now));
        }
        return Clamp(Min(delay, dhcpRecovery?.GetDelay() ?? delay));
    }

    public bool CanUploadTelemetry()
    {
        // A telemetry request can take ten seconds; do not delay an imminent DHCP attempt.
        if (dhcpRecovery?.GetDelay() is { } recoveryDelay && recoveryDelay <= TimeSpan.FromSeconds(10)) return false;
        var now = clock.GetUtcNow();
        var currentIds = CurrentPaths().Select(path => path.Identity).ToArray();
        foreach (var pathState in state.Load().Paths)
        {
            if (!currentIds.Any(id => SameIdentity(id, pathState.Identity)) || pathState.UserActionRequired)
            {
                continue;
            }
            if (PathAuthorizationSchedule.HasCompletedObservationWindow(pathState)) continue;
            if (pathState.Status == PathAuthorizationStatus.Captive)
            {
                return false;
            }
            if (pathState.NextAutomaticRetryUtc is { } retry && retry - now <= TimeSpan.FromMinutes(1))
            {
                return false;
            }
            if (!AgentTiming.CanUploadTelemetry(PathAuthorizationStateStore.ToRuntimeState(pathState), settings, now))
            {
                return false;
            }
        }
        return true;
    }

    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        var secrets = loadSecrets();
        if (secrets is null)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var paths = enumeratePaths();
        dhcpRecovery?.Observe(paths, cancellationToken);
        var changeReasons = (NetworkChangeReason)Interlocked.Exchange(ref connectivityChangePending, 0);
        var connectivityChanged = changeReasons != 0;
        var current = CurrentPaths(paths);
        state.MarkMissingAsDisconnected(current.Select(path => path.Identity).ToArray());
        if (current.Count == 0)
        {
            ObserveProfileChanges(current, changeReasons);
            return;
        }

        var preferredPath = preferredPathResolver?.Resolve(current);
        if (preferredPath is not null)
        {
            lastPreferredPath = preferredPath;
        }
        else if (lastPreferredPath is not null &&
                 !current.Any(path => SameIdentity(path.Identity, lastPreferredPath)))
        {
            lastPreferredPath = null;
        }

        var preferredSnapshot = lastPreferredPath is null
            ? null
            : current.FirstOrDefault(path => SameIdentity(path.Identity, lastPreferredPath));
        if (preferredSnapshot is not null)
        {
            var preferredState = state.Find(preferredSnapshot.Identity);
            if (ShouldFirePreferredTimerImmediately(preferredState, preferredSnapshot, now))
            {
                // Preserve the latency-first edge path: do not add VPN/interface
                // diagnostics before the immediate timer-triggered stepOne.
                await RunAuthorizationAsync(
                    preferredSnapshot,
                    secrets,
                    preferred: true,
                    vpnActive: null,
                    cancellationToken,
                    refreshAfterPreStepFailure: true).ConfigureAwait(false);
                return;
            }
        }

        // Read Windows only after the latency-first timer path has had its turn.
        var changedProfiles = ObserveProfileChanges(current, changeReasons);
        var explicitSynchronization = (changeReasons & (NetworkChangeReason.Resume | NetworkChangeReason.StartupOffline |
            NetworkChangeReason.IpcCaptiveRefresh | NetworkChangeReason.Unspecified)) != 0;
        var vpnActiveNow = telemetry is null ? false : SafeVpnActive();
        NetworkPathSnapshot? authorizationCandidate = null;
        foreach (var path in current
                     .OrderByDescending(path => lastPreferredPath is not null && SameIdentity(path.Identity, lastPreferredPath))
                     .ThenBy(PathSortKey, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = state.Find(path.Identity);
            var observationReason = ObservationReason(before, path);
            var changed = observationReason != "scheduled_recheck";
            var observed = state.Observe(path, now);
            if (!changed && PathAuthorizationSchedule.IsPreStepRetryPending(observed) &&
                observed.ExpectedExpiryUtc is { } retryExpiry &&
                now < retryExpiry + PathAuthorizationSchedule.ObservationAfterExpiry &&
                observed.NextAutomaticRetryUtc <= now)
            {
                // Continue a previously started timer recovery even if its last
                // observation was Unreachable or Windows changed path preference.
                await RunAuthorizationAsync(path, secrets, IsPreferred(path), vpnActiveNow,
                    cancellationToken, refreshAfterPreStepFailure: true).ConfigureAwait(false);
                return;
            }
            var profileChanged = changedProfiles.Contains(AdapterKey(path.AdapterId));
            var connectivityTriggeredProbe = !observed.UserActionRequired && (profileChanged ||
                (explicitSynchronization || readConnectivityLevels is null && connectivityChanged) &&
                PathAuthorizationSchedule.IsConnectivityEventDriven(observed, path));
            if (!changed && !connectivityTriggeredProbe &&
                PathAuthorizationSchedule.GetDelay(observed, path, settings, now) > TimeSpan.FromMilliseconds(100))
            {
                continue;
            }

            var probeReason = changed ? "binding." + observationReason : profileChanged ? "selected-profile.changed" : connectivityTriggeredProbe
                ? "event." + changeReasons.ToString().Replace(", ", "+") : "scheduled_recheck";
            var probeOutcome = await ProbePathAsync(path, changed, cancellationToken, reason: probeReason).ConfigureAwait(false);
            if (probeOutcome is null)
            {
                continue;
            }

            var result = probeOutcome.Result;
            var updated = state.RecordProbe(path, result, clock.GetUtcNow());
            logger.Write(DiagnosticLevel.Info,
                $"agent.path-probe adapter={Safe(path.Name)} status={result.Status} expiry={updated.ExpectedExpiryUtc:O}");
            NotifyCompletedUncertainWatch(path, updated);

            if (result.Status != NetworkPathProbeStatus.Captive &&
                ShouldRecordObservation(before, observationReason, probeOutcome))
            {
                telemetry?.RecordObservation(
                    path,
                    before,
                    observationReason,
                    probeOutcome.InitialStatus,
                    result.Status,
                    probeOutcome.SettlingRetryUsed,
                    probeOutcome.DurationMs,
                    IsPreferred(path),
                    vpnActiveNow,
                    clock.GetUtcNow());
            }

            if (result.Status != NetworkPathProbeStatus.Captive || updated.UserActionRequired)
            {
                continue;
            }
            if (updated.NextAutomaticRetryUtc is { } retryAt && retryAt > clock.GetUtcNow())
            {
                continue;
            }

            if (!await ConfirmCaptiveAsync(path, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // Only one SMS-producing flow may run in one tick. Because the
            // preferred Internet path is ordered first, it wins arbitration and
            // starts immediately instead of waiting for probes of backup paths.
            authorizationCandidate = path;
            break;
        }

        if (authorizationCandidate is null || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await RunAuthorizationAsync(
            authorizationCandidate,
            secrets,
            IsPreferred(authorizationCandidate),
            vpnActiveNow,
            cancellationToken).ConfigureAwait(false);
    }


    private async Task<ProbePathOutcome?> ProbePathAsync(
        NetworkPathSnapshot path,
        bool settlingAllowed,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        string reason = "pre-step-failure")
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        NetworkPathProbeResult first;
        try
        {
            first = await probe.ProbeAsync(path, timeout ?? InitialProbeTimeout, cancellationToken, reason).ConfigureAwait(false);
        }
        catch (DirectNetworkUnavailableException ex)
        {
            logger.Write(DiagnosticLevel.Warn,
                $"agent.path-probe unavailable adapter={Safe(path.Name)} error={ex.GetType().Name}");
            return UnreachableProbe(path, stopwatch.Elapsed.TotalMilliseconds);
        }

        if (!settlingAllowed ||
            first.Status is not (NetworkPathProbeStatus.Unreachable or NetworkPathProbeStatus.Ambiguous))
        {
            return new ProbePathOutcome(
                first,
                first.Status,
                SettlingRetryUsed: false,
                stopwatch.Elapsed.TotalMilliseconds);
        }

        logger.Write(DiagnosticLevel.Info,
            $"agent.path-probe settling adapter={Safe(path.Name)} first={first.Status}");
        try
        {
            await waitAsync(PathSettlingRetryDelay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        // The interface may have changed again while DHCP/ICS/NAT was settling.
        // Do not publish a stale failure for the old transport binding; the next
        // tick will immediately observe and probe the new snapshot instead.
        var current = CurrentPaths().FirstOrDefault(candidate => SameIdentity(candidate.Identity, path.Identity));
        if (current is null || !path.HasSameTransportBinding(current))
        {
            logger.Write(DiagnosticLevel.Info,
                $"agent.path-probe settling-changed adapter={Safe(path.Name)}");
            return null;
        }

        try
        {
            var retry = await probe.ProbeAsync(path, InitialProbeTimeout, cancellationToken, reason + ".settling-retry").ConfigureAwait(false);
            logger.Write(DiagnosticLevel.Info,
                $"agent.path-probe settling-retry adapter={Safe(path.Name)} status={retry.Status}");
            return new ProbePathOutcome(
                retry,
                first.Status,
                SettlingRetryUsed: true,
                stopwatch.Elapsed.TotalMilliseconds);
        }
        catch (DirectNetworkUnavailableException ex)
        {
            logger.Write(DiagnosticLevel.Warn,
                $"agent.path-probe settling-unavailable adapter={Safe(path.Name)} error={ex.GetType().Name}");
            return UnreachableProbe(path, stopwatch.Elapsed.TotalMilliseconds, first.Status, settlingRetryUsed: true);
        }
    }

    private bool ShouldFirePreferredTimerImmediately(
        PathAuthorizationState? pathState,
        NetworkPathSnapshot current,
        DateTimeOffset now)
    {
        if (pathState is null || pathState.UserActionRequired ||
            pathState.ExpectedExpiryUtc is not { } expiry || now < expiry ||
            pathState.EdgeWatchActive || PathAuthorizationSchedule.HasObservedInternetPastExpiry(pathState) ||
            PathAuthorizationSchedule.SnapshotChanged(pathState, current))
        {
            return false;
        }

        if (pathState.NextAutomaticRetryUtc is { } retry && retry > now)
        {
            return false;
        }

        if (PathAuthorizationSchedule.IsPreStepRetryPending(pathState))
        {
            return now < expiry + PathAuthorizationSchedule.ObservationAfterExpiry;
        }
        if (pathState.Status != PathAuthorizationStatus.Internet)
        {
            return false;
        }

        var lastAutomaticSendWasBeforeExpiry = pathState.AutomaticStepOneAttempts > 0 &&
                                                pathState.LastAttemptUtc is { } lastAttempt &&
                                                lastAttempt < expiry;
        return pathState.AutomaticStepOneAttempts == 0 || lastAutomaticSendWasBeforeExpiry;
    }

    private async Task<bool> ConfirmCaptiveAsync(
        NetworkPathSnapshot path,
        CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromMilliseconds(Math.Max(100, settings.GuardProbeIntervalMilliseconds));
        try
        {
            await waitAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        // Old installations persist a 300-ms guard budget. That is too short
        // for a fresh TCP handshake under VPN and cannot tolerate DNS fallback.
        // A second independent HTTP response remains mandatory, but it gets at
        // least the same end-to-end budget as the first probe.
        var timeout = TimeSpan.FromMilliseconds(Math.Max(
            (int)InitialProbeTimeout.TotalMilliseconds, settings.GuardProbeTimeoutMilliseconds));
        NetworkPathProbeResult confirmation;
        try
        {
            confirmation = await probe.ProbeAsync(path, timeout, cancellationToken, "captive-confirmation").ConfigureAwait(false);
        }
        catch (DirectNetworkUnavailableException ex)
        {
            logger.Write(DiagnosticLevel.Warn,
                $"agent.path-probe-confirm unavailable adapter={Safe(path.Name)} error={ex.GetType().Name}");
            return false;
        }

        var updated = state.RecordProbe(path, confirmation, clock.GetUtcNow());
        logger.Write(DiagnosticLevel.Info,
            $"agent.path-probe-confirm adapter={Safe(path.Name)} status={confirmation.Status} " +
            $"failure={confirmation.InternetProbe.FailureKind} elapsed-ms={confirmation.InternetProbe.Elapsed.TotalMilliseconds:F0} " +
            $"budget-ms={timeout.TotalMilliseconds:F0} expiry={updated.ExpectedExpiryUtc:O}");
        return confirmation.Status == NetworkPathProbeStatus.Captive && !updated.UserActionRequired;
    }

    private async Task RunAuthorizationAsync(
        NetworkPathSnapshot path,
        StoredSecrets secrets,
        bool preferred,
        bool? vpnActive,
        CancellationToken cancellationToken,
        bool refreshAfterPreStepFailure = false)
    {
        var candidateState = state.Find(path.Identity) ?? state.Observe(path);
        var reason = candidateState.AutomaticStepOneAttempts == 0
            ? AuthorizationAttemptReason.Automatic
            : AuthorizationAttemptReason.Retry;
        Publish(new AgentNotification(
            "Автоматическая авторизация Wi-Fi",
            $"Проверенный captive-путь: {path.Name}.",
            AgentNotificationImportance.Routine,
            AgentNotificationSeverity.Info));

        var outcome = await authorization.RunAsync(
            path,
            new AuthorizationRequest(
                secrets.Token,
                secrets.Phone,
                getDeviceId(),
                reason,
                Force: true),
            new PathAuthorizationExecutionContext(preferred, vpnActive, candidateState),
            cancellationToken).ConfigureAwait(false);

        if (outcome.Kind == AuthorizationOutcomeKind.Busy)
        {
            new AuthorizationStateManager(
                new PathRuntimeStateStore(state, path),
                settings,
                clock).ScheduleAutomaticRetry(TimeSpan.FromSeconds(1));
        }

        logger.Write(DiagnosticLevel.Info,
            $"agent.path-auth adapter={Safe(path.Name)} result={outcome.Kind} confirmed={outcome.InternetConfirmed}");
        NotifyOutcome(path, outcome);
        if (refreshAfterPreStepFailure && outcome.Kind == AuthorizationOutcomeKind.RetryableBeforeStepOne &&
            !cancellationToken.IsCancellationRequested)
        {
            // The critical transaction has already ended. Observe once per failed
            // retry, not at fast edge cadence. Internet ends speculative recovery;
            // other outcomes preserve the retry deadline.
            var current = CurrentPaths().FirstOrDefault(item => SameIdentity(item.Identity, path.Identity));
            if (current is null || !path.HasSameTransportBinding(current)) return;
            var retryAt = state.Find(path.Identity)?.NextAutomaticRetryUtc;
            var remaining = retryAt - clock.GetUtcNow();
            var probeBudget = remaining is { } left && left > PathAuthorizationSchedule.MinimumDelay
                ? Min(InitialProbeTimeout, left) : PathAuthorizationSchedule.MinimumDelay;
            var observation = await ProbePathAsync(path, settlingAllowed: false, cancellationToken,
                probeBudget).ConfigureAwait(false);
            var result = observation?.Result ?? new NetworkPathProbeResult(path.Identity,
                NetworkPathProbeStatus.Unreachable,
                new InternetProbeResult(false, false, null, null,
                    TransportFailureKind.DirectRouteUnavailable, TimeSpan.Zero));
            var updated = state.RecordProbe(path, result, clock.GetUtcNow());
            logger.Write(DiagnosticLevel.Info,
                $"agent.path-probe adapter={Safe(path.Name)} status={result.Status} expiry={updated.ExpectedExpiryUtc:O} reason=pre-step-failure");
            NotifyCompletedUncertainWatch(path, updated);
        }
    }

    private bool SafeVpnActive()
    {
        try
        {
            return isVpnActive?.Invoke() == true;
        }
        catch
        {
            return false;
        }
    }

    private bool IsPreferred(NetworkPathSnapshot path) =>
        lastPreferredPath is not null && SameIdentity(path.Identity, lastPreferredPath);

    private static string AdapterKey(string id) => Guid.TryParse(id, out var guid) ? guid.ToString("D") : id;

    private HashSet<string> ObserveProfileChanges(IReadOnlyList<NetworkPathSnapshot> current, NetworkChangeReason triggers)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (readConnectivityLevels is null) return changed;
        IReadOnlyDictionary<string, int>? levels;
        try { levels = readConnectivityLevels(); }
        catch { levels = null; }
        var normalized = levels?.ToDictionary(pair => AdapterKey(pair.Key), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var selected = current.Select(path => AdapterKey(path.AdapterId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var missing in lastProfileLevels.Keys.Where(key => !selected.Contains(key)).ToArray())
        {
            lastProfileLevels.Remove(missing);
            logger.Write(DiagnosticLevel.Info, $"agent.selected-path removed adapter={missing}");
        }
        foreach (var key in selected)
        {
            // -1 means profile absent; null means Windows data could not be read.
            int? level = normalized is null ? null : normalized.GetValueOrDefault(key, -1);
            var hasPrevious = lastProfileLevels.TryGetValue(key, out var previous);
            // A VPN may report global Internet at startup while this physical
            // profile is already captive. Synchronize that uncertain baseline once.
            if (!hasPrevious && level != 3)
            {
                changed.Add(key);
                logger.Write(DiagnosticLevel.Info,
                    $"agent.selected-profile baseline-check adapter={key} current={level?.ToString() ?? "unknown"}");
            }
            else if (hasPrevious && previous != level)
            {
                changed.Add(key);
                logger.Write(DiagnosticLevel.Info,
                    $"agent.selected-profile changed adapter={key} previous={previous?.ToString() ?? "unknown"} current={level?.ToString() ?? "unknown"} trigger={(triggers == 0 ? "local-resample" : triggers.ToString().Replace(", ", "+"))}");
            }
            lastProfileLevels[key] = level;
        }
        return changed;
    }

    private static string ObservationReason(PathAuthorizationState? before, NetworkPathSnapshot path)
    {
        if (before is null) return "appeared";
        if (before.Status == PathAuthorizationStatus.Disconnected) return "reappeared";
        return PathAuthorizationSchedule.SnapshotChanged(before, path) ? "changed" : "scheduled_recheck";
    }

    private static bool ShouldRecordObservation(
        PathAuthorizationState? before,
        string reason,
        ProbePathOutcome outcome) =>
        !string.Equals(reason, "scheduled_recheck", StringComparison.Ordinal) ||
        outcome.SettlingRetryUsed ||
        outcome.Result.Status != NetworkPathProbeStatus.Internet ||
        before?.Status != PathAuthorizationStatus.Internet;

    private static ProbePathOutcome UnreachableProbe(
        NetworkPathSnapshot path, double durationMs,
        NetworkPathProbeStatus initialStatus = NetworkPathProbeStatus.Unreachable,
        bool settlingRetryUsed = false) => new(
        new NetworkPathProbeResult(path.Identity, NetworkPathProbeStatus.Unreachable,
            new InternetProbeResult(false, false, null, null,
                TransportFailureKind.DirectRouteUnavailable, TimeSpan.Zero)),
        initialStatus, settlingRetryUsed, durationMs);

    private sealed record ProbePathOutcome(
        NetworkPathProbeResult Result,
        NetworkPathProbeStatus InitialStatus,
        bool SettlingRetryUsed,
        double DurationMs);

    private IReadOnlyList<NetworkPathSnapshot> CurrentPaths(IReadOnlyList<NetworkPathSnapshot>? observed = null) =>
        (observed ?? enumeratePaths())
            .Where(path => path.CanAutomaticallyAuthorize)
            .GroupBy(path => path.Identity)
            .Select(group => group.First())
            .ToArray();

    private static string PathSortKey(NetworkPathSnapshot path) =>
        $"{path.AdapterId}\u001f{path.Identity.NetworkDiscriminator}";

    private static bool SameIdentity(NetworkPathIdentity left, NetworkPathIdentity right) =>
        left.InterfaceType == right.InterfaceType &&
        string.Equals(left.AdapterId, right.AdapterId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.NetworkDiscriminator, right.NetworkDiscriminator, StringComparison.OrdinalIgnoreCase);

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;
    private static TimeSpan Clamp(TimeSpan value) =>
        value < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) :
        value > PathAuthorizationSchedule.MaximumWait ? PathAuthorizationSchedule.MaximumWait : value;
    private static string Safe(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    private void NotifyCompletedUncertainWatch(NetworkPathSnapshot path, PathAuthorizationState observed)
    {
        if (observed.ExpectedExpiryUtc is not { } expiry ||
            !PathAuthorizationSchedule.HasCompletedObservationWindow(observed) ||
            observed.Status is not (PathAuthorizationStatus.Unreachable or PathAuthorizationStatus.Ambiguous) ||
            !state.MarkConnectivityErrorNotified(path, expiry))
        {
            return;
        }
        logger.Write(DiagnosticLevel.Warn,
            $"agent.path-probe window-exhausted adapter={Safe(path.Name)} expiry={expiry:O} status={observed.Status}");
        Publish(new AgentNotification(
            "Не удалось проверить Wi-Fi",
            $"Путь {path.Name}: состояние Интернета не определено. Откройте IS74Wifi и при необходимости выполните авторизацию вручную.{ModemHint(path)}",
            AgentNotificationImportance.Important,
            AgentNotificationSeverity.Error));
    }

    private void NotifyOutcome(NetworkPathSnapshot path, AuthorizationOutcome outcome)
    {
        if (outcome.Kind == AuthorizationOutcomeKind.Success)
        {
            Publish(new AgentNotification(
                "Wi-Fi авторизован",
                $"Путь {path.Name} авторизован{(outcome.InternetConfirmed == true ? "; Интернет подтверждён" : string.Empty)}.",
                AgentNotificationImportance.Important,
                outcome.InternetConfirmed == true ? AgentNotificationSeverity.Success : AgentNotificationSeverity.Warning));
        }
        else if (outcome.Kind is AuthorizationOutcomeKind.BearerInvalid or AuthorizationOutcomeKind.UserActionRequired)
        {
            Publish(new AgentNotification(
                "Автоавторизация остановлена",
                $"Путь {path.Name}: требуется действие пользователя.{(outcome.Kind == AuthorizationOutcomeKind.UserActionRequired ? ModemHint(path) : string.Empty)}",
                AgentNotificationImportance.Important,
                AgentNotificationSeverity.Error));
        }
    }

    internal static string ModemHint(NetworkPathSnapshot path) => path.IsWifi ? string.Empty :
        " Если это USB-раздача телефона, возможно, используется LTE или другая сеть. Проверьте подключение телефона к Campus Wi-Fi.";

    private void Publish(AgentNotification notification)
    {
        if (notifications is null) return;
        try { notifications.Publish(notification); }
        catch (Exception ex)
        {
            logger.Write(DiagnosticLevel.Warn,
                $"notification.failed type={notification.Severity} error={ex.GetType().Name}:{ex.Message}");
        }
    }
}
