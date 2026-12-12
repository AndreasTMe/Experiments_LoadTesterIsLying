namespace Service.Configuration;

// Bound from the "Service" section, so each value can be set with an environment variable such as
// Service__WorkBufferBytes.
internal sealed record ServiceOptions
{
    public const string SectionName = "Service";

    // The bytes hashed per request. Sized so one request costs about 0.5 ms of CPU on the test machine.
    public int WorkBufferBytes { get; init; } = 1_048_576;

    // Requests the latency log can hold. A 5-minute run at 1,000 requests/s needs 300,000.
    public int LatencyCapacity { get; init; } = 2_000_000;

    // Where POST /admin/dump writes server-latencies.csv. The runner mounts the run's directory here.
    public string DumpDirectory { get; init; } = "/results";

    // "none", or "lock" to make /work wait during the stalls that POST /admin/stalls schedules.
    public string StallMode { get; init; } = "none";
}
