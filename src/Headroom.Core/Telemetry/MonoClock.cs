using System.Diagnostics;

namespace Headroom.Core.Telemetry;

/// <summary>
/// One monotonic millisecond clock (QPC) shared by frame events and sensor samples,
/// so stutters can be lined up with what the hardware was doing at that moment.
/// </summary>
public static class MonoClock
{
    public static double NowMs => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
}
