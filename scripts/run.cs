// Runs one measured run: starts the service, runs one load tool against it (with the stall injector if asked), dumps
// the service's latency log and collects everything into results/<tool>-<stall>-<run>-<timestamp>/.
//
// Usage, from the repo root:
//   dotnet run scripts/run.cs -- --tool <k6-closed|k6-open|k6-open-short|wrk|wrk2> --stall <none|pause|lock> --run <n>
//                                [--duration-s 300] [--warmup-s 10] [--rate 1000]
//                                [--stall-length-ms 1000] [--stall-period-ms 30000] [--stall-first-ms 15000]
//                                [--service-cpus 4-7] [--tool-cpus 8-11] [--results results]
//
// Stalls: pause freezes the service's container with scripts/stall.cs; lock makes the service's own requests wait, while
// the process keeps running. Lock runs use their own image, so the one the other runs were measured with stays as it is.
//
// The images must exist: load-tester-lying-service, -service-lock, -wrk and -wrk2 are built as in docker/images.md, and
// the pulled images are pinned below. Each run gets a fresh service container, so every run starts cold and warms up the
// same way.
//
// When the measured part starts:
//   k6     starts paused; the runner resumes it over k6's REST API, and the measured scenario starts --warmup-s later.
//   wrk    a separate warm-up run of --warmup-s first; the measured run starts with its container.
//   wrk2   its calibration (10 s + 5 ms per connection per thread) is the warm-up; it's left out of wrk2's results.
// The first stall is --stall-first-ms after that moment, then every --stall-period-ms, for as many
// stalls as end inside --duration-s.

#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const string k6Image =
    "grafana/k6:2.4.0@sha256:d41bb79cd8de5a7ad619b53570e3712633e8bff0937010a5c6c57a4747e7a276";
const string curlImage =
    "curlimages/curl:8.24.0@sha256:7e4453d5b75226300a567e6b7b865d8c0da503d1550bbf5cd57849d69c8d9d4c";
const string pauseServiceImage = "load-tester-lying-service";
const string lockServiceImage  = "load-tester-lying-service-lock";
const string wrkImage          = "load-tester-lying-wrk";
const string wrk2Image         = "load-tester-lying-wrk2";
const string network           = "lt-net";
const string serviceName       = "lt-service";
const string toolName          = "lt-tool";
const string target            = "http://service:8080/work";
const int    k6ApiPort         = 6565;

var time      = TimeProvider.System;
var arguments = ParseArguments(args);
var settings = new RunSettings(
    Tool: Required(arguments, "tool"),
    Stall: Required(arguments, "stall"),
    Run: (int)Number(arguments, "run", 0),
    DurationS: (int)Number(arguments, "duration-s", 300),
    WarmupS: (int)Number(arguments, "warmup-s", 10),
    Rate: (int)Number(arguments, "rate", 1_000),
    StallLengthMs: Number(arguments, "stall-length-ms", 1_000),
    StallPeriodMs: Number(arguments, "stall-period-ms", 30_000),
    StallFirstMs: Number(arguments, "stall-first-ms", 15_000),
    ServiceCpus: arguments.GetValueOrDefault("service-cpus", "4-7"),
    ToolCpus: arguments.GetValueOrDefault("tool-cpus", "8-11"));
var resultsRoot = arguments.GetValueOrDefault("results", "results");

if (settings.Run < 1)
{
    throw new ArgumentException("--run must be 1 or more.");
}

if (settings.Stall is not ("none" or "pause" or "lock"))
{
    throw new ArgumentException($"--stall must be none, pause or lock, got '{settings.Stall}'.");
}

var tool = settings.Tool switch
{
    "k6-closed"     => new ToolSettings("k6", "closed.js", Vus: 50, ThinkMs: 50, Threads: 0, Connections: 0),
    "k6-open"       => new ToolSettings("k6", "open.js", Vus: 1_500, ThinkMs: 0, Threads: 0, Connections: 0),
    "k6-open-short" => new ToolSettings("k6", "open-short.js", Vus: 100, ThinkMs: 0, Threads: 0, Connections: 0),
    "wrk"           => new ToolSettings("wrk", Script: "", Vus: 0, ThinkMs: 0, Threads: 1, Connections: 1),
    "wrk2"          => new ToolSettings("wrk2", Script: "", Vus: 0, ThinkMs: 0, Threads: 4, Connections: 50),
    _               => throw new ArgumentException($"Unknown --tool '{settings.Tool}'."),
};

if (!File.Exists("global.json") || !Directory.Exists(Path.Combine("scripts", "k6")))
{
    throw new InvalidOperationException("Run this from the repo root.");
}

var startedAt = time.GetUtcNow();
var runId     = $"{settings.Tool}-{settings.Stall}-{settings.Run}-{startedAt:yyyyMMdd-HHmmss}";
var runDir    = Path.GetFullPath(Path.Combine(resultsRoot, runId));
Directory.CreateDirectory(runDir);
Console.WriteLine($"Run {runId}");

var toolImage = tool.Kind switch
{
    "k6"  => k6Image,
    "wrk" => wrkImage,
    _     => wrk2Image,
};
var serviceImage = settings.Stall == "lock" ? lockServiceImage : pauseServiceImage;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
var cancellationToken = cancellation.Token;

var config = new JsonObject
{
    ["runId"]       = runId,
    ["startedAt"]   = startedAt.ToString("O", CultureInfo.InvariantCulture),
    ["settings"]    = JsonSerializer.SerializeToNode(settings, JsonOptions.Default),
    ["tool"]        = JsonSerializer.SerializeToNode(tool, JsonOptions.Default),
    ["target"]      = target,
    ["environment"] = await CollectEnvironmentAsync(cancellationToken),
    ["images"] = new JsonObject
    {
        ["service"] = await InspectImageAsync(serviceImage, cancellationToken),
        ["tool"]    = await InspectImageAsync(toolImage, cancellationToken),
        ["curl"]    = await InspectImageAsync(curlImage, cancellationToken),
    },
    ["toolVersion"] = tool.Kind == "k6"
        ? (await DockerAsync(["run", "--rm", k6Image, "version"], cancellationToken)).Output.Trim()
        // wrk and wrk2 print the version with -v but exit with 1, so the exit code is ignored here.
        : FirstLine((await DockerAsync(["run", "--rm", toolImage, "-v"], cancellationToken, allowFailure: true)).Output)
};
await WriteConfigAsync();

var stallCount = settings.Stall == "none"
    ? 0
    : (int)((settings.DurationS * 1_000L - settings.StallFirstMs - settings.StallLengthMs) / settings.StallPeriodMs)
      + 1;
var outcome  = new JsonObject();
var injector = (Process?)null;

try
{
    await RemoveContainersAsync();
    var nw = await DockerAsync(["network", "inspect", network], cancellationToken, allowFailure: true);
    if (nw.ExitCode != 0)
    {
        await DockerAsync(["network", "create", network], cancellationToken);
    }

    if (settings.Stall == "pause")
    {
        // Built now, so `dotnet run` later starts in about a second instead of compiling first.
        await RunAsync("dotnet", ["build", Path.Combine("scripts", "stall.cs")], cancellationToken);
    }

    await StartServiceAsync();

    var measuredStart = tool.Kind switch
    {
        "k6"  => await StartK6Async(),
        "wrk" => await StartWrkAsync(),
        _     => await StartWrk2Async(),
    };
    outcome["measuredStartUnixNs"] = measuredStart.Ns;
    outcome["measuredStartSource"] = measuredStart.Source;
    Console.WriteLine($"Measured part starts at {FormatUnixNs(measuredStart.Ns)} ({measuredStart.Source}).");

    if (settings.Stall == "pause")
    {
        injector                 = StartInjector(measuredStart.Ns / 1_000_000);
        outcome["stallsPlanned"] = stallCount;
    }
    else if (settings.Stall == "lock")
    {
        await ScheduleLockStallsAsync(measuredStart.Ns / 1_000_000);
        outcome["stallsPlanned"] = stallCount;
    }

    var toolExit = await WaitForToolAsync();
    outcome["toolExitCode"] = toolExit;

    if (injector is not null)
    {
        await StopInjectorAsync(injector);
    }

    var dump = await DockerAsync(
        ["run", "--rm", "--network", network, curlImage, "-s", "-X", "POST", "http://service:8080/admin/dump"],
        cancellationToken);
    outcome["serviceDump"] = JsonNode.Parse(dump.Output);
    await SaveLogsAsync(serviceName, "service");

    outcome["files"] = new JsonArray(
    [
        .. Directory.GetFiles(runDir)
            .Select(static f => Path.GetFileName(f))
            .Where(static f => f != "config.json")
            .Order(StringComparer.Ordinal)
            .Select(static f => (JsonNode?)JsonValue.Create(f)),
    ]);
    Console.WriteLine($"Tool exited with {toolExit}; service logged {dump.Output.Trim()}");
}
finally
{
    // Whatever happened, leave no paused or running containers behind.
    await DockerAsync(["unpause", serviceName], CancellationToken.None, allowFailure: true);
    await RemoveContainersAsync();
    outcome["endedAt"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
    config["outcome"]  = outcome;
    await WriteConfigAsync();
    Console.WriteLine($"Results in {runDir}");
}

return 0;

async Task StartServiceAsync()
{
    await DockerAsync(
        [
            "run", "-d", "--name", serviceName, "--network", network, "--network-alias", "service",
            "--cpuset-cpus", settings.ServiceCpus, "-v", $"{runDir}:/results",
            .. ServiceEnvironment(settings.Stall), serviceImage,
        ],
        cancellationToken);

    var deadline = time.GetUtcNow().AddSeconds(30);
    while (time.GetUtcNow() < deadline)
    {
        var logs = await DockerAsync(["logs", serviceName], cancellationToken);
        if (logs.Output.Contains("Application started", StringComparison.Ordinal))
        {
            return;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(200), time, cancellationToken);
    }

    throw new TimeoutException("The service didn't start within 30 s.");
}

async Task<MeasuredStart> StartK6Async()
{
    List<string> command =
    [
        "run", "-d", "--name", toolName, "--network", network, "--cpuset-cpus", settings.ToolCpus,
        "-p", $"127.0.0.1:{k6ApiPort}:{k6ApiPort}",
        "-v", $"{Path.GetFullPath(Path.Combine("scripts", "k6"))}:/scripts:ro", "-v", $"{runDir}:/out",
        k6Image, "run", "--paused", "--address", $"0.0.0.0:{k6ApiPort}", "--no-usage-report", "--quiet",
        "-e", $"TARGET={target}", "-e", $"DURATION={settings.DurationS}s", "-e", $"WARMUP={settings.WarmupS}s",
        "-e", $"RATE={settings.Rate}", "-e", $"VUS={tool.Vus}",
    ];
    if (tool.ThinkMs > 0)
    {
        command.AddRange(["-e", $"THINK_MS={tool.ThinkMs}"]);
    }

    command.AddRange(
    [
        "--out", "json=/out/k6-raw.json.gz", "--summary-export", "/out/k6-summary.json", $"/scripts/{tool.Script}",
    ]);
    config["toolCommand"] = new JsonArray([.. command.Select(static c => (JsonNode?)JsonValue.Create(c))]);
    await DockerAsync(command, cancellationToken);

    // k6 answers on its REST API once it has initialised every VU; it waits there, paused, until resumed.
    using var api = new HttpClient();
    api.BaseAddress = new Uri($"http://127.0.0.1:{k6ApiPort}/");

    var deadline = time.GetUtcNow().AddSeconds(60);
    while (true)
    {
        try
        {
            var status     = await api.GetFromJsonAsync<JsonNode>("v1/status", cancellationToken);
            var attributes = status?["data"]?["attributes"];
            if (attributes?["paused"]?.GetValue<bool>() == true
                && attributes["vus-max"]?.GetValue<int>() >= tool.Vus)
            {
                break;
            }
        }
        catch (HttpRequestException) when (time.GetUtcNow() < deadline)
        {
            // Not listening yet.
        }

        if (time.GetUtcNow() >= deadline)
        {
            throw new TimeoutException("k6 didn't become ready within 60 s.");
        }

        await Task.Delay(TimeSpan.FromMilliseconds(100), time, cancellationToken);
    }

    var before = UnixNs();
    using var resume = await api.PatchAsJsonAsync(
        "v1/status",
        new
        {
            data = new
            {
                type = "status",
                id   = "default",
                attributes = new
                {
                    paused = false
                }
            }
        },
        cancellationToken);
    resume.EnsureSuccessStatusCode();
    var after = UnixNs();
    outcome["k6ResumeCallMs"] = (after - before) / 1e6;

    return new MeasuredStart((before + after) / 2 + settings.WarmupS * 1_000_000_000L, "k6 resume + warm-up");
}

async Task<MeasuredStart> StartWrkAsync()
{
    var connection = new[]
    {
        "-t",
        tool.Threads.ToString(CultureInfo.InvariantCulture),
        "-c",
        tool.Connections.ToString(CultureInfo.InvariantCulture),
    };

    // A separate run warms the service up; wrk's own report then covers only the measured run.
    var warmup = await DockerAsync(
        [
            "run", "--rm", "--network", network, "--cpuset-cpus", settings.ToolCpus, wrkImage, .. connection,
            "-d", $"{settings.WarmupS}s", target,
        ],
        cancellationToken);
    await File.WriteAllTextAsync(Path.Combine(runDir, "wrk-warmup.txt"), warmup.Output, cancellationToken);

    // The Lua script writes the whole histogram to the run directory, because --latency prints only four percentiles.
    List<string> command =
    [
        "run", "-d", "--name", toolName, "--network", network, "--cpuset-cpus", settings.ToolCpus,
        "-v", $"{Path.GetFullPath(Path.Combine("scripts", "wrk"))}:/scripts:ro", "-v", $"{runDir}:/out", wrkImage,
        .. connection, "-d", $"{settings.DurationS}s", "--latency", "-s", "/scripts/histogram.lua", target,
    ];
    config["toolCommand"] = new JsonArray([.. command.Select(static c => (JsonNode?)JsonValue.Create(c))]);
    await DockerAsync(command, cancellationToken);
    return new MeasuredStart(await ContainerStartedAtAsync(toolName), "wrk container start");
}

async Task<MeasuredStart> StartWrk2Async()
{
    // wrk2 calibrates each thread for 10 s + 5 ms per connection, then resets its histograms.
    var connectionsPerThread = (tool.Connections + tool.Threads - 1) / tool.Threads;
    var calibrationMs        = 10_000 + 5L * connectionsPerThread;
    var totalS               = settings.DurationS + (int)Math.Ceiling(calibrationMs / 1_000.0);

    List<string> command =
    [
        "run", "-d", "--name", toolName, "--network", network, "--cpuset-cpus", settings.ToolCpus, wrk2Image,
        "-t", tool.Threads.ToString(CultureInfo.InvariantCulture),
        "-c", tool.Connections.ToString(CultureInfo.InvariantCulture),
        "-R", settings.Rate.ToString(CultureInfo.InvariantCulture),
        "-d", $"{totalS}s", "--latency", "-U", target,
    ];
    config["toolCommand"]        = new JsonArray([.. command.Select(static c => (JsonNode?)JsonValue.Create(c))]);
    outcome["wrk2CalibrationMs"] = calibrationMs;
    await DockerAsync(command, cancellationToken);
    return new MeasuredStart(
        await ContainerStartedAtAsync(toolName) + calibrationMs * 1_000_000,
        "wrk2 container start + calibration");
}

async Task ScheduleLockStallsAsync(long zeroUnixMs)
{
    var query = string.Create(
                    CultureInfo.InvariantCulture,
                    $"zeroUnixMs={zeroUnixMs}&firstMs={settings.StallFirstMs}&periodMs={settings.StallPeriodMs}")
                + string.Create(CultureInfo.InvariantCulture, $"&lengthMs={settings.StallLengthMs}&count={stallCount}");
    // -f: curl fails if the service refuses the schedule, for example because its first stall is already in the past.
    await DockerAsync(
        [
            "run", "--rm", "--network", network, curlImage, "-sf", "-X", "POST",
            $"http://service:8080/admin/stalls?{query}",
        ],
        cancellationToken);
}

Process StartInjector(long zeroUnixMs)
{
    var info = new ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        RedirectStandardError  = true,
    };
    foreach (var argument in new[]
             {
                 "run",
                 Path.Combine("scripts", "stall.cs"),
                 "--",
                 "--container",
                 serviceName,
                 "--out",
                 Path.Combine(runDir, "stalls.csv"),
                 "--length-ms",
                 settings.StallLengthMs.ToString(CultureInfo.InvariantCulture),
                 "--period-ms",
                 settings.StallPeriodMs.ToString(CultureInfo.InvariantCulture),
                 "--first-ms",
                 settings.StallFirstMs.ToString(CultureInfo.InvariantCulture),
                 "--count",
                 stallCount.ToString(CultureInfo.InvariantCulture),
                 "--zero-unix-ms",
                 zeroUnixMs.ToString(CultureInfo.InvariantCulture),
             })
    {
        info.ArgumentList.Add(argument);
    }

    return Process.Start(info) ?? throw new InvalidOperationException("The stall injector didn't start.");
}

async Task StopInjectorAsync(Process process)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(60));
    var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
    var error  = process.StandardError.ReadToEndAsync(timeout.Token);
    try
    {
        await process.WaitForExitAsync(timeout.Token);
        outcome["injectorExitCode"] = process.ExitCode;
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        // Killing it skips its own unpause; the finally block above unpauses the service instead.
        process.Kill(entireProcessTree: true);
        outcome["injectorExitCode"] = "killed after the tool finished";
    }

    await File.WriteAllTextAsync(
        Path.Combine(runDir, "stall-stdout.txt"),
        await output + await error,
        CancellationToken.None);
}

async Task<int> WaitForToolAsync()
{
    var wait = await DockerAsync(["wait", toolName], cancellationToken);
    await SaveLogsAsync(toolName, tool.Kind);
    return int.Parse(wait.Output.Trim(), CultureInfo.InvariantCulture);
}

async Task SaveLogsAsync(string container, string prefix)
{
    var logs = await DockerAsync(["logs", container], cancellationToken);
    await File.WriteAllTextAsync(Path.Combine(runDir, $"{prefix}-stdout.txt"), logs.Output, cancellationToken);
    if (logs.Error.Length > 0)
    {
        await File.WriteAllTextAsync(Path.Combine(runDir, $"{prefix}-stderr.txt"), logs.Error, cancellationToken);
    }
}

async Task<long> ContainerStartedAtAsync(string container)
{
    var startedAtText = (await DockerAsync(
        ["inspect", "--format", "{{.State.StartedAt}}", container],
        cancellationToken)).Output.Trim();

    // Docker prints nanoseconds, which DateTimeOffset can't hold; the fraction is added separately.
    var dot      = startedAtText.IndexOf('.', StringComparison.Ordinal);
    var seconds  = DateTimeOffset.Parse(startedAtText[..dot] + "Z", CultureInfo.InvariantCulture).ToUnixTimeSeconds();
    var fraction = startedAtText[(dot + 1)..].TrimEnd('Z').PadRight(9, '0')[..9];
    return seconds * 1_000_000_000L + long.Parse(fraction, CultureInfo.InvariantCulture);
}

static async Task RemoveContainersAsync() =>
    await DockerAsync(["rm", "-f", serviceName, toolName], CancellationToken.None, allowFailure: true);

static async Task<JsonNode> CollectEnvironmentAsync(CancellationToken ct)
{
    var version = JsonNode.Parse((await DockerAsync(["version", "--format", "json"], ct)).Output);
    var info    = JsonNode.Parse((await DockerAsync(["info", "--format", "json"], ct)).Output);
    var wsl     = await RunAsync("wsl.exe", ["--version"], ct, allowFailure: true, Encoding.Unicode);
    var commit  = await RunAsync("git", ["rev-parse", "HEAD"], ct, allowFailure: true);
    // Earlier runs' result directories aren't code, so they don't make the tree count as dirty.
    var dirty   = await RunAsync("git", ["status", "--porcelain", "--", ".", ":!results"], ct, allowFailure: true);

    return new JsonObject
    {
        // No machine name: config.json is committed. Windows' full build number is in the wsl lines.
        ["dockerDesktop"] = version?["Server"]?["Platform"]?["Name"]?.GetValue<string>(),
        ["dockerEngine"]  = version?["Server"]?["Version"]?.GetValue<string>(),
        ["dockerApi"]     = version?["Server"]?["ApiVersion"]?.GetValue<string>(),
        ["kernel"]        = info?["KernelVersion"]?.GetValue<string>(),
        ["vmCpus"]        = info?["NCPU"]?.GetValue<int>(),
        ["vmMemoryBytes"] = info?["MemTotal"]?.GetValue<long>(),
        ["wsl"] = new JsonArray(
        [
            .. wsl.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(static l => (JsonNode?)JsonValue.Create(l)),
        ]),
        ["gitCommit"]    = commit.Output.Trim(),
        ["gitDirty"]     = dirty.Output.Trim().Length > 0,
        ["dotnetRunner"] = Environment.Version.ToString(),
    };
}

static async Task<JsonNode> InspectImageAsync(string image, CancellationToken ct)
{
    var inspect = await DockerAsync(
        ["image", "inspect", image, "--format", "{{json .}}"],
        ct,
        allowFailure: true);
    if (inspect.ExitCode != 0)
    {
        throw new InvalidOperationException($"Image {image} isn't there; build or pull it as in docker/images.md.");
    }

    var node = JsonNode.Parse(inspect.Output);
    return new JsonObject
    {
        ["reference"]   = image,
        ["id"]          = node?["Id"]?.GetValue<string>(),
        ["repoDigests"] = node?["RepoDigests"]?.DeepClone(),
        ["created"]     = node?["Created"]?.GetValue<string>(),
    };
}

async Task WriteConfigAsync() =>
    await File.WriteAllTextAsync(
        Path.Combine(runDir, "config.json"),
        config.ToJsonString(JsonOptions.Default),
        CancellationToken.None);

long UnixNs() => (time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100;

static Task<CommandResult> DockerAsync(
    IReadOnlyList<string> dockerArguments,
    CancellationToken cancellationToken,
    bool allowFailure = false) =>
    RunAsync("docker", dockerArguments, cancellationToken, allowFailure);

static async Task<CommandResult> RunAsync(
    string fileName,
    IReadOnlyList<string> processArguments,
    CancellationToken cancellationToken,
    bool allowFailure = false,
    Encoding? outputEncoding = null)
{
    var info = new ProcessStartInfo(fileName)
    {
        RedirectStandardOutput = true,
        RedirectStandardError  = true,
        StandardOutputEncoding = outputEncoding,
    };
    foreach (var argument in processArguments)
    {
        info.ArgumentList.Add(argument);
    }

    using var process = Process.Start(info) ?? throw new InvalidOperationException($"{fileName} didn't start.");
    var       output  = process.StandardOutput.ReadToEndAsync(cancellationToken);
    var       error   = process.StandardError.ReadToEndAsync(cancellationToken);
    await process.WaitForExitAsync(cancellationToken);
    var result = new CommandResult(process.ExitCode, (await output).Replace("\0", ""), await error);

    if (result.ExitCode != 0 && !allowFailure)
    {
        throw new InvalidOperationException(
            $"{fileName} {string.Join(' ', processArguments)} exited with {result.ExitCode}: {result.Error.Trim()}");
    }

    return result;
}

static string[] ServiceEnvironment(string stall) => stall == "lock" ? ["-e", "Service__StallMode=lock"] : [];

static string FirstLine(string text) =>
    text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

static string FormatUnixNs(long unixNs) =>
    DateTimeOffset.FromUnixTimeMilliseconds(unixNs / 1_000_000).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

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

/// <summary>
/// The run's settings, as given on the command line or defaulted; written to config.json.
/// </summary>
file sealed record RunSettings(
    string Tool,
    string Stall,
    int Run,
    int DurationS,
    int WarmupS,
    int Rate,
    long StallLengthMs,
    long StallPeriodMs,
    long StallFirstMs,
    string ServiceCpus,
    string ToolCpus);

/// <summary>
/// The settings of one load tool. Fields a tool doesn't use are 0 or empty.
/// </summary>
file sealed record ToolSettings(string Kind, string Script, int Vus, int ThinkMs, int Threads, int Connections);

/// <summary>
/// When the measured part of the run starts, in Unix ns, and how that was worked out.
/// </summary>
file sealed record MeasuredStart(long Ns, string Source);

/// <summary>
/// A finished command's exit code and output.
/// </summary>
file sealed record CommandResult(int ExitCode, string Output, string Error);

/// <summary>
/// JSON settings for config.json: camelCase and indented.
/// </summary>
file static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}