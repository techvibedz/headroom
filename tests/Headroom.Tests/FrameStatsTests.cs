using Headroom.Core.Frames;

namespace Headroom.Tests;

public class FrameStatsTests
{
    [Fact]
    public void Steady_60fps_reports_60_everywhere()
    {
        var ft = Enumerable.Repeat(1000.0 / 60, 600).ToArray();
        var s = FrameStats.Compute(ft)!;

        Assert.Equal(60, s.AvgFps, 3);
        Assert.Equal(60, s.OnePercentLowFps, 3);
        Assert.Equal(60, s.PointOnePercentLowFps, 3);
        Assert.Equal(0, s.Stutters);
    }

    [Fact]
    public void Spikes_drag_lows_but_barely_move_average()
    {
        // 980 smooth frames at 10 ms (100 fps) + 20 hitches (2%) at 50 ms.
        var ft = Enumerable.Repeat(10.0, 980).Concat(Enumerable.Repeat(50.0, 20)).ToArray();
        var s = FrameStats.Compute(ft)!;

        Assert.InRange(s.AvgFps, 92, 93.5);         // 1000 / 10.8 ms — average barely notices
        Assert.Equal(20, s.OnePercentLowFps, 3);    // ...but the 1% low exposes the hitches
        Assert.Equal(20, s.PointOnePercentLowFps, 3);
        Assert.Equal(20, s.Stutters);
        Assert.Equal(50, s.MaxMs);
    }

    [Fact]
    public void Too_few_frames_returns_null()
    {
        Assert.Null(FrameStats.Compute([16.6]));
        Assert.Null(FrameStats.Compute([]));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 3)]
    [InlineData(100, 5)]
    [InlineData(25, 2)]
    public void Percentile_interpolates(double p, double expected)
    {
        Assert.Equal(expected, FrameStats.Percentile([1, 2, 3, 4, 5], p), 6);
    }
}
