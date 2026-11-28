using WindowsUltimate.Core.Infrastructure;

namespace WindowsUltimate.Core.Benchmark;

public sealed record FanReading(string Name, double Rpm);

/// <summary>One reading of the thermal sensors Windows Ultimate can access without installing a driver.</summary>
public sealed record SensorReading(double? CpuTempC, double? CpuPowerW, IReadOnlyList<FanReading> Fans);

public enum SensorSource { None, AcpiThermalZone, LibreHardwareMonitor, OpenHardwareMonitor, BuiltIn }

/// <summary>
/// CPU temperature, package power and fan speeds. Windows has no driver-free API for these on most desktops: the
/// sensors sit behind the CPU's internal registers and the motherboard's Super I/O chip, which only a kernel driver
/// can read. Windows Ultimate never installs such a driver. It reads, in order:
/// LibreHardwareMonitor or OpenHardwareMonitor through their WMI provider when the user runs them, then the ACPI
/// thermal zone that some PCs (mostly laptops) expose. Otherwise temperature and fans are reported as unavailable.
/// </summary>
public sealed class ThermalSensors : IDisposable
{
    private const string ThermalZone = @"\Thermal Zone Information(*)\High Precision Temperature";
    private readonly PdhQuery _pdh = new();

    public ThermalSensors()
    {
        _pdh.Add(ThermalZone);
        _pdh.Collect();
        Source = Detect();
    }

    public SensorSource Source { get; private set; }
    public bool HasTemperature => Source != SensorSource.None;
    public bool HasFans { get; private set; }

    public static string Scope(SensorSource s) => s == SensorSource.OpenHardwareMonitor ? @"root\OpenHardwareMonitor" : @"root\LibreHardwareMonitor";

    private SensorSource Detect()
    {
        // Built-in reader first (PawnIO + administrator); it must have been started with HardwareSensors.StartAsync.
        if (HardwareSensors.Ready is { } hw && hw.Read().CpuTempC is not null)
        {
            HasFans = hw.Read().Fans.Count > 0;
            return SensorSource.BuiltIn;
        }
        foreach (var s in new[] { SensorSource.LibreHardwareMonitor, SensorSource.OpenHardwareMonitor })
        {
            var rows = Wmi.TryQuery("SELECT SensorType, Identifier FROM Sensor", Scope(s), TimeSpan.FromSeconds(3));
            if (rows.Any(r => r.Str("SensorType") == "Temperature" && IsCpu(r.Str("Identifier"))))
            {
                HasFans = rows.Any(r => r.Str("SensorType") == "Fan");
                return s;
            }
        }
        return _pdh.Array(ThermalZone).Count > 0 ? SensorSource.AcpiThermalZone : SensorSource.None;
    }

    private static bool IsCpu(string id) => id.Contains("cpu", StringComparison.OrdinalIgnoreCase);

    public SensorReading Read()
    {
        if (Source == SensorSource.BuiltIn && HardwareSensors.Ready is { } hw)
        {
            var r = hw.Read();
            HasFans = r.Fans.Count > 0;
            return r;
        }
        if (Source is SensorSource.LibreHardwareMonitor or SensorSource.OpenHardwareMonitor)
        {
            var rows = Wmi.TryQuery("SELECT Name, SensorType, Identifier, Value FROM Sensor", Scope(Source), TimeSpan.FromSeconds(2));
            double Value(Dictionary<string, object?> r) => r.TryGetValue("Value", out var v) && v is not null ? Convert.ToDouble(v) : double.NaN;

            var temps = rows.Where(r => r.Str("SensorType") == "Temperature" && IsCpu(r.Str("Identifier")))
                .Select(r => (Name: r.Str("Name"), V: Value(r))).Where(t => t.V is > 0 and < 150).ToList();
            // Package / Tctl is what the CPU itself regulates on; fall back to the hottest core.
            string[] preferred = ["CPU Package", "Core (Tctl/Tdie)", "Core (Tctl)", "Tctl/Tdie", "Core Max", "CPU Core"];
            double? temp = null;
            foreach (var p in preferred)
            {
                var match = temps.FindIndex(t => t.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
                if (match >= 0) { temp = temps[match].V; break; }
            }
            temp ??= temps.Count > 0 ? temps.Max(t => t.V) : null;

            var power = rows.Where(r => r.Str("SensorType") == "Power" && IsCpu(r.Str("Identifier")))
                .Select(r => (Name: r.Str("Name"), V: Value(r))).Where(t => t.V is > 0 and < 1000).ToList();
            var package = power.FindIndex(p => p.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
            double? watts = package >= 0 ? power[package].V : power.Count > 0 ? power.Max(p => p.V) : null;

            var fans = rows.Where(r => r.Str("SensorType") == "Fan")
                .Select(r => new FanReading(r.Str("Name"), Math.Round(Value(r))))
                .Where(f => !double.IsNaN(f.Rpm) && f.Rpm >= 0 && f.Rpm < 20000).ToList();
            HasFans = fans.Count > 0;
            return new SensorReading(temp is { } t ? Math.Round(t, 1) : null, watts is { } pw ? Math.Round(pw, 1) : null, fans);
        }
        if (Source == SensorSource.AcpiThermalZone)
        {
            _pdh.Collect();
            var zones = _pdh.Array(ThermalZone);
            // High Precision Temperature is in tenths of a kelvin.
            double? t = zones.Count > 0 ? Math.Round(zones.Max(z => z.Value) / 10.0 - 273.15, 1) : null;
            return new SensorReading(t is > 0 and < 150 ? t : null, null, []);
        }
        return new SensorReading(null, null, []);
    }

    public void Dispose() => _pdh.Dispose();
}
