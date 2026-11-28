using WindowsUltimate.Core.Benchmark;

namespace WindowsUltimate.Tests;

public sealed class StressTestTests
{
    [Fact]
    public void Work_block_is_deterministic_and_finite()
    {
        for (var seed = 0; seed < 4; seed++)
        {
            var a = StressTest.Block(seed);
            var b = StressTest.Block(seed);
            Assert.True(double.IsFinite(a));
            Assert.Equal(BitConverter.DoubleToInt64Bits(a), BitConverter.DoubleToInt64Bits(b));
        }
        Assert.NotEqual(StressTest.Block(0), StressTest.Block(1));
    }

    private static StressResult Run(Func<int, double?> temp, Func<int, double> freq, int loadSeconds = 600, int errors = 0,
        StopReason reason = StopReason.Completed, List<FanReading>? fans = null)
    {
        var r = new StressResult { BaseMhz = 3600, Planned = TimeSpan.FromSeconds(loadSeconds), LoadSeconds = loadSeconds, Reason = reason, Errors = errors, TempLimitC = 95 };
        for (var i = 0; i < 10; i++)
            r.Samples.Add(new StressSample { Seconds = i, Phase = StressPhase.Idle, TempC = temp(-1), FreqMhz = 3600, CpuLoad = 2, Fans = fans ?? [] });
        for (var i = 0; i < loadSeconds; i++)
            r.Samples.Add(new StressSample { Seconds = 10 + i, Phase = StressPhase.Load, TempC = temp(i), FreqMhz = freq(i), CpuLoad = 100, Throughput = freq(i) / 10, Fans = fans ?? [] });
        for (var i = 0; i < 30; i++)
            r.Samples.Add(new StressSample { Seconds = 10 + loadSeconds + i, Phase = StressPhase.Cooldown, TempC = temp(-1), FreqMhz = 3600, Fans = fans ?? [] });
        return r;
    }

    [Fact]
    public void Cool_stable_run_is_excellent()
    {
        var v = StressAnalyzer.Analyze(Run(i => i < 0 ? 38 : 70, _ => 4100));
        Assert.Equal(StressGrade.Excellent, v.Grade);
        Assert.DoesNotContain(v.Advice, a => a.Level >= AdviceLevel.Warning);
    }

    [Fact]
    public void Calculation_errors_are_critical()
    {
        var v = StressAnalyzer.Analyze(Run(i => 70, _ => 4100, errors: 3, reason: StopReason.CalculationError));
        Assert.Equal(StressGrade.Critical, v.Grade);
    }

    [Fact]
    public void Throttling_is_reported()
    {
        var v = StressAnalyzer.Analyze(Run(i => i < 0 ? 40 : 92, i => i < 300 ? 4200 : 3500));
        Assert.Equal(StressGrade.Warning, v.Grade);
        Assert.True(v.Advice.Count(a => a.Level == AdviceLevel.Warning) >= 2);
    }

    [Fact]
    public void Missing_sensor_is_said_not_guessed()
    {
        var v = StressAnalyzer.Analyze(Run(_ => null, _ => 4100));
        Assert.Equal(StressGrade.Good, v.Grade);
        Assert.Contains(v.Advice, a => a.Level == AdviceLevel.Info);
    }

    [Fact]
    public void Stopped_fan_is_critical()
    {
        var v = StressAnalyzer.Analyze(Run(i => i < 0 ? 40 : 75, _ => 4100, fans: [new FanReading("CPU Fan", 0)]));
        Assert.Equal(StressGrade.Critical, v.Grade);
    }

    [Fact]
    public void Very_short_cancelled_run_is_incomplete()
    {
        var v = StressAnalyzer.Analyze(Run(_ => 60, _ => 4100, loadSeconds: 10, reason: StopReason.Cancelled));
        Assert.Equal(StressGrade.Incomplete, v.Grade);
    }
}
