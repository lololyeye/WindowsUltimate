using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using WindowsUltimate.Core.Infrastructure;

namespace WindowsUltimate.Core.Benchmark;

public enum StressPhase { Preparing, Idle, Load, Cooldown, Done }
public enum StopReason { Completed, Cancelled, TemperatureLimit, CalculationError }

public sealed class StressOptions
{
    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>The load stops at once when the CPU reaches this temperature (when a sensor is available).</summary>
    public double TempLimitC { get; init; } = 95;
    public TimeSpan IdleBaseline { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed class StressSample
{
    public double Seconds { get; init; }
    public StressPhase Phase { get; init; }
    public double? TempC { get; init; }
    public double? PowerW { get; init; }
    /// <summary>Effective frequency: base frequency × "% Processor Performance".</summary>
    public double FreqMhz { get; init; }
    /// <summary>Windows reports that something (temperature, power, current) held the CPU back.</summary>
    public bool Limited { get; init; }
    public double CpuLoad { get; init; }
    /// <summary>Verified work blocks per second, all threads together.</summary>
    public double Throughput { get; init; }
    public List<FanReading> Fans { get; init; } = [];
    public int Errors { get; init; }
    /// <summary>0..1 across the whole run (idle + load + cooldown).</summary>
    public double Fraction { get; init; }
}

public sealed class StressResult
{
    public DateTime Time { get; init; } = DateTime.Now;
    public string Cpu { get; init; } = "";
    public int Threads { get; init; }
    public double BaseMhz { get; init; }
    public TimeSpan Planned { get; init; }
    public double LoadSeconds { get; set; }
    public double TempLimitC { get; init; }
    public StopReason Reason { get; set; }
    public SensorSource Sensors { get; init; }
    public bool IsLaptop { get; init; }
    public string Instructions { get; init; } = "";
    public int Errors { get; set; }
    public int HardwareErrorEvents { get; set; }
    public List<StressSample> Samples { get; init; } = [];

    private IEnumerable<StressSample> Load => Samples.Where(s => s.Phase == StressPhase.Load);
    private IEnumerable<StressSample> Idle => Samples.Where(s => s.Phase == StressPhase.Idle);
    private List<StressSample> LoadWarm => Load.Where(s => s.Seconds - FirstLoadSecond >= 2).ToList();
    private double FirstLoadSecond => Load.Select(s => s.Seconds).DefaultIfEmpty(0).Min();

    public bool HasTemperature => Samples.Any(s => s.TempC is not null);
    public bool HasFans => Samples.Any(s => s.Fans.Count > 0);
    public double? IdleTemp => Avg(Idle.Select(s => s.TempC));
    public double? PeakTemp => Samples.Select(s => s.TempC).Max();
    public double? AvgLoadTemp => Avg(LoadWarm.Select(s => s.TempC));
    /// <summary>Temperature 5 seconds into the load, relative to idle: a very fast jump points at the CPU-to-cooler contact.</summary>
    public double? EarlyRise => IdleTemp is { } idle && Load.FirstOrDefault(s => s.Seconds - FirstLoadSecond >= 5)?.TempC is { } t ? t - idle : null;
    public double? EndOfCooldownTemp => Samples.LastOrDefault(s => s.Phase == StressPhase.Cooldown)?.TempC;
    public double? PeakPowerW => Samples.Select(s => s.PowerW).Max();

    public double? FreqStart => Avg(LoadWarm.Take(20).Select(s => (double?)s.FreqMhz));
    public double? FreqEnd => LoadWarm.Count < 40 ? null : Avg(LoadWarm.TakeLast(20).Select(s => (double?)s.FreqMhz));
    public double? FreqAvg => Avg(LoadWarm.Select(s => (double?)s.FreqMhz));
    public double? ThroughputStart => Avg(LoadWarm.Take(20).Select(s => (double?)s.Throughput));
    public double? ThroughputEnd => LoadWarm.Count < 40 ? null : Avg(LoadWarm.TakeLast(20).Select(s => (double?)s.Throughput));
    public double? ThroughputAvg => Avg(LoadWarm.Select(s => (double?)s.Throughput));
    /// <summary>Share of the load phase during which Windows reported the CPU as limited.</summary>
    public double LimitedShare => LoadWarm.Count == 0 ? 0 : LoadWarm.Count(s => s.Limited) / (double)LoadWarm.Count;
    public double? FreqDropPercent => FreqStart is { } a && FreqEnd is { } b && a > 0 ? (a - b) / a * 100 : null;
    public double? ThroughputDropPercent => ThroughputStart is { } a && ThroughputEnd is { } b && a > 0 ? (a - b) / a * 100 : null;
    public double AvgLoad => Avg(LoadWarm.Select(s => (double?)s.CpuLoad)) ?? 0;

    /// <summary>Per fan: average speed at idle and the highest speed under load.</summary>
    public List<(string Name, double IdleRpm, double MaxRpm)> FanSummary() =>
        Samples.SelectMany(s => s.Fans.Select(f => (s.Phase, f.Name, f.Rpm))).GroupBy(x => x.Name)
            .Select(g => (g.Key,
                g.Where(x => x.Phase == StressPhase.Idle).Select(x => x.Rpm).DefaultIfEmpty(0).Average(),
                g.Where(x => x.Phase == StressPhase.Load).Select(x => x.Rpm).DefaultIfEmpty(0).Max()))
            .ToList();

    private static double? Avg(IEnumerable<double?> values)
    {
        var list = values.OfType<double>().ToList();
        return list.Count == 0 ? null : list.Average();
    }
}

/// <summary>
/// CPU stress test. Every logical processor runs a dense floating-point loop (AVX2/FMA when available, the kind of
/// load that produces the most heat) whose result is known in advance and checked on every block: a wrong result
/// means the CPU computed incorrectly, which is the definition of instability. While it runs, the effective
/// frequency, Windows' performance-limit flags, temperature, power and fan speeds (when readable) are sampled every
/// second. Safety: the load stops at once at the temperature limit or at the first calculation error; worker
/// threads run below normal priority so Windows stays usable; nothing is overclocked or changed.
/// </summary>
public static class StressTest
{
    private const string Perf = @"\Processor Information(_Total)\% Processor Performance";
    private const string Freq = @"\Processor Information(_Total)\Processor Frequency";
    private const string LimitPct = @"\Processor Information(_Total)\% Performance Limit";
    private const string LimitFlags = @"\Processor Information(_Total)\Performance Limit Flags";
    private const string Busy = @"\Processor(_Total)\% Processor Time";
    private const int Seeds = 16;

    public static string InstructionSet => Fma.IsSupported && Avx.IsSupported ? "AVX2 + FMA" : Vector.IsHardwareAccelerated ? $"SIMD {Vector<double>.Count * 64}-bit" : "scalar";

    /// <summary>IsLaptop: a system battery is present. OnBattery: it is currently unplugged.</summary>
    public static (bool IsLaptop, bool OnBattery) PowerSource()
    {
        if (!Native.GetSystemPowerStatus(out var st)) return (false, false);
        var hasBattery = st.BatteryFlag != 128 && st.BatteryFlag != 255;
        return (hasBattery, hasBattery && st.ACLineStatus == 0);
    }

    public static Task<StressResult> RunAsync(StressOptions options, bool isLaptop, IProgress<StressSample>? progress = null, CancellationToken ct = default) =>
        Task.Factory.StartNew(() => Run(options, isLaptop, progress, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static StressResult Run(StressOptions o, bool isLaptop, IProgress<StressSample>? progress, CancellationToken ct)
    {
        var threads = Environment.ProcessorCount;
        using var sensors = new ThermalSensors();
        using var pdh = new PdhQuery();
        foreach (var c in new[] { Perf, Freq, LimitPct, LimitFlags, Busy }) pdh.Add(c);
        pdh.Collect();

        // Reference results, computed once before anything heats up. AggressiveOptimization keeps the code path identical.
        var reference = new double[Seeds];
        for (var i = 0; i < Seeds; i++) reference[i] = Block(i);

        var cpuName = Wmi.TryQuery("SELECT Name, MaxClockSpeed FROM Win32_Processor").FirstOrDefault();
        var result = new StressResult
        {
            Cpu = cpuName?.Str("Name").Trim() ?? "CPU",
            Threads = threads,
            BaseMhz = cpuName?.Long("MaxClockSpeed") ?? 0,
            Planned = o.Duration,
            TempLimitC = o.TempLimitC,
            Sensors = sensors.Source,
            IsLaptop = isLaptop,
            Instructions = InstructionSet,
        };
        var since = DateTime.Now;
        Log.Info($"Stress test started: {o.Duration.TotalMinutes:0.#} min, {threads} threads, {result.Instructions}, sensors {sensors.Source}, limit {o.TempLimitC} °C");

        long blocks = 0;
        var errors = 0;
        var stopLoad = 0;
        var workers = new List<Thread>();
        void StartLoad()
        {
            for (var t = 0; t < threads; t++)
            {
                var seed = t % Seeds;
                var th = new Thread(() =>
                {
                    while (Volatile.Read(ref stopLoad) == 0)
                    {
                        var r = Block(seed);
                        // Bit-exact comparison: the same instructions on the same inputs must give the same bits.
                        if (BitConverter.DoubleToInt64Bits(r) != BitConverter.DoubleToInt64Bits(reference[seed])) Interlocked.Increment(ref errors);
                        Interlocked.Increment(ref blocks);
                    }
                }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "stress-" + t };
                workers.Add(th);
                th.Start();
            }
        }
        void StopLoad()
        {
            Volatile.Write(ref stopLoad, 1);
            foreach (var w in workers) w.Join(5000);
            workers.Clear();
        }

        var total = (o.IdleBaseline + o.Duration + o.Cooldown).TotalSeconds;
        var clock = Stopwatch.StartNew();
        var phase = StressPhase.Idle;
        double loadStart = 0, cooldownStart = 0;
        var window = new Queue<(double Time, long Blocks)>();
        try
        {
            while (true)
            {
                var next = TimeSpan.FromSeconds(Math.Floor(clock.Elapsed.TotalSeconds) + 1);
                var wait = next - clock.Elapsed;
                if (wait > TimeSpan.Zero && ct.WaitHandle.WaitOne(wait)) { result.Reason = StopReason.Cancelled; break; }
                var now = clock.Elapsed.TotalSeconds;

                // Phase transitions
                if (phase == StressPhase.Idle && now >= o.IdleBaseline.TotalSeconds)
                {
                    phase = StressPhase.Load;
                    loadStart = now;
                    window.Clear();
                    StartLoad();
                }
                else if (phase == StressPhase.Load && now - loadStart >= o.Duration.TotalSeconds)
                {
                    StopLoad();
                    result.LoadSeconds = now - loadStart;
                    phase = StressPhase.Cooldown;
                    cooldownStart = now;
                }
                else if (phase == StressPhase.Cooldown && now - cooldownStart >= o.Cooldown.TotalSeconds) break;

                pdh.Collect();
                var reading = sensors.Read();
                // Throughput over a sliding 3-second window: a block finishing just before or after the tick
                // would otherwise show up as a spike followed by a dip.
                var b = Interlocked.Read(ref blocks);
                window.Enqueue((now, b));
                while (window.Count > 4) window.Dequeue();
                var (t0, b0) = window.Peek();
                var throughput = phase == StressPhase.Load && now - t0 > 0.5 && now - loadStart >= 1 ? (b - b0) / (now - t0) : 0;
                var baseMhz = pdh.Value(Freq) ?? result.BaseMhz;
                var limited = (pdh.Value(LimitFlags) ?? 0) > 0 || (pdh.Value(LimitPct) ?? 100) < 99;
                var sample = new StressSample
                {
                    Seconds = Math.Round(now, 1),
                    Phase = phase,
                    TempC = reading.CpuTempC,
                    PowerW = reading.CpuPowerW,
                    FreqMhz = Math.Round(baseMhz * (pdh.Value(Perf) ?? 100) / 100),
                    Limited = phase == StressPhase.Load && limited,
                    CpuLoad = Math.Round(pdh.Value(Busy) ?? 0, 1),
                    Throughput = Math.Round(throughput, 1),
                    Fans = reading.Fans.ToList(),
                    Errors = Volatile.Read(ref errors),
                    Fraction = Math.Min(1, now / total),
                };
                result.Samples.Add(sample);
                progress?.Report(sample);

                // Safety stops: the load ends immediately; the cooldown is still recorded.
                if (phase == StressPhase.Load)
                {
                    var stop = Volatile.Read(ref errors) > 0 ? StopReason.CalculationError
                        : reading.CpuTempC >= o.TempLimitC ? StopReason.TemperatureLimit : (StopReason?)null;
                    if (stop is { } reason)
                    {
                        StopLoad();
                        result.Reason = reason;
                        result.LoadSeconds = now - loadStart;
                        phase = StressPhase.Cooldown;
                        cooldownStart = now;
                        Log.Warn($"Stress test load stopped early: {reason} at {now - loadStart:0} s (temp {reading.CpuTempC?.ToString() ?? "n/a"} °C, errors {errors})");
                    }
                }
            }
        }
        finally
        {
            StopLoad();
        }

        if (result.LoadSeconds == 0 && loadStart > 0) result.LoadSeconds = clock.Elapsed.TotalSeconds - loadStart;
        result.Errors = Volatile.Read(ref errors);
        result.HardwareErrorEvents = CountHardwareErrors(since);
        progress?.Report(new StressSample { Seconds = clock.Elapsed.TotalSeconds, Phase = StressPhase.Done, Fraction = 1, Errors = result.Errors });
        Log.Info($"Stress test finished: {result.Reason}, load {result.LoadSeconds:0} s, peak {result.PeakTemp?.ToString() ?? "n/a"} °C, " +
                 $"freq {result.FreqStart:0}->{result.FreqEnd:0} MHz, errors {result.Errors}, WHEA {result.HardwareErrorEvents}");
        StressHistory.Add(result);
        return result;
    }

    /// <summary>
    /// One verified work unit (~5 ms on a modern core). Eight independent FMA chains keep both vector units busy.
    /// x = x·m + c converges towards c/(1−m), so values stay finite and the result is fully deterministic.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    internal static double Block(int seed)
    {
        const int iterations = 2_000_000;
        if (Fma.IsSupported && Avx.IsSupported)
        {
            var m = Vector256.Create(0.9999999);
            var c = Vector256.Create(1e-7 * (seed + 1));
            var a0 = Vector256.Create(seed + 0.11); var a1 = Vector256.Create(seed + 0.23);
            var a2 = Vector256.Create(seed + 0.37); var a3 = Vector256.Create(seed + 0.41);
            var a4 = Vector256.Create(seed + 0.53); var a5 = Vector256.Create(seed + 0.67);
            var a6 = Vector256.Create(seed + 0.71); var a7 = Vector256.Create(seed + 0.89);
            for (var i = 0; i < iterations; i++)
            {
                a0 = Fma.MultiplyAdd(a0, m, c); a1 = Fma.MultiplyAdd(a1, m, c);
                a2 = Fma.MultiplyAdd(a2, m, c); a3 = Fma.MultiplyAdd(a3, m, c);
                a4 = Fma.MultiplyAdd(a4, m, c); a5 = Fma.MultiplyAdd(a5, m, c);
                a6 = Fma.MultiplyAdd(a6, m, c); a7 = Fma.MultiplyAdd(a7, m, c);
            }
            var s = ((a0 + a1) + (a2 + a3)) + ((a4 + a5) + (a6 + a7));
            return (s.GetElement(0) + s.GetElement(1)) + (s.GetElement(2) + s.GetElement(3));
        }
        else
        {
            var m = new Vector<double>(0.9999999);
            var c = new Vector<double>(1e-7 * (seed + 1));
            Vector<double> a0 = new(seed + 0.11), a1 = new(seed + 0.23), a2 = new(seed + 0.37), a3 = new(seed + 0.41);
            for (var i = 0; i < iterations; i++)
            {
                a0 = a0 * m + c; a1 = a1 * m + c; a2 = a2 * m + c; a3 = a3 * m + c;
            }
            var s = (a0 + a1) + (a2 + a3);
            var total = 0.0;
            for (var i = 0; i < Vector<double>.Count; i++) total += s[i];
            return total;
        }
    }

    /// <summary>WHEA (Windows Hardware Error Architecture) events logged since the test started: corrected CPU, cache or memory errors.</summary>
    private static int CountHardwareErrors(DateTime since)
    {
        try
        {
            var query = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[@SystemTime>='{since.ToUniversalTime():o}']]]");
            using var reader = new EventLogReader(query);
            var n = 0;
            while (reader.ReadEvent() is { } e) { e.Dispose(); n++; }
            return n;
        }
        catch (Exception ex)
        {
            Log.Warn("WHEA event query failed: " + ex.Message);
            return 0;
        }
    }
}

/// <summary>Summaries of past runs, to compare before and after cleaning, repasting or changing the cooler.</summary>
public sealed record StressHistoryEntry(DateTime Time, double Minutes, StopReason Reason, double? PeakTemp, double? AvgLoadTemp, double? FreqAvg,
    double? FreqDropPercent, double? ThroughputAvg, int Errors, string Grade);

public static class StressHistory
{
    private static string File => Path.Combine(AppPaths.Root, "stress-history.json");
    public static List<StressHistoryEntry> Load() => JsonStore.Load<List<StressHistoryEntry>>(File) ?? [];

    internal static void Add(StressResult r)
    {
        if (r.LoadSeconds < 20) return;
        var list = Load();
        list.Add(new StressHistoryEntry(r.Time, Math.Round(r.LoadSeconds / 60, 1), r.Reason, r.PeakTemp, r.AvgLoadTemp is { } t ? Math.Round(t, 1) : null,
            r.FreqAvg is { } f ? Math.Round(f) : null, r.FreqDropPercent is { } d ? Math.Round(d, 1) : null,
            r.ThroughputAvg is { } x ? Math.Round(x, 1) : null, r.Errors, StressAnalyzer.Analyze(r).Grade.ToString()));
        JsonStore.Save(File, list.TakeLast(20).ToList());
    }

    public static void Clear() => JsonStore.Save(File, new List<StressHistoryEntry>());
}
