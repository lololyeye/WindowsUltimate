using WindowsUltimate.Core.Infrastructure;

namespace WindowsUltimate.Core.Benchmark;

public enum StressGrade { Excellent, Good, Warning, Critical, Incomplete }
public enum AdviceLevel { Good, Info, Warning, Critical }

public sealed record StressAdvice(AdviceLevel Level, string Title, string Detail);

public sealed record StressVerdict(StressGrade Grade, string Headline, string Summary, IReadOnlyList<StressAdvice> Advice);

/// <summary>
/// Turns a stress-test run into a verdict and concrete advice. Every rule is based on what was actually measured;
/// when a measurement is missing (no temperature sensor, test too short) the advice says so instead of guessing.
/// Thresholds follow the manufacturers' published limits: Intel and AMD desktop CPUs throttle around 95–100 °C
/// (Tjmax / Tctl max), and a sustained 80–85 °C under an all-core synthetic load is normal for a good air cooler.
/// </summary>
public static class StressAnalyzer
{
    public static StressVerdict Analyze(StressResult r)
    {
        var advice = new List<StressAdvice>();
        var severity = AdviceLevel.Good;
        void Add(AdviceLevel level, string title, string detail)
        {
            advice.Add(new StressAdvice(level, title, detail));
            if (level > severity) severity = level;
        }

        // 1. Stability: a wrong result is the most serious finding there is.
        if (r.Errors > 0)
            Add(AdviceLevel.Critical, L.T("The CPU produced calculation errors"),
                L.F("{0} work blocks returned a wrong result. A stable CPU never does this: the system is unstable under load. " +
                    "First restore default settings in the BIOS (disable overclocking, PBO/Curve Optimizer, undervolting and, to test, XMP/EXPO), " +
                    "update the BIOS, then run the test again. If errors persist at default settings, test the RAM (Windows Memory Diagnostic or MemTest86) " +
                    "and the power supply; if those pass, the CPU itself is likely faulty and should go back under warranty.", r.Errors));
        if (r.HardwareErrorEvents > 0)
            Add(AdviceLevel.Critical, L.T("Windows logged hardware errors during the test"),
                L.F("{0} WHEA hardware error event(s) were recorded in the System log while the test ran. These are errors the CPU, cache or memory " +
                    "detected and corrected — a sign of instability before it causes crashes. Same steps: default BIOS settings, BIOS update, RAM test.", r.HardwareErrorEvents));

        // 2. Temperature
        if (r.HasTemperature && r.PeakTemp is { } peak)
        {
            var avg = r.AvgLoadTemp ?? peak;
            if (r.Reason == StopReason.TemperatureLimit)
                Add(AdviceLevel.Critical, L.T("The temperature limit was reached"),
                    L.F("The CPU reached {0:0} °C and the test stopped the load for safety. The cooling cannot keep up with a full load: " +
                        "check that the cooler is firmly mounted and its fan spins, clean the dust from the heatsink and filters, " +
                        "replace the thermal paste, and if the cooler is a small stock model, consider a better tower cooler or an AIO.", peak));
            else if (peak >= 90)
                Add(AdviceLevel.Warning, L.T("The CPU runs very hot under load"),
                    L.F("Peak {0:0} °C, average {1:0} °C. That is close to the point where the CPU slows itself down to protect itself. " +
                        "Clean the dust, check the case airflow (intake at the front, exhaust at the back and top), and consider new thermal paste " +
                        "or a more capable cooler.", peak, avg));
            else if (peak >= 80)
                Add(AdviceLevel.Info, L.T("Warm but within limits"),
                    L.F("Peak {0:0} °C, average {1:0} °C. Acceptable for a full synthetic load, which is harsher than games. " +
                        "There is still headroom; better case airflow or a quieter, larger cooler would lower it if you want.", peak, avg));
            else
                Add(AdviceLevel.Good, L.T("Temperatures are excellent"),
                    L.F("Peak {0:0} °C, average {1:0} °C under full load. The cooling is doing its job well.", peak, avg));

            if (r.EarlyRise is { } rise && rise >= 25 && peak >= 85)
                Add(AdviceLevel.Warning, L.T("Temperature jumps almost instantly"),
                    L.F("The CPU gained {0:0} °C in the first 5 seconds of load. Such a fast jump usually means poor contact between the CPU and the cooler: " +
                        "dried-out or badly spread thermal paste, or a cooler that is not seated evenly. Redoing the thermal paste and remounting " +
                        "the cooler often fixes it.", rise));
            if (r.IdleTemp is { } idle && idle >= 60)
                Add(AdviceLevel.Warning, L.T("High temperature at rest"),
                    L.F("{0:0} °C before the load started. At rest a desktop CPU normally sits around 30–50 °C. Check for dust, a stopped fan, " +
                        "or a program using the CPU in the background (Task Manager).", idle));
            if (r.EndOfCooldownTemp is { } cool && r.IdleTemp is { } baseIdle && cool - baseIdle >= 15)
                Add(AdviceLevel.Info, L.T("Slow to cool down"),
                    L.F("30 seconds after the load stopped the CPU was still {0:0} °C above its idle temperature. Heat is not leaving the case quickly: " +
                        "add or reposition case fans, or check that the cooler's fan speeds up and slows down normally.", cool - baseIdle));
        }
        else
        {
            Add(AdviceLevel.Info, L.T("CPU temperature could not be read"),
                L.T("On most desktop PCs the CPU temperature and fan speeds are only reachable through a kernel driver, which Windows Ultimate never " +
                    "installs by itself. The verdict is therefore based on clock speed, throttling flags, throughput and calculation errors. " +
                    "To get temperatures and fan speeds, install the signed PawnIO driver from its official site and run Windows Ultimate as administrator: " +
                    "the built-in sensors then read everything automatically."));
        }

        // 3. Frequency and throttling
        if (r.FreqDropPercent is { } drop && drop >= 10)
            Add(AdviceLevel.Warning, L.T("Clock speed dropped during the test"),
                L.F("The CPU started at {0:0} MHz and ended at {1:0} MHz (−{2:0} %). It slowed down as it heated up — thermal or power throttling. " +
                    "Better cooling (paste, cooler, airflow) usually restores the speed.", r.FreqStart, r.FreqEnd, drop));
        if (r.LimitedShare >= 0.25)
            Add(AdviceLevel.Warning, L.T("Windows reported the CPU as limited"),
                L.F("During {0:0} % of the load, Windows' performance-limit counters showed that something held the CPU back (temperature, power or current limit). " +
                    "On a laptop this is often the power mode: plug it in and choose Best performance. On a desktop, check cooling and the BIOS power limits.", r.LimitedShare * 100));
        if (r.FreqAvg is { } fa && r.BaseMhz > 0 && fa < r.BaseMhz * 0.9)
            Add(AdviceLevel.Warning, L.T("Below base clock under load"),
                L.F("Average {0:0} MHz under load against a base clock of {1:0} MHz. A healthy CPU stays at or above its base clock under full load. " +
                    "Check the Windows power plan (Balanced or High performance, not Power saver), the laptop power mode, and the cooling.", fa, r.BaseMhz));
        if (r.ThroughputDropPercent is { } tdrop && tdrop >= 10)
            Add(AdviceLevel.Warning, L.T("Performance fell over time"),
                L.F("The amount of work done per second fell by {0:0} % between the start and the end of the test. The CPU cannot sustain its speed: " +
                    "this is what you would feel as stutter in long gaming or rendering sessions.", tdrop));
        else if (r.FreqDropPercent is { } d2 && d2 < 5 && r.ThroughputDropPercent is { } t2 && t2 < 5 && r.Errors == 0)
            Add(AdviceLevel.Good, L.T("Performance stayed steady"),
                L.T("Clock speed and throughput held from start to finish: no measurable throttling."));
        if (r.AvgLoad > 0 && r.AvgLoad < 85)
            Add(AdviceLevel.Info, L.T("The CPU was not fully loaded"),
                L.F("Average load {0:0} %. Other programs or Windows limits may have taken part of the CPU; close heavy applications and run the test again for a cleaner result.", r.AvgLoad));

        // 4. Fans
        if (r.HasFans)
        {
            var hot = r.PeakTemp is >= 80;
            foreach (var (name, idleRpm, maxRpm) in r.FanSummary())
            {
                // Headers that never reported a speed are hidden upstream; a fan at 0 under load either stopped
                // (it spun at rest) or is the CPU fan.
                if (maxRpm == 0 && (idleRpm > 0 || name.Contains("CPU", StringComparison.OrdinalIgnoreCase)))
                    Add(AdviceLevel.Critical, L.F("Fan \"{0}\" did not spin", name),
                        L.T("It reported 0 RPM under load. Check that it is plugged into the right header, that nothing blocks it, and that it is not set to stop in the BIOS. " +
                            "A dead CPU fan must be replaced before using the PC under load."));
                else if (maxRpm > 0 && hot && maxRpm <= idleRpm * 1.1)
                    Add(AdviceLevel.Warning, L.F("Fan \"{0}\" did not speed up", name),
                        L.F("It stayed around {0:0} RPM while the CPU was hot. Its BIOS fan curve is probably flat or set to silent: raise it in the BIOS (Q-Fan, Smart Fan…).", maxRpm));
            }
        }

        // 5. Test length and completeness
        if (r.Reason == StopReason.Cancelled && r.LoadSeconds < 30)
            return new StressVerdict(StressGrade.Incomplete, L.T("Test stopped too early"),
                L.T("The load ran for too short a time to draw conclusions. Run it again and let it finish."), advice);
        if (r.LoadSeconds < 5 * 60 && r.Reason is StopReason.Completed or StopReason.Cancelled)
            Add(AdviceLevel.Info, L.T("Run a longer test for a full verdict"),
                L.T("Coolers and cases take several minutes to heat through. A 10-minute run shows whether temperatures and clocks keep holding once everything is warm."));
        if (r.IsLaptop)
            Add(AdviceLevel.Info, L.T("Laptop"),
                L.T("Laptops are designed to run hotter and to trade speed for temperature. Use it on a hard, flat surface; a cooling pad and a cleaning of the vents help. Changing the cooler is not possible on a laptop, but a service can replace the thermal paste."));

        var grade = severity switch
        {
            AdviceLevel.Critical => StressGrade.Critical,
            AdviceLevel.Warning => StressGrade.Warning,
            _ when r.HasTemperature && r.PeakTemp < 80 && (r.FreqDropPercent ?? 0) < 5 => StressGrade.Excellent,
            _ => StressGrade.Good,
        };
        var (headline, summary) = grade switch
        {
            StressGrade.Excellent => (L.T("Your CPU holds perfectly"), L.T("Stable, cool and at full speed from start to finish.")),
            StressGrade.Good => (L.T("Your CPU holds"), L.T("Stable under full load with no calculation errors. See the details below.")),
            StressGrade.Warning => (L.T("Your CPU holds, but with limits"), L.T("No crash, but the cooling or the settings hold it back. The advice below says what to improve first.")),
            _ => (L.T("Your CPU does not hold the load"), L.T("The test found a serious problem. Fix it before long gaming or work sessions.")),
        };
        // Order: most serious first, positive notes last.
        var ordered = advice.OrderByDescending(a => a.Level == AdviceLevel.Good ? -1 : (int)a.Level).ToList();
        return new StressVerdict(grade, headline, summary, ordered);
    }
}
