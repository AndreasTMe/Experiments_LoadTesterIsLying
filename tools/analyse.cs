// Analyses run directories written by scripts/run.cs: computes the same percentiles the same way from every raw source,
// the open-model expectation from the actual stalls, and a per-second timeline.
//
// Usage, from the repo root:
//   dotnet run tools/analyse.cs -- <run directory or a directory of runs>...
//
// Writes into each run directory:
//   summary.json           percentiles per source, the tool's own report against the recomputed values, requests sent,
//                          requests/s, the stalls and the expected open-model p99 and p99.9.
//   timeline.csv           second,sent,slowest_ms[,dropped] from the tool's own samples (k6 only: wrk and wrk2 have
//                          no per-request output).
//   service-timeline.csv   second,sent,slowest_ms from the service's log, for every tool.
//
// Percentiles are nearest rank everywhere: the smallest value with at least ceil(p × n) samples at or below it. Raw
// samples (k6's JSON, the service's CSV) and histograms (wrk's export, wrk2's printed spectrum) go through the same
// code.
// wrk2's spectrum only has rows at set percentiles, so a rank between two rows is estimated linearly between them.
// "second" is whole seconds since the measured part started, and requests are placed by when they started.

#:property PublishAot=false

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length == 0)
{
    throw new ArgumentException("Usage: dotnet run tools/analyse.cs -- <run directory or a directory of runs>...");
}

var runDirectories = args.SelectMany(FindRuns).Distinct().Order(StringComparer.Ordinal).ToList();
if (runDirectories.Count == 0)
{
    throw new ArgumentException("No run directories (with a config.json) found.");
}

foreach (var directory in runDirectories)
{
    Console.WriteLine(await AnalyseAsync(directory));
}

return 0;

static IEnumerable<string> FindRuns(string path) =>
    File.Exists(Path.Combine(path, "config.json"))
        ? [Path.GetFullPath(path)]
        : Directory.EnumerateFiles(path, "config.json", SearchOption.AllDirectories)
            .Select(static f => Path.GetDirectoryName(Path.GetFullPath(f))!);

static async Task<string> AnalyseAsync(string directory)
{
    var          config   = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "config.json")))!;
    var          settings = config["settings"]!;
    var          tool     = settings["tool"]!.GetValue<string>();
    var          outcome  = config["outcome"]!;
    var          startNs  = outcome["measuredStartUnixNs"]!.GetValue<long>();
    var          measured = MeasuredDurationNs(directory, config);
    var          endNs    = startNs + measured;
    var          seconds  = (int)Math.Ceiling(measured / 1e9);
    var          sources  = new JsonObject();
    var          requests = new JsonObject();
    var          reported = new JsonObject();
    Distribution toolTrace;

    if (tool.StartsWith("k6", StringComparison.Ordinal))
    {
        var k6 = await ReadK6Async(Path.Combine(directory, "k6-raw.json.gz"));
        toolTrace = Distribution.FromSamples(k6.Samples.Select(static s => s.LatencyMs));
        await WriteTimelineAsync(Path.Combine(directory, "timeline.csv"), k6.Samples, k6.DroppedNs, startNs, seconds);

        var summary = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "k6-summary.json")))!;
        var metrics = summary["metrics"]!;
        var trend   = metrics["http_req_duration{scenario:measured}"]!;
        reported = Compare(
            toolTrace,
            new Dictionary<string, double>
            {
                ["p50"]    = trend["med"]!.GetValue<double>(),
                ["p90"]    = trend["p(90)"]!.GetValue<double>(),
                ["p99"]    = trend["p(99)"]!.GetValue<double>(),
                ["p99.9"]  = trend["p(99.9)"]!.GetValue<double>(),
                ["p99.99"] = trend["p(99.99)"]!.GetValue<double>(),
                ["max"]    = trend["max"]!.GetValue<double>(),
            });
        requests["sent"]                = (long)k6.Samples.Count;
        requests["dropped"]             = k6.DroppedNs.Count;
        requests["droppedReportedByK6"] = metrics["dropped_iterations{scenario:measured}"]?["count"]?.GetValue<long>();
    }
    else if (tool == "wrk")
    {
        var stdout  = await File.ReadAllTextAsync(Path.Combine(directory, "wrk-stdout.txt"));
        var summary = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "wrk-summary.json")))!;
        toolTrace = await ReadWrkHistogramAsync(Path.Combine(directory, "wrk-histogram.csv"));
        reported  = Compare(toolTrace, ReadWrkReport(stdout));

        // The histogram holds more samples than requests: wrk's back-fill adds them.
        requests["sent"]           = summary["requests"]!.GetValue<long>();
        requests["histogramCount"] = toolTrace.Count;
        requests["errors"]         = summary["errors"]!.DeepClone();
    }
    else
    {
        var stdout  = await File.ReadAllTextAsync(Path.Combine(directory, "wrk2-stdout.txt"));
        var spectra = ReadWrk2Spectra(stdout);
        toolTrace = spectra[0];
        reported  = Compare(toolTrace, ReadWrk2Report(stdout));

        sources["toolUncorrected"] = Describe(spectra[1]);
        requests["sent"]           = toolTrace.Count;
    }

    sources["tool"] = Describe(toolTrace);

    var service = await ReadServiceAsync(Path.Combine(directory, "server-latencies.csv"), startNs, endNs);
    sources["service"] = Describe(Distribution.FromSamples(service.Select(static s => s.LatencyMs)));
    await WriteTimelineAsync(Path.Combine(directory, "service-timeline.csv"), service, null, startNs, seconds);

    requests["perSecond"]        = Round(requests["sent"]!.GetValue<long>() / (measured / 1e9));
    requests["service"]          = service.Count;
    requests["servicePerSecond"] = Round(service.Count / (measured / 1e9));

    var stalls   = await ReadStallsAsync(Path.Combine(directory, "stalls.csv"), startNs, endNs);
    var expected = ExpectedOpenModel(stalls, measured / 1e6);

    var result = new JsonObject
    {
        ["runId"]               = config["runId"]!.GetValue<string>(),
        ["tool"]                = tool,
        ["stall"]               = settings["stall"]!.GetValue<string>(),
        ["run"]                 = settings["run"]!.GetValue<int>(),
        ["measuredStartUnixNs"] = startNs,
        ["measuredDurationS"]   = Round(measured / 1e9),
        ["percentileMethod"] = "nearest rank: smallest value with at least ceil(p × n) samples at or below it; "
                               + "linear between rows of wrk2's printed spectrum",
        ["requests"] = requests,
        ["stalls"] = new JsonObject
        {
            ["count"]          = stalls.Count,
            ["frozenShareMin"] = Round(stalls.Sum(static s => s.FrozenMinMs) / (measured / 1e6), 5),
            ["frozenShareMax"] = Round(stalls.Sum(static s => s.FrozenMaxMs) / (measured / 1e6), 5),
            ["items"] = new JsonArray(
            [
                .. stalls.Select(s => (JsonNode)new JsonObject
                {
                    ["offsetS"]     = Round((s.PauseRequestedNs - startNs) / 1e9),
                    ["frozenMinMs"] = Round(s.FrozenMinMs),
                    ["frozenMaxMs"] = Round(s.FrozenMaxMs),
                }),
            ]),
        },
        ["expectedOpenModel"] = expected,
        ["sources"]           = sources,
        ["toolReported"]      = reported,
    };
    await File.WriteAllTextAsync(
        Path.Combine(directory, "summary.json"),
        result.ToJsonString(
            new JsonSerializerOptions
            {
                WriteIndented = true
            })
        + "\n");

    var worst = reported
        .Select(static r => Math.Abs(r.Value!["differencePercent"]!.GetValue<double>()))
        .DefaultIfEmpty();
    // A run without stalls has no expected open-model value.
    var expectedText = expected["p99"]?["mid"] is { } mid ? $"{mid} ms" : "none (no stalls)";
    return string.Create(
        CultureInfo.InvariantCulture,
        $"{config["runId"]}: tool p99 {toolTrace.Percentile(99):F2} ms, p99.9 {toolTrace.Percentile(99.9):F2} ms; "
        + $"service p99 {sources["service"]!["p99"]} ms; expected open p99 {expectedText}; "
        + $"{stalls.Count} stalls; largest difference from the tool's report {worst.Max():F2}%");
}

static long MeasuredDurationNs(string directory, JsonNode config)
{
    var settings = config["settings"]!;
    var tool     = settings["tool"]!.GetValue<string>();
    if (tool == "wrk")
    {
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "wrk-summary.json")))!;
        return summary["durationUs"]!.GetValue<long>() * 1_000;
    }

    if (tool == "wrk2")
    {
        // wrk2 runs for whole seconds that include its calibration, so the measured part is what's left after it. The
        // last -d is wrk2's duration; the first is docker run's detach flag.
        var command     = config["toolCommand"]!.AsArray().Select(static c => c!.GetValue<string>()).ToList();
        var totalS      = long.Parse(command[command.LastIndexOf("-d") + 1].TrimEnd('s'), CultureInfo.InvariantCulture);
        var calibration = config["outcome"]!["wrk2CalibrationMs"]!.GetValue<long>();
        return (totalS * 1_000 - calibration) * 1_000_000;
    }

    return settings["durationS"]!.GetValue<long>() * 1_000_000_000;
}

static async Task<K6Samples> ReadK6Async(string path)
{
    const string durationPrefix = """{"metric":"http_req_duration","type":"Point",""";
    const string droppedPrefix  = """{"metric":"dropped_iterations","type":"Point",""";
    const string measured       = "\"scenario\":\"measured\"";

    var             samples = new List<Sample>(capacity: 400_000);
    var             dropped = new List<long>();
    await using var file    = File.OpenRead(path);
    await using var gzip    = new GZipStream(file, CompressionMode.Decompress);
    using var       reader  = new StreamReader(gzip, Encoding.UTF8, bufferSize: 1 << 20);
    while (await reader.ReadLineAsync() is { } line)
    {
        var isDuration = line.StartsWith(durationPrefix, StringComparison.Ordinal);
        if (!(isDuration || line.StartsWith(droppedPrefix, StringComparison.Ordinal))
            || !line.Contains(measured, StringComparison.Ordinal))
        {
            continue;
        }

        using var document = JsonDocument.Parse(line);
        var       data     = document.RootElement.GetProperty("data");
        var       timeNs   = ParseRfc3339Ns(data.GetProperty("time").GetString()!);
        var       value    = data.GetProperty("value").GetDouble();
        if (isDuration)
        {
            // k6 stamps a request's samples with the time the response ended.
            samples.Add(new Sample(timeNs - (long)(value * 1_000_000), value));
        }
        else
        {
            for (var i = 0; i < (int)value; i++)
            {
                dropped.Add(timeNs);
            }
        }
    }

    return new K6Samples(samples, dropped);
}

static async Task<List<Sample>> ReadServiceAsync(string path, long startNs, long endNs)
{
    var       samples = new List<Sample>(capacity: 400_000);
    using var reader  = new StreamReader(path);
    await reader.ReadLineAsync();
    while (await reader.ReadLineAsync() is { } line)
    {
        var comma = line.IndexOf(',', StringComparison.Ordinal);
        var start = long.Parse(line.AsSpan(0, comma), CultureInfo.InvariantCulture);
        if (start >= startNs && start < endNs)
        {
            samples.Add(new Sample(start, double.Parse(line.AsSpan(comma + 1), CultureInfo.InvariantCulture) / 1_000));
        }
    }

    return samples;
}

static async Task<Distribution> ReadWrkHistogramAsync(string path)
{
    var values = new List<double>();
    var counts = new List<long>();
    var lines  = await File.ReadAllLinesAsync(path);
    foreach (var line in lines.Skip(1).Where(static l => l.Length > 0))
    {
        var parts = line.Split(',');
        values.Add(long.Parse(parts[0], CultureInfo.InvariantCulture) / 1_000.0);
        counts.Add(long.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    return Distribution.FromHistogram(values, counts);
}

static Dictionary<string, double> ReadWrkReport(string stdout)
{
    var report = new Dictionary<string, double>();
    foreach (Match match in Regex.Matches(
                 stdout,
                 @"^\s+(50|75|90|99)%\s+([\d.]+)(us|ms|s|m)\s*$",
                 RegexOptions.Multiline))
    {
        report[$"p{match.Groups[1].Value}"] = ToMs(match.Groups[2].Value, match.Groups[3].Value);
    }

    var latency = Regex.Match(stdout, @"^\s+Latency\s+\S+\s+\S+\s+([\d.]+)(us|ms|s|m)\s", RegexOptions.Multiline);
    report["max"] = ToMs(latency.Groups[1].Value, latency.Groups[2].Value);
    return report;
}

static Dictionary<string, double> ReadWrk2Report(string stdout)
{
    // Only the first block: the corrected ("Recorded Latency") one. The -U block after it is the uncorrected one.
    var start  = stdout.IndexOf("Latency Distribution", StringComparison.Ordinal);
    var end    = stdout.IndexOf("Detailed Percentile spectrum", start, StringComparison.Ordinal);
    var report = new Dictionary<string, double>();
    foreach (Match match in Regex.Matches(
                 stdout[start..end],
                 @"^\s*([\d.]+)%\s+([\d.]+)(us|ms|s|m)\s*$",
                 RegexOptions.Multiline))
    {
        var percentile = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var key        = percentile >= 100 ? "max" : $"p{percentile.ToString("0.###", CultureInfo.InvariantCulture)}";
        report[key] = ToMs(match.Groups[2].Value, match.Groups[3].Value);
    }

    return report;
}

static List<Distribution> ReadWrk2Spectra(string stdout)
{
    var spectra = new List<Distribution>();
    var lines   = stdout.Split('\n');
    for (var i = 0; i < lines.Length; i++)
    {
        if (!lines[i].Contains("Detailed Percentile spectrum", StringComparison.Ordinal))
        {
            continue;
        }

        var values = new List<double>();
        var totals = new List<long>();
        for (i += 2; i < lines.Length && !lines[i].StartsWith("#[", StringComparison.Ordinal); i++)
        {
            var parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4)
            {
                values.Add(double.Parse(parts[0], CultureInfo.InvariantCulture));
                totals.Add(long.Parse(parts[2], CultureInfo.InvariantCulture));
            }
        }

        spectra.Add(new Distribution([.. values], [.. totals], sampled: true));
    }

    if (spectra.Count != 2)
    {
        throw new InvalidOperationException(
            $"Expected wrk2's corrected and uncorrected spectra, found {spectra.Count}.");
    }

    return spectra;
}

static async Task<List<Stall>> ReadStallsAsync(string path, long startNs, long endNs)
{
    if (!File.Exists(path))
    {
        return [];
    }

    var stalls = new List<Stall>();
    foreach (var line in (await File.ReadAllLinesAsync(path)).Skip(1).Where(static l => l.Length > 0))
    {
        var times = line.Split(',').Select(static t => long.Parse(t, CultureInfo.InvariantCulture)).ToArray();
        if (times[0] >= startNs && times[0] < endNs)
        {
            stalls.Add(
                new Stall(
                    times[0],
                    FrozenMinMs: (times[2] - times[1]) / 1e6,
                    FrozenMaxMs: (times[3] - times[0]) / 1e6));
        }
    }

    return stalls;
}

static JsonObject ExpectedOpenModel(IReadOnlyList<Stall> stalls, double durationMs)
{
    // A request that arrives t ms into a stall of length L waits L - t, so arrivals spread evenly over the run give
    // P(latency > x) = sum(max(0, L - x)) / duration. Solved for x at 1 - p, from the shortest and the longest the
    // container can have been frozen. The baseline latency and the drain after the unpause aren't included.
    var result = new JsonObject
    {
        ["method"] = "P(latency > x) = sum over stalls of max(0, L - x) / measured duration; no baseline, no drain",
    };
    foreach (var (key, percentile) in new[]
             {
                 ("p99", 99.0), ("p99.9", 99.9)
             })
    {
        var low  = Solve(stalls.Select(static s => s.FrozenMinMs).ToList(), 1 - percentile / 100, durationMs);
        var high = Solve(stalls.Select(static s => s.FrozenMaxMs).ToList(), 1 - percentile / 100, durationMs);
        result[key] = low is null || high is null
            ? null
            : new JsonObject
            {
                ["low"]  = Round(low.Value),
                ["mid"]  = Round((low.Value + high.Value) / 2),
                ["high"] = Round(high.Value),
            };
    }

    return result;
}

static double? Solve(IReadOnlyList<double> lengths, double tail, double durationMs)
{
    if (lengths.Count == 0 || lengths.Sum() / durationMs < tail)
    {
        return null;
    }

    double low = 0, high = lengths.Max();
    for (var i = 0; i < 60; i++)
    {
        var middle = (low + high) / 2;
        if (lengths.Sum(l => Math.Max(0, l - middle)) / durationMs > tail)
        {
            low = middle;
        }
        else
        {
            high = middle;
        }
    }

    return (low + high) / 2;
}

static async Task WriteTimelineAsync(
    string path,
    IReadOnlyList<Sample> samples,
    IReadOnlyList<long>? droppedNs,
    long startNs,
    int seconds)
{
    var sent    = new long[seconds];
    var slowest = new double[seconds];
    var dropped = new long[seconds];
    foreach (var sample in samples)
    {
        var second = (int)Math.Floor((sample.StartNs - startNs) / 1e9);
        if (second >= 0 && second < seconds)
        {
            sent[second]++;
            slowest[second] = Math.Max(slowest[second], sample.LatencyMs);
        }
    }

    foreach (var time in droppedNs ?? [])
    {
        var second = (int)Math.Floor((time - startNs) / 1e9);
        if (second >= 0 && second < seconds)
        {
            dropped[second]++;
        }
    }

    var builder = new StringBuilder(
        droppedNs is null ? "second,sent,slowest_ms\n" : "second,sent,slowest_ms,dropped\n");
    for (var second = 0; second < seconds; second++)
    {
        // A second with no requests started in it has no slowest request, so the cell is left empty.
        var slowestText = sent[second] > 0 ? slowest[second].ToString("F3", CultureInfo.InvariantCulture) : "";
        builder.Append(CultureInfo.InvariantCulture, $"{second},{sent[second]},{slowestText}");
        if (droppedNs is not null)
        {
            builder.Append(CultureInfo.InvariantCulture, $",{dropped[second]}");
        }

        builder.Append('\n');
    }

    await File.WriteAllTextAsync(path, builder.ToString());
}

static JsonObject Compare(Distribution distribution, IReadOnlyDictionary<string, double> report)
{
    var comparison = new JsonObject();
    foreach (var (key, reportedMs) in report)
    {
        var recomputed = key == "max"
            ? distribution.Max
            : distribution.Percentile(double.Parse(key[1..], CultureInfo.InvariantCulture));
        comparison[key] = new JsonObject
        {
            ["reportedMs"]        = Round(reportedMs),
            ["recomputedMs"]      = Round(recomputed),
            ["differencePercent"] = Round((recomputed - reportedMs) / reportedMs * 100, 2),
        };
    }

    return comparison;
}

static JsonObject Describe(Distribution distribution)
{
    double[] spectrum = [50, 75, 90, 95, 97.5, 99, 99.5, 99.75, 99.9, 99.95, 99.975, 99.99];
    return new JsonObject
    {
        ["count"]  = distribution.Count,
        ["p50"]    = Round(distribution.Percentile(50)),
        ["p90"]    = Round(distribution.Percentile(90)),
        ["p99"]    = Round(distribution.Percentile(99)),
        ["p99.9"]  = Round(distribution.Percentile(99.9)),
        ["p99.99"] = Round(distribution.Percentile(99.99)),
        ["max"]    = Round(distribution.Max),
        ["spectrum"] = new JsonArray(
        [
            .. spectrum.Select(p => (JsonNode)new JsonObject
            {
                ["percentile"] = p,
                ["valueMs"]    = Round(distribution.Percentile(p)),
            }),
        ]),
    };
}

static long ParseRfc3339Ns(string text)
{
    // Go prints up to nine fractional digits, more than DateTimeOffset holds, so the fraction is parsed separately.
    var trimmed = text.TrimEnd('Z');
    var dot     = trimmed.IndexOf('.', StringComparison.Ordinal);
    var whole   = dot < 0 ? trimmed : trimmed[..dot];
    var seconds = DateTimeOffset.ParseExact(
            whole + "Z",
            "yyyy-MM-ddTHH:mm:ssZ",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal)
        .ToUnixTimeSeconds();
    var fraction = dot < 0 ? 0 : long.Parse(trimmed[(dot + 1)..].PadRight(9, '0')[..9], CultureInfo.InvariantCulture);
    return seconds * 1_000_000_000 + fraction;
}

static double ToMs(string value, string unit) =>
    double.Parse(value, CultureInfo.InvariantCulture)
    * unit switch
    {
        "us" => 0.001,
        "ms" => 1,
        "s"  => 1_000,
        "m"  => 60_000,
        _    => throw new FormatException($"Unknown time unit '{unit}'."),
    };

static double Round(double value, int digits = 3) => Math.Round(value, digits, MidpointRounding.AwayFromZero);

/// <summary>
/// One request: when it started (Unix ns) and how long it took.
/// </summary>
internal readonly record struct Sample(long StartNs, double LatencyMs);

/// <summary>
/// k6's measured requests and the times of its dropped iterations.
/// </summary>
internal sealed record K6Samples(List<Sample> Samples, List<long> DroppedNs);

/// <summary>
/// One stall from stalls.csv, with the shortest and longest time the container can have been frozen.
/// </summary>
internal sealed record Stall(long PauseRequestedNs, double FrozenMinMs, double FrozenMaxMs);

/// <summary>
/// Latencies as ascending values with the cumulative count at each, so raw samples and histograms share one
/// percentile rule.
/// </summary>
internal sealed class Distribution
{
    private readonly double[] _values;
    private readonly long[]   _cumulative;
    private readonly bool     _sampled;

    public long Count => _cumulative.Length == 0 ? 0 : _cumulative[^1];

    public double Max => _values[^1];

    /// <param name="values">Latencies in ms, ascending.</param>
    /// <param name="cumulative">How many samples are at or below each value.</param>
    /// <param name="sampled">
    /// True when the rows are points sampled from a longer histogram (wrk2's printed spectrum), so a rank between two
    /// rows is estimated linearly between them instead of taking the upper row.
    /// </param>
    public Distribution(double[] values, long[] cumulative, bool sampled = false)
    {
        _values     = values;
        _cumulative = cumulative;
        _sampled    = sampled;
    }

    /// <summary>
    /// The nearest-rank percentile: the smallest value with at least ceil(p / 100 × n) samples at or below it.
    /// </summary>
    public double Percentile(double percentile)
    {
        // Decimal, so ranks like 0.99 × 100,000 come out as exactly 99,000.
        var rank  = Math.Max(1, (long)Math.Ceiling((decimal)percentile / 100m * Count));
        var index = Array.BinarySearch(_cumulative, rank);
        if (index < 0)
        {
            index = ~index;
        }

        // A spectrum can repeat a total; the first row that reaches the rank is the one wanted.
        while (index > 0 && _cumulative[index - 1] >= rank)
        {
            index--;
        }

        if (_sampled && index > 0 && _cumulative[index] > rank)
        {
            var share = (double)(rank - _cumulative[index - 1]) / (_cumulative[index] - _cumulative[index - 1]);
            return _values[index - 1] + share * (_values[index] - _values[index - 1]);
        }

        return _values[index];
    }

    public static Distribution FromSamples(IEnumerable<double> latencies)
    {
        var values = latencies.ToArray();
        Array.Sort(values);
        var cumulative = new long[values.Length];
        for (var i = 0; i < cumulative.Length; i++)
        {
            cumulative[i] = i + 1;
        }

        return new Distribution(values, cumulative);
    }

    public static Distribution FromHistogram(IReadOnlyList<double> values, IReadOnlyList<long> counts)
    {
        var cumulative = new long[counts.Count];
        var total      = 0L;
        for (var i = 0; i < counts.Count; i++)
        {
            total         += counts[i];
            cumulative[i] =  total;
        }

        return new Distribution([.. values], cumulative);
    }
}