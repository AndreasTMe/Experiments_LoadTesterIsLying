namespace Service.Latency;

// Times every request except the admin endpoints. The timer starts when Kestrel hands the parsed request to the
// pipeline, so time a request spends waiting in the kernel or in Kestrel before that is not in the log. That gap is
// part of what the experiment measures.
internal sealed class LatencyMiddleware
{
    private static readonly PathString AdminPath = new("/admin");

    private readonly RequestDelegate _next;
    private readonly LatencyLog      _log;

    public LatencyMiddleware(RequestDelegate next, LatencyLog log)
    {
        _next = next;
        _log  = log;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(AdminPath))
        {
            await _next(context);
            return;
        }

        var startUnixNs    = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        var startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await _next(context);
        }
        finally
        {
            _log.Record(startUnixNs, Stopwatch.GetTimestamp() - startTimestamp);
        }
    }
}
