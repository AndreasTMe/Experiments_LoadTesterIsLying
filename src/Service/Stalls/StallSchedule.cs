namespace Service.Stalls;

/// <summary>
/// When the in-process stalls happen, as sent by the runner once it knows when the measured part starts.
/// </summary>
/// <param name="ZeroUnixMs">Time zero in Unix ms: the start of the measured part.</param>
/// <param name="FirstMs">The first stall's start, in ms after time zero.</param>
/// <param name="PeriodMs">The time from one stall's start to the next one's, in ms.</param>
/// <param name="LengthMs">How long each stall lasts, in ms.</param>
/// <param name="Count">The number of stalls.</param>
internal sealed record StallSchedule(long ZeroUnixMs, long FirstMs, long PeriodMs, long LengthMs, int Count);
