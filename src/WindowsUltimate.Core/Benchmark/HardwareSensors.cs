using LibreHardwareMonitor.Hardware;
using WindowsUltimate.Core.Infrastructure;

namespace WindowsUltimate.Core.Benchmark;

public enum HardwareSensorState { Starting, Ready, NeedsAdmin, NeedsPawnIo, Failed }

/// <summary>One sensor value for the "all sensors" view.</summary>
public sealed record SensorValue(string Hardware, string Name, string Kind, double Value, string Unit);

/// <summary>
/// Built-in hardware sensors (CPU temperature, package power, voltages, every fan header) through LibreHardwareMonitorLib
/// (MPL-2.0). The library reaches the CPU's internal registers and the motherboard's Super I/O chip through the
/// PawnIO driver: a signed driver that only runs small, audited modules, unlike the old WinRing0 driver that exposes
/// raw physical memory and port access. Windows Ultimate never installs PawnIO itself: the user installs it from its
/// official site. Reading also needs administrator rights. Without either, this class reports why and returns nothing,
/// and the app falls back to the driver-free sources.
/// Only CPU, motherboard and fan/AIO controllers are opened; storage, memory, network and GPUs are left alone
/// (the GPU is already read through NVML) so that nothing unnecessary is touched.
/// </summary>
public sealed class HardwareSensors : IDisposable
{
    public const string PawnIoUrl = "https://pawnio.eu/";
    private static readonly Lock Gate = new();
    private static HardwareSensors? _shared;
    private static Task? _starting;

    private readonly Lock _lock = new();
    private readonly Computer? _computer;
    private readonly HashSet<string> _fansSeen = [];
    private DateTime _lastRead = DateTime.MinValue;
    private SensorReading _last = new(null, null, []);
    private IReadOnlyList<SensorValue> _all = [];

    private HardwareSensors(HardwareSensorState state, Computer? computer, string? error = null)
    {
        State = state;
        _computer = computer;
        Error = error;
    }

    public HardwareSensorState State { get; }
    public string? Error { get; }
    public string? PawnIoVersion { get; private init; }

    /// <summary>Current state without opening anything (Starting until <see cref="StartAsync"/> has finished).</summary>
    public static HardwareSensorState CurrentState => _shared?.State ?? HardwareSensorState.Starting;

    public static string? LastError => _shared?.Error;

    /// <summary>The shared instance once it is ready, or null.</summary>
    public static HardwareSensors? Ready => _shared is { State: HardwareSensorState.Ready } s ? s : null;

    public static bool IsPawnIoInstalled()
    {
        try { return LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled; }
        catch { return false; }
    }

    /// <summary>Opens the sensors once per process (about 1–3 s). Safe to call many times.</summary>
    public static Task StartAsync()
    {
        lock (Gate)
        {
            if (_shared is { State: HardwareSensorState.Ready }) return Task.CompletedTask;
            if (_starting is { IsCompleted: false }) return _starting;
            return _starting = Task.Run(() =>
            {
                var s = Open();
                lock (Gate)
                {
                    _shared?.Dispose();
                    _shared = s;
                }
            });
        }
    }

    private static HardwareSensors Open()
    {
        if (!IsPawnIoInstalled()) return new HardwareSensors(HardwareSensorState.NeedsPawnIo, null);
        if (!Elevation.IsElevated) return new HardwareSensors(HardwareSensorState.NeedsAdmin, null);
        try
        {
            var computer = new Computer { IsCpuEnabled = true, IsMotherboardEnabled = true, IsControllerEnabled = true };
            computer.Open();
            string? version = null;
            try { version = LibreHardwareMonitor.PawnIo.PawnIo.Version?.ToString(); } catch { }
            var s = new HardwareSensors(HardwareSensorState.Ready, computer) { PawnIoVersion = version };
            var first = s.Read();
            Log.Info($"Hardware sensors ready (PawnIO {version ?? "?"}): CPU temp {first.CpuTempC?.ToString() ?? "n/a"} °C, {first.Fans.Count} fan(s), " +
                     $"hardware: {string.Join(", ", computer.Hardware.Select(h => h.HardwareType + " " + h.Name))}");
            return s;
        }
        catch (Exception ex)
        {
            Log.Warn("Hardware sensors could not be opened: " + ex.Message);
            return new HardwareSensors(HardwareSensorState.Failed, null, ex.Message);
        }
    }

    /// <summary>All sensors of the last read (temperatures, power, voltages, fans, loads), for display.</summary>
    public IReadOnlyList<SensorValue> All { get { lock (_lock) return _all; } }

    /// <summary>Reads every sensor; calls closer than 0.8 s apart return the cached reading.</summary>
    public SensorReading Read()
    {
        if (_computer is null) return _last;
        lock (_lock)
        {
            if ((DateTime.UtcNow - _lastRead).TotalMilliseconds < 800) return _last;
            _lastRead = DateTime.UtcNow;
            var sensors = new List<ISensor>();
            try
            {
                foreach (var hw in _computer.Hardware) Collect(hw, sensors);
            }
            catch (Exception ex)
            {
                Log.Warn("Hardware sensor read failed: " + ex.Message);
                return _last;
            }

            var cpuTemps = sensors.Where(s => s.SensorType == SensorType.Temperature && s.Hardware.HardwareType == HardwareType.Cpu && s.Value is > 0 and < 150).ToList();
            double? temp = null;
            // Package / Tctl is the value the CPU regulates on; otherwise the hottest core.
            foreach (var name in new[] { "CPU Package", "Core (Tctl/Tdie)", "Core (Tctl)", "Core (Tdie)", "Core Max", "CPU Cores" })
                if (cpuTemps.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } match) { temp = match.Value; break; }
            temp ??= cpuTemps.Count > 0 ? cpuTemps.Max(s => (double)s.Value!.Value) : null;

            var cpuPower = sensors.Where(s => s.SensorType == SensorType.Power && s.Hardware.HardwareType == HardwareType.Cpu && s.Value is > 0 and < 1000).ToList();
            double? watts = (cpuPower.FirstOrDefault(s => s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)) ?? cpuPower.FirstOrDefault())?.Value;

            // Fan headers that have never spun are usually empty: they are hidden until they report a speed.
            var fans = new List<FanReading>();
            foreach (var f in sensors.Where(s => s.SensorType == SensorType.Fan && s.Value is >= 0 and < 20000))
            {
                var key = f.Identifier.ToString();
                if (f.Value > 0) _fansSeen.Add(key);
                if (_fansSeen.Contains(key)) fans.Add(new FanReading(FanName(f), Math.Round(f.Value!.Value)));
            }

            _all = sensors.Where(s => s.Value is { } v && !float.IsNaN(v) && Unit(s.SensorType) is not null
                                      && (s.SensorType != SensorType.Fan || _fansSeen.Contains(s.Identifier.ToString())))
                .Select(s => new SensorValue(s.Hardware.Name, s.Name, s.SensorType.ToString(), Math.Round(s.Value!.Value, s.SensorType == SensorType.Voltage ? 3 : 1), Unit(s.SensorType)!))
                .ToList();
            _last = new SensorReading(temp is { } t ? Math.Round(t, 1) : null, watts is { } w ? Math.Round(w, 1) : null, fans);
            return _last;
        }
    }

    private static void Collect(IHardware hw, List<ISensor> into)
    {
        hw.Update();
        into.AddRange(hw.Sensors);
        foreach (var sub in hw.SubHardware) Collect(sub, into);
    }

    private static string FanName(ISensor f) =>
        f.Hardware.HardwareType is HardwareType.SuperIO or HardwareType.Motherboard ? f.Name : $"{f.Hardware.Name} · {f.Name}";

    private static string? Unit(SensorType t) => t switch
    {
        SensorType.Temperature => "°C",
        SensorType.Fan => "RPM",
        SensorType.Power => "W",
        SensorType.Voltage => "V",
        SensorType.Clock => "MHz",
        SensorType.Load => "%",
        SensorType.Control => "%",
        _ => null,
    };

    public void Dispose()
    {
        lock (_lock)
        {
            try { _computer?.Close(); } catch { }
        }
    }

    /// <summary>Closes the driver handles on exit.</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            _shared?.Dispose();
            _shared = null;
        }
    }
}
