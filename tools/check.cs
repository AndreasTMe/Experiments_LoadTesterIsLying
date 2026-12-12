// Checks analysed run directories: every file there, every process exited cleanly, the planned stalls happened, and
// the request rate is where it should be. Prints one line per run and exits with 1 if any run fails.
//
// Usage, from the repo root, after tools/analyse.cs has run on the same directories:
//   dotnet run tools/check.cs -- <run directory or a directory of runs>...
//
// Expected rates, each within 5%:
//   k6-open, wrk2     1,000 requests/s, the rate they're set to.
//   k6-open-short     1,000/s counting sent and dropped together; the drops are what this tool is for.
//   k6-closed         969/s without a stall and 937/s with one: its think time keeps it under 1,000/s.
//   wrk               no target: it runs as fast as 1 connection allows (about 1,700/s), so only its errors count.

#:property PublishAot=false

using System.Globalization;
using System.Text.Json.Nodes;

const double tolerance = 0.05;

if (args.Length == 0)
{
    throw new ArgumentException("Usage: dotnet run tools/check.cs -- <run directory or a directory of runs>...");
}

var runDirectories = args
    .SelectMany(static path => File.Exists(Path.Combine(path, "config.json"))
        ? [Path.GetFullPath(path)]
        : Directory.EnumerateFiles(path, "config.json", SearchOption.AllDirectories)
            .Select(static f => Path.GetDirectoryName(Path.GetFullPath(f))!))
    .Distinct()
    .Order(StringComparer.Ordinal)
    .ToList();

var failed = 0;
foreach (var directory in runDirectories)
{
    var (summaryLine, problems, warnings) = Check(directory, tolerance);
    Console.WriteLine(problems.Count == 0 ? $"OK    {summaryLine}" : $"FAIL  {summaryLine}");
    foreach (var problem in problems)
    {
        Console.WriteLine($"        - {problem}");
    }

    foreach (var warning in warnings)
    {
        Console.WriteLine($"        warning: {warning}");
    }

    failed += problems.Count == 0 ? 0 : 1;
}

Console.WriteLine($"{runDirectories.Count - failed} of {runDirectories.Count} runs passed.");
return failed == 0 ? 0 : 1;

static (string SummaryLine, List<string> Problems, List<string> Warnings) Check(string directory, double tolerance)
{
    var problems = new List<string>();
    var warnings = new List<string>();
    var name     = Path.GetFileName(directory);
    var config   = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "config.json")))!;
    var tool     = config["settings"]!["tool"]!.GetValue<string>();
    var stall    = config["settings"]!["stall"]!.GetValue<string>();
    var outcome  = config["outcome"];

    if (outcome?["toolExitCode"] is null)
    {
        return (name, ["the run didn't finish: config.json has no tool exit code"], warnings);
    }

    var summaryPath = Path.Combine(directory, "summary.json");
    if (!File.Exists(summaryPath))
    {
        return (name, ["not analysed yet: run tools/analyse.cs on it first"], warnings);
    }

    var summary = JsonNode.Parse(File.ReadAllText(summaryPath))!;

    var missing = ExpectedFiles(tool, stall).Where(f => !File.Exists(Path.Combine(directory, f))).ToList();
    if (missing.Count > 0)
    {
        problems.Add($"missing files: {string.Join(", ", missing)}");
    }

    if (outcome["toolExitCode"]!.GetValue<int>() != 0)
    {
        problems.Add($"{tool} exited with {outcome["toolExitCode"]}");
    }

    if (outcome["serviceDump"]?["dropped"]?.GetValue<long>() is not 0)
    {
        problems.Add($"the service's latency log dropped rows: {outcome["serviceDump"]?.ToJsonString()}");
    }

    var stallsPlanned = stall == "none" ? 0 : outcome["stallsPlanned"]?.GetValue<int>() ?? -1;
    var stallsSeen    = summary["stalls"]!["count"]!.GetValue<int>();
    if (stallsSeen != stallsPlanned)
    {
        problems.Add($"{stallsSeen} stalls in the measured part, {stallsPlanned} planned");
    }

    if (stall == "pause" && outcome["injectorExitCode"]?.ToJsonString() != "0")
    {
        problems.Add($"the stall injector ended with {outcome["injectorExitCode"]?.ToJsonString() ?? "nothing"}");
    }

    var requests  = summary["requests"]!;
    var perSecond = requests["perSecond"]!.GetValue<double>();
    var dropped   = requests["dropped"]?.GetValue<long>() ?? 0;
    var seconds   = summary["measuredDurationS"]!.GetValue<double>();
    var (expected, measuredRate, label) = tool switch
    {
        "k6-open" or "wrk2" => (1_000.0, perSecond, "sent"),
        "k6-open-short"     => (1_000.0, perSecond + dropped / seconds, "sent + dropped"),
        "k6-closed"         => (stall == "none" ? 969.0 : 937.0, perSecond, "sent"),
        _                   => (double.NaN, perSecond, "sent"),
    };
    if (!double.IsNaN(expected) && Math.Abs(measuredRate - expected) > expected * tolerance)
    {
        problems.Add(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{label} {measuredRate:F1}/s, expected {expected:F0}/s +/- {tolerance * 100:F0}%"));
    }

    if (tool == "k6-open" && dropped > 0)
    {
        problems.Add($"k6-open dropped {dropped} iterations: it ran out of VUs");
    }

    if (requests["errors"] is JsonObject errors && errors.Any(static e => e.Value!.GetValue<long>() != 0))
    {
        problems.Add($"wrk errors: {errors.ToJsonString()}");
    }

    var wrk2Stdout = Path.Combine(directory, "wrk2-stdout.txt");
    if (tool == "wrk2"
        && File.Exists(wrk2Stdout)
        && File.ReadAllText(wrk2Stdout).Contains("Socket errors", StringComparison.Ordinal))
    {
        problems.Add("wrk2 reported socket errors; see wrk2-stdout.txt");
    }

    if (config["environment"]?["gitDirty"]?.GetValue<bool>() == true)
    {
        warnings.Add("run from a working tree with uncommitted changes");
    }

    var droppedText = dropped > 0 ? $", {dropped} dropped" : "";
    var line = string.Create(
        CultureInfo.InvariantCulture,
        $"{name}: {perSecond:F1} requests/s, {stallsSeen}/{stallsPlanned} stalls{droppedText}");
    return (line, problems, warnings);
}

static IEnumerable<string> ExpectedFiles(string tool, string stall)
{
    string[] always =
    [
        "config.json", "summary.json", "server-latencies.csv", "service-stdout.txt",
        "service-timeline.csv"
    ];
    string[] byTool = tool switch
    {
        "wrk"  => ["wrk-stdout.txt", "wrk-warmup.txt", "wrk-histogram.csv", "wrk-summary.json"],
        "wrk2" => ["wrk2-stdout.txt"],
        _      => ["k6-stdout.txt", "k6-raw.json.gz", "k6-summary.json", "timeline.csv"],
    };
    string[] byStall = stall switch
    {
        "none"  => [],
        "pause" => ["stalls.csv", "stall-stdout.txt"],
        // The service times its own stalls, so there's no injector output.
        _       => ["stalls.csv"],
    };
    return [.. always, .. byTool, .. byStall];
}