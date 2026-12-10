namespace Service.Latency;

// Every timed request's start and duration, kept in arrays allocated at startup so recording costs no allocation on the
// request path. Written to CSV only when asked, after the load has stopped.
internal sealed class LatencyLog
{
    private const string FileName = "server-latencies.csv";

    private readonly long[] _startUnixNs;
    private readonly long[] _durationTicks;
    private int             _next;
    private int             _dropped;

    public LatencyLog(ServiceOptions options)
    {
        _startUnixNs   = new long[options.LatencyCapacity];
        _durationTicks = new long[options.LatencyCapacity];
    }

    public void Record(long startUnixNs, long durationTicks)
    {
        var index = Interlocked.Increment(ref _next) - 1;
        if (index >= _startUnixNs.Length)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        _startUnixNs[index]   = startUnixNs;
        _durationTicks[index] = durationTicks;
    }

    public async Task<DumpResult> WriteCsvAsync(string directory, CancellationToken cancellationToken)
    {
        var rows = Math.Min(Volatile.Read(ref _next), _startUnixNs.Length);
        var path = Path.Combine(directory, FileName);
        Directory.CreateDirectory(directory);

        await using (var writer = new StreamWriter(path))
        {
            await writer.WriteLineAsync("start_unix_ns,duration_us");
            for (var i = 0; i < rows; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var durationUs = _durationTicks[i] * 1_000_000.0 / Stopwatch.Frequency;
                await writer.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"{_startUnixNs[i]},{durationUs:F1}"));
            }
        }

        return new DumpResult(path, rows, Volatile.Read(ref _dropped));
    }
}
