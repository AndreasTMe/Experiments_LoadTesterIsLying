// Compares the analysed runs side by side: per tool and stall variant, the tool's p99 and p99.9 next to the service's
// from the same run, the expected open-model values, and the requests the closed-model tools didn't send per stall.
//
// Usage, from the repo root, after tools/analyse.cs has run on the runs:
//   dotnet run tools/compare.cs -- [results directory, default results]
//
// Reads the run directories directly inside the results directory (nested folders such as results/dev are skipped) and
// writes <results>/comparison/summary.json. Every per-run value sits next to the runId it came from; the ranges are the
// minimum and maximum over a group's runs.
//
// Requests not sent per stall, two ways:
//   fromTimeline   k6 only, from timeline.csv. For each stall, the shortfall against the run's own rate outside the
//                  stalls, summed over the seconds from the one the pause was requested in to the one after the
//                  container resumed; then averaged over the run's stalls. k6-open is included as the contrast.
//   fromRate       closed-model tools (k6-closed, wrk). The drop in requests/s from the same tool's runs without a
//                  stall, times the measured duration, divided by the stalls. wrk has no per-request output, so this
//                  is its only figure.

#:property PublishAot=false

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

string[] closedTools = ["k6-closed", "wrk"];
string[] toolOrder   = ["k6-closed", "k6-open", "k6-open-short", "wrk", "wrk2"];
string[] stallOrder  = ["none", "pause", "lock"];

var resultsDirectory = Path.GetFullPath(args.Length > 0 ? args[0] : "results");
var runs = Directory.EnumerateDirectories(resultsDirectory)
    // A config.json marks a run directory, which keeps this script's own comparison folder out.
    .Where(static d => File.Exists(Path.Combine(d, "summary.json")) && File.Exists(Path.Combine(d, "config.json")))
    .Order(StringComparer.Ordinal)
    .Select(static d => (Directory: d, Summary: JsonNode.Parse(File.ReadAllText(Path.Combine(d, "summary.json")))!))
    .ToList();
if (runs.Count == 0)
{
    throw new ArgumentException($"No analysed runs (with a summary.json) directly inside {resultsDirectory}.");
}

// What each tool reaches without stalls: the reference for fromRate.
var baselineRates = runs
    .Where(static r => Text(r.Summary, "stall") == "none")
    .GroupBy(static r => Text(r.Summary, "tool"))
    .ToDictionary(
        static g => g.Key,
        static g => g.Average(static r => r.Summary["requests"]!["perSecond"]!.GetValue<double>()));

var groups = new JsonArray();
foreach (var group in runs
             .GroupBy(static r => (Tool: Text(r.Summary, "tool"), Stall: Text(r.Summary, "stall")))
             .OrderBy(g => OrderOf(toolOrder, g.Key.Tool))
             .ThenBy(g => OrderOf(stallOrder, g.Key.Stall)))
{
    List<JsonNode> rows = [.. group.Select(r => Row(r.Directory, r.Summary, closedTools, baselineRates))];
    groups.Add(
        new JsonObject
        {
            ["tool"]  = group.Key.Tool,
            ["stall"] = group.Key.Stall,
            ["runs"]  = new JsonArray([.. rows]),
            ["range"] = Range(rows),
        });
    Console.WriteLine(Describe(group.Key.Tool, group.Key.Stall, rows));
}

var output = Path.Combine(resultsDirectory, "comparison");
Directory.CreateDirectory(output);
var result = new JsonObject
{
    ["runs"] = runs.Count,
    ["notSentPerStall"] = new JsonObject
    {
        ["fromTimeline"] = "k6 only: per stall, the run's rate outside the stalls minus requests started, summed from "
                           + "the second the pause was requested in to the second after the resume; mean over stalls",
        ["fromRate"] = "closed-model tools: (requests/s without stalls, mean of the tool's baseline runs, minus "
                       + "this run's requests/s) x measured duration / stalls",
    },
    ["baselineRequestsPerSecond"] = new JsonObject(
        baselineRates.OrderBy(static p => p.Key, StringComparer.Ordinal)
            .Select(static p => KeyValuePair.Create(p.Key, (JsonNode?)Round(p.Value, 3)))),
    ["groups"] = groups,
};
await File.WriteAllTextAsync(
    Path.Combine(output, "summary.json"),
    result.ToJsonString(
        new JsonSerializerOptions
        {
            WriteIndented = true
        })
    + "\n");
Console.WriteLine($"Wrote {Path.Combine(output, "summary.json")} from {runs.Count} runs.");
return 0;

static JsonObject Row(
    string directory,
    JsonNode summary,
    string[] closedTools,
    IReadOnlyDictionary<string, double> baselineRates)
{
    var tool      = Text(summary, "tool");
    var stalls    = summary["stalls"]!["count"]!.GetValue<int>();
    var sources   = summary["sources"]!;
    var perSecond = summary["requests"]!["perSecond"]!.GetValue<double>();
    var row = new JsonObject
    {
        ["runId"]             = Text(summary, "runId"),
        ["requestsPerSecond"] = perSecond,
        ["tool"]              = Pick(sources["tool"]!),
        ["service"]           = Pick(sources["service"]!),
    };

    if (sources["toolUncorrected"] is { } uncorrected)
    {
        row["toolUncorrected"] = Pick(uncorrected);
    }

    if (stalls == 0)
    {
        return row;
    }

    var expected = summary["expectedOpenModel"]!;
    row["expectedOpenModel"] = new JsonObject
    {
        ["p99"]   = expected["p99"]!.DeepClone(),
        ["p99.9"] = expected["p99.9"]!.DeepClone(),
    };

    var notSent = new JsonObject();
    if (tool.StartsWith("k6", StringComparison.Ordinal))
    {
        notSent["fromTimeline"] = NotSentFromTimeline(directory, summary);
    }

    if (closedTools.Contains(tool) && baselineRates.TryGetValue(tool, out var baseline))
    {
        var seconds = summary["measuredDurationS"]!.GetValue<double>();
        notSent["fromRate"] = Round((baseline - perSecond) * seconds / stalls, 0);
    }

    if (notSent.Count > 0)
    {
        row["notSentPerStall"] = notSent;
    }

    return row;
}

static double NotSentFromTimeline(string directory, JsonNode summary)
{
    var startNs     = summary["measuredStartUnixNs"]!.GetValue<long>();
    var fullSeconds = (int)Math.Floor(summary["measuredDurationS"]!.GetValue<double>());
    var sent = File.ReadLines(Path.Combine(directory, "timeline.csv"))
        .Skip(1)
        .Select(static line => line.Split(','))
        .ToDictionary(
            static f => int.Parse(f[0], CultureInfo.InvariantCulture),
            static f => long.Parse(f[1], CultureInfo.InvariantCulture));

    // pause_requested and unpause_done: the widest the stall can be, so no affected second counts as normal.
    var windows = File.ReadLines(Path.Combine(directory, "stalls.csv"))
        .Skip(1)
        .Select(static line => line.Split(','))
        .Select(f => (
            First: SecondOf(long.Parse(f[0], CultureInfo.InvariantCulture), startNs),
            Last: Math.Min(SecondOf(long.Parse(f[3], CultureInfo.InvariantCulture), startNs) + 1, fullSeconds - 1)))
        .Where(w => w.First >= 0 && w.First < fullSeconds)
        .ToList();
    var inStall = windows.SelectMany(static w => Enumerable.Range(w.First, w.Last - w.First + 1)).ToHashSet();
    var rate = Enumerable.Range(0, fullSeconds)
        .Where(s => !inStall.Contains(s))
        .Average(s => (double)sent.GetValueOrDefault(s));

    var shortfall = windows.Average(w =>
        Enumerable.Range(w.First, w.Last - w.First + 1).Sum(s => rate - sent.GetValueOrDefault(s)));
    return Round(shortfall, 0);
}

static JsonObject Pick(JsonNode source) =>
    new()
    {
        ["p99"]   = source["p99"]!.DeepClone(),
        ["p99.9"] = source["p99.9"]!.DeepClone(),
    };

static JsonNode Range(IReadOnlyList<JsonNode> nodes)
{
    if (nodes[0] is not JsonObject first)
    {
        var values = nodes.Select(static n => n.GetValue<double>()).ToList();
        return new JsonObject
        {
            ["min"] = values.Min(),
            ["max"] = values.Max(),
        };
    }

    var range = new JsonObject();
    foreach (var (key, _) in first)
    {
        // A value only some runs have, or one that isn't a number, has no range.
        List<JsonNode> children = [.. nodes.Select(n => n[key]).OfType<JsonNode>()];
        if (key != "runId" && children.Count == nodes.Count)
        {
            range[key] = Range(children);
        }
    }

    return range;
}

static string Describe(string tool, string stall, IReadOnlyList<JsonNode> rows)
{
    return $"{tool,-14} {stall,-6} tool p99 {Span(static r => r["tool"]!["p99"])} ms, "
           + $"p99.9 {Span(static r => r["tool"]!["p99.9"])} ms; "
           + $"service p99 {Span(static r => r["service"]!["p99"])} ms, "
           + $"p99.9 {Span(static r => r["service"]!["p99.9"])} ms; "
           + $"expected p99 {Span(static r => r["expectedOpenModel"]?["p99"]?["mid"])} ms; "
           + $"not sent per stall {Span(static r => r["notSentPerStall"]?["fromTimeline"])} (timeline), "
           + $"{Span(static r => r["notSentPerStall"]?["fromRate"])} (rate)";

    string Span(Func<JsonNode, JsonNode?> select)
    {
        var values = rows.Select(select).OfType<JsonNode>().Select(static n => n.GetValue<double>()).ToList();
        return values.Count == 0
            ? "-"
            : string.Create(CultureInfo.InvariantCulture, $"{values.Min():0.###}-{values.Max():0.###}");
    }
}

static int SecondOf(long unixNs, long startNs) => (int)Math.Floor((unixNs - startNs) / 1e9);

static int OrderOf(string[] order, string value) =>
    Array.IndexOf(order, value) is var index and >= 0 ? index : order.Length;

static string Text(JsonNode summary, string key) => summary[key]!.GetValue<string>();

// Adding 0.0 turns a rounded -0 into 0, so a shortfall of -0.04 isn't written as -0.
static double Round(double value, int digits) => Math.Round(value, digits, MidpointRounding.AwayFromZero) + 0.0;