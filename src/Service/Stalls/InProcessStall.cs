namespace Service.Stalls;

/// <summary>
/// Makes every /work request wait while a stall lasts, like requests waiting for a lock that something else holds. The
/// process keeps running, so Kestrel still accepts requests and the latency log's timer covers the wait.
/// </summary>
/// <remarks>
/// Requests only wait for the stall, never for each other: between stalls nothing is serialised. They wait without
/// blocking a thread, so the stall doesn't also starve the thread pool.
/// </remarks>
internal sealed class InProcessStall
{
    /// <param name="HoldRequestedNs">Just before requests start to wait, in Unix ns.</param>
    /// <param name="HeldNs">Just after every new request waits.</param>
    /// <param name="ReleaseRequestedNs">Just before the waiting requests are let go.</param>
    /// <param name="ReleasedNs">Just after they have been let go.</param>
    private sealed record StallTimes(long HoldRequestedNs, long HeldNs, long ReleaseRequestedNs, long ReleasedNs);

    private const string FileName = "stalls.csv";

    private readonly TimeProvider          _time;
    private readonly List<StallTimes>      _stalls = [];
    private          TaskCompletionSource? _release;
    private          Task?                 _run;

    public InProcessStall(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>
    /// Starts the schedule in the background.
    /// </summary>
    /// <returns>False if a schedule was already started, or if its first stall is already in the past.</returns>
    public bool TryStart(StallSchedule schedule, CancellationToken cancellationToken)
    {
        if (_run is not null || StartOf(schedule, 0) <= _time.GetUtcNow())
        {
            return false;
        }

        _run = RunAsync(schedule, cancellationToken);
        return true;
    }

    /// <summary>
    /// Completes at once between stalls, and at the end of the stall during one.
    /// </summary>
    public Task WaitAsync() => Volatile.Read(ref _release)?.Task ?? Task.CompletedTask;

    /// <summary>
    /// Waits for the last stall, then writes stalls.csv with the columns scripts/stall.cs uses, so the analysis reads
    /// both kinds of stall the same way.
    /// </summary>
    public async Task WriteCsvAsync(string directory, CancellationToken cancellationToken)
    {
        if (_run is null)
        {
            return;
        }

        await _run.WaitAsync(cancellationToken);
        await File.WriteAllLinesAsync(
            Path.Combine(directory, FileName),
            [
                "pause_requested,pause_done,unpause_requested,unpause_done",
                .. _stalls.Select(static s => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{s.HoldRequestedNs},{s.HeldNs},{s.ReleaseRequestedNs},{s.ReleasedNs}")),
            ],
            cancellationToken);
    }

    private async Task RunAsync(StallSchedule schedule, CancellationToken cancellationToken)
    {
        for (var i = 0; i < schedule.Count; i++)
        {
            await DelayUntilAsync(StartOf(schedule, i), cancellationToken);

            // Asynchronous continuations: otherwise releasing would run every waiting request on this thread, in turn.
            var release       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdRequested = UnixNs();
            Volatile.Write(ref _release, release);
            var held = UnixNs();

            await DelayUntilAsync(StartOf(schedule, i).AddMilliseconds(schedule.LengthMs), cancellationToken);

            var releaseRequested = UnixNs();
            Volatile.Write(ref _release, null);
            release.SetResult();
            _stalls.Add(new StallTimes(holdRequested, held, releaseRequested, UnixNs()));
        }
    }

    private async Task DelayUntilAsync(DateTimeOffset until, CancellationToken cancellationToken)
    {
        var delay = until - _time.GetUtcNow();
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, _time, cancellationToken);
        }
    }

    private long UnixNs() => (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100;

    private static DateTimeOffset StartOf(StallSchedule schedule, int index) =>
        DateTimeOffset.FromUnixTimeMilliseconds(schedule.ZeroUnixMs + schedule.FirstMs + index * schedule.PeriodMs);
}
