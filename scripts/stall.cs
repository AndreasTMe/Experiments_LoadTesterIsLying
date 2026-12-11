// Freezes a container with the Docker Engine API's pause and unpause, for a set length at a set period, and writes
// each stall's timestamps to a CSV file.
//
// Usage:
//   dotnet run scripts/stall.cs -- --container <name> --out <stalls.csv>
//                                  [--length-ms 1000] [--period-ms 30000] [--first-ms 15000] [--count <n>]
//                                  [--zero-unix-ms <ms>] [--pipe dockerDesktopLinuxEngine]
//
// The first stall starts --first-ms after time zero, the next ones every --period-ms after that. Time zero is
// --zero-unix-ms (Unix ms, host clock) if it's given, so a runner can line the stalls up with a load test however long
// this script takes to start; otherwise it's when the script starts. Without --count it stalls until Ctrl+C. A
// container that is paused when the script stops is always unpaused first.
//
// It talks to the Engine API over Docker Desktop's named pipe instead of running the docker CLI, because each CLI
// call takes about 160 ms and the freeze happens somewhere inside it. The CSV has one row per stall, in Unix ns from
// the host clock:
//   pause_requested, pause_done, unpause_requested, unpause_done
// The container is certainly frozen from pause_done to unpause_requested, and certainly running before
// pause_requested and after unpause_done.

using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

var arguments = ParseArguments(args);
var container = Required(arguments, "container");
var outPath   = Required(arguments, "out");
var lengthMs  = Number(arguments, "length-ms", 1_000);
var periodMs  = Number(arguments, "period-ms", 30_000);
var firstMs   = Number(arguments, "first-ms", 15_000);
var count     = Number(arguments, "count", long.MaxValue);
var zeroUnix  = arguments.TryGetValue("zero-unix-ms", out var zero)
    ? long.Parse(zero, CultureInfo.InvariantCulture)
    : (long?)null;
var pipeName  = arguments.GetValueOrDefault("pipe", "dockerDesktopLinuxEngine");

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

using var docker = new HttpClient(
    new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            return pipe;
        },
    });
docker.BaseAddress = new Uri("http://localhost/");

// One call before the first stall opens the pipe connection, so the first pause doesn't pay for it.
(await docker.GetAsync("_ping", cancellation.Token)).EnsureSuccessStatusCode();

var directory = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
Directory.CreateDirectory(directory);
await using var writer = new StreamWriter(outPath, append: false);
await writer.WriteLineAsync("pause_requested,pause_done,unpause_requested,unpause_done");
await writer.FlushAsync();

// Time zero as a Stopwatch timestamp. Converted once, so the wait itself runs on the monotonic clock.
var start  = zeroUnix is { } zeroMs
    ? Stopwatch.GetTimestamp() + (zeroMs * 1_000_000 - UnixNow()) * Stopwatch.Frequency / 1_000_000_000
    : Stopwatch.GetTimestamp();
var paused = false;
try
{
    for (long stall = 0; stall < count; stall++)
    {
        await WaitUntilAsync(start, firstMs + stall * periodMs, cancellation.Token);

        var pauseRequestedTimestamp = Stopwatch.GetTimestamp();
        var pauseRequested          = UnixNow();
        await PostAsync($"containers/{container}/pause", CancellationToken.None);
        paused = true;
        var pauseDone = UnixNow();

        // Timed from the pause request, so the frozen time is the length when pause and unpause take equally long.
        await WaitUntilAsync(pauseRequestedTimestamp, lengthMs, cancellation.Token);

        var unpauseRequested = UnixNow();
        await PostAsync($"containers/{container}/unpause", CancellationToken.None);
        paused = false;
        var unpauseDone = UnixNow();

        await writer.WriteLineAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{pauseRequested},{pauseDone},{unpauseRequested},{unpauseDone}"));
        await writer.FlushAsync();
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"stall {stall + 1}: pause call {(pauseDone - pauseRequested) / 1e6:F1} ms, "
                + $"frozen {(unpauseRequested - pauseDone) / 1e6:F1}–{(unpauseDone - pauseRequested) / 1e6:F1} ms, "
                + $"unpause call {(unpauseDone - unpauseRequested) / 1e6:F1} ms"));
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.WriteLine("Stopped.");
}
finally
{
    if (paused)
    {
        await PostAsync($"containers/{container}/unpause", CancellationToken.None);
        Console.WriteLine("Unpaused the container on the way out.");
    }
}

return 0;

async Task PostAsync(string path, CancellationToken cancellationToken)
{
    using var response = await docker.PostAsync(path, content: null, cancellationToken);
    if (!response.IsSuccessStatusCode)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new InvalidOperationException($"POST /{path} returned {(int)response.StatusCode}: {body}");
    }
}

// Sleeps until about 15 ms before the target, then spins, because Task.Delay on Windows wakes up to 15 ms late.
static async Task WaitUntilAsync(long fromTimestamp, long afterMs, CancellationToken cancellationToken)
{
    var target = fromTimestamp + afterMs * Stopwatch.Frequency / 1_000;
    var sleep  = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), target) - TimeSpan.FromMilliseconds(15);
    if (sleep > TimeSpan.Zero)
    {
        await Task.Delay(sleep, cancellationToken);
    }

    while (Stopwatch.GetTimestamp() < target)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Thread.SpinWait(100);
    }
}

static long UnixNow() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100;

static Dictionary<string, string> ParseArguments(IReadOnlyList<string> args)
{
    var parsed = new Dictionary<string, string>();
    for (var i = 0; i < args.Count; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Count)
        {
            throw new ArgumentException($"Expected --name value pairs, got '{args[i]}'.");
        }

        parsed[args[i][2..]] = args[++i];
    }

    return parsed;
}

static string Required(IReadOnlyDictionary<string, string> arguments, string name) =>
    arguments.TryGetValue(name, out var value) ? value : throw new ArgumentException($"--{name} is required.");

static long Number(IReadOnlyDictionary<string, string> arguments, string name, long fallback) =>
    arguments.TryGetValue(name, out var value) ? long.Parse(value, CultureInfo.InvariantCulture) : fallback;