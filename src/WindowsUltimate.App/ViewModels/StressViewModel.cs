using System.Collections.ObjectModel;
using System.Windows.Input;
using WindowsUltimate.App.Dialogs;
using WindowsUltimate.App.Localization;
using WindowsUltimate.App.Mvvm;
using WindowsUltimate.App.Services;
using WindowsUltimate.Core.Benchmark;
using WindowsUltimate.Core.Infrastructure;

namespace WindowsUltimate.App.ViewModels;

public sealed record StressTile(string Label, string Value, string Caption, string Severity);
public sealed record StressFanRow(string Name, string Rpm, string Peak);
public sealed record StressAdviceRow(string Severity, string Glyph, string Title, string Detail);
public sealed record StressStatRow(string Label, string Value);
public sealed record StressSensorItem(string Name, string Value, string Severity);
public sealed record StressSensorGroup(string Hardware, IReadOnlyList<StressSensorItem> Items);
public sealed record StressHistoryRow(string When, string Grade, string Severity, string Details);

/// <summary>CPU stress test page: live gauges and charts during the run, then a verdict with concrete advice.</summary>
public sealed class StressViewModel : PageViewModel
{
    private readonly List<double> _temp = [], _freq = [], _work = [];
    private CancellationTokenSource? _cts;
    private StressOptions _options = new();
    private string _durationKey = "5", _limitKey = "90";
    private bool _running, _hasResult, _sensorsChecked;
    private string _phaseText = "", _timeText = "", _sensorStatus = "";
    private double _progress, _gauge, _gaugeMax = 105, _freqMax = 5000;
    private string _gaugeText = "—", _gaugeUnit = "", _gaugeLabel = "", _gaugeSeverity = "info";
    private SensorSource _source;
    private HardwareSensorState _hwState = HardwareSensorState.Starting;
    private string _sensorExplain = "";
    private System.Windows.Threading.DispatcherTimer? _sensorTimer;
    private bool _reading;
    private StressVerdict? _verdict;

    public StressViewModel()
    {
        StartCommand = new AsyncCommand(StartAsync, () => !_running);
        StopCommand = new RelayCommand(() => _cts?.Cancel(), () => _running);
        OpenPawnIoCommand = new RelayCommand(() => ProcessRunner.ShellOpen(HardwareSensors.PawnIoUrl));
        RestartAdminCommand = new RelayCommand(() =>
        {
            if (Elevation.RestartElevated()) System.Windows.Application.Current.Shutdown();
            else Notifier.Warning(Loc.Get("ElevationCancelled"));
        }, () => !_running);
        RecheckCommand = new AsyncCommand(CheckSensorsAsync, () => !_running);
        ClearHistoryCommand = new RelayCommand(() =>
        {
            if (!ConfirmDialog.Show(Loc.Get("Stress_ClearHistory"), Loc.Get("Stress_ClearHistoryMsg"), confirmText: Loc.Get("Delete"), danger: true)) return;
            StressHistory.Clear();
            LoadHistory();
        });
        ResetTiles();
    }

    public override string Key => "stress";

    public string DurationKey { get => _durationKey; set { if (Set(ref _durationKey, value)) OnPropertyChanged(nameof(PlanText)); } }
    public string LimitKey { get => _limitKey; set { if (Set(ref _limitKey, value)) OnPropertyChanged(nameof(PlanText)); } }
    public bool IsRunning { get => _running; private set { if (Set(ref _running, value)) { OnPropertyChanged(nameof(IsIdle)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsIdle => !_running;
    public string PhaseText { get => _phaseText; private set => Set(ref _phaseText, value); }
    public string TimeText { get => _timeText; private set => Set(ref _timeText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string PlanText => string.Format(Loc.Get("Stress_Plan"), Minutes, Environment.ProcessorCount, StressTest.InstructionSet, LimitKey);

    public double Gauge { get => _gauge; private set => Set(ref _gauge, value); }
    public double GaugeMax { get => _gaugeMax; private set => Set(ref _gaugeMax, value); }
    public string GaugeText { get => _gaugeText; private set => Set(ref _gaugeText, value); }
    public string GaugeUnit { get => _gaugeUnit; private set => Set(ref _gaugeUnit, value); }
    public string GaugeLabel { get => _gaugeLabel; private set => Set(ref _gaugeLabel, value); }
    public string GaugeSeverity { get => _gaugeSeverity; private set => Set(ref _gaugeSeverity, value); }

    public ObservableCollection<StressTile> Tiles { get; } = [];
    public ObservableCollection<StressFanRow> Fans { get; } = [];
    public IReadOnlyList<double> TempSeries => _temp.ToArray();
    public IReadOnlyList<double> FreqSeries => _freq.ToArray();
    public IReadOnlyList<double> WorkSeries => _work.ToArray();
    public double FreqMax { get => _freqMax; private set => Set(ref _freqMax, value); }
    /// <summary>One point per second for the whole run, so the chart fills from left to right.</summary>
    public int WorkCapacity => (int)_options.Duration.TotalSeconds + 1;
    public int ChartCapacity =>(int)(_options.IdleBaseline + _options.Duration + _options.Cooldown).TotalSeconds + 2;
    public bool HasTemperature => _source != SensorSource.None;
    public bool NoTemperature => _source == SensorSource.None && _sensorsChecked;
    public string SensorStatus { get => _sensorStatus; private set => Set(ref _sensorStatus, value); }
    public string SensorExplain { get => _sensorExplain; private set => Set(ref _sensorExplain, value); }
    public bool NeedsPawnIo => NoTemperature && _hwState == HardwareSensorState.NeedsPawnIo;
    public bool NeedsAdmin => NoTemperature && _hwState == HardwareSensorState.NeedsAdmin;
    public bool HasBuiltIn => _source == SensorSource.BuiltIn;
    public ObservableCollection<StressSensorGroup> AllSensors { get; } = [];

    public bool HasResult { get => _hasResult; private set => Set(ref _hasResult, value); }
    public string Headline => _verdict?.Headline ?? "";
    public string Summary => _verdict?.Summary ?? "";
    public string GradeText => _verdict is null ? "" : Loc.Get("Stress_Grade_" + _verdict.Grade);
    public string GradeSeverity => Severity(_verdict?.Grade);
    public string GradeGlyph => _verdict?.Grade switch
    {
        StressGrade.Excellent or StressGrade.Good => "",
        StressGrade.Warning => "",
        StressGrade.Critical => "",
        _ => "",
    };
    public ObservableCollection<StressAdviceRow> Advice { get; } = [];
    public ObservableCollection<StressStatRow> Stats { get; } = [];
    public ObservableCollection<StressHistoryRow> History { get; } = [];

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand OpenPawnIoCommand { get; }
    public ICommand RestartAdminCommand { get; }
    public ICommand RecheckCommand { get; }
    public ICommand ClearHistoryCommand { get; }

    private int Minutes => int.TryParse(DurationKey, out var m) ? m : 5;

    protected override async Task LoadAsync()
    {
        LoadHistory();
        await AppServices.SensorsTask;
        await CheckSensorsAsync();
    }

    public override void OnActivated()
    {
        _sensorTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _sensorTimer.Tick -= OnSensorTick;
        _sensorTimer.Tick += OnSensorTick;
        _sensorTimer.Start();
    }

    public override void OnDeactivated() => _sensorTimer?.Stop();

    private async void OnSensorTick(object? sender, EventArgs e)
    {
        if (HardwareSensors.Ready is not { } hw || _reading) return;
        _reading = true;
        try { await RefreshAllSensorsAsync(hw); }
        finally { _reading = false; }
    }

    private async Task RefreshAllSensorsAsync(HardwareSensors hw)
    {
        var all = await Task.Run(() => { hw.Read(); return hw.All; });
        string[] kinds = ["Temperature", "Fan", "Control", "Power", "Voltage", "Clock"];
        var groups = all.Where(v => kinds.Contains(v.Kind))
            .GroupBy(v => v.Hardware)
            .Select(g => new StressSensorGroup(g.Key, g.OrderBy(v => Array.IndexOf(kinds, v.Kind)).ThenBy(v => v.Name)
                .Select(v => new StressSensorItem(v.Name, Format(v), v.Kind switch { "Temperature" => v.Value >= 90 ? "bad" : v.Value >= 80 ? "warn" : "good", _ => "" }))
                .ToList()))
            .ToList();
        AllSensors.Clear();
        foreach (var g in groups) AllSensors.Add(g);
    }

    private static string Format(SensorValue v) => v.Unit switch
    {
        "V" => $"{v.Value:0.000} V",
        "MHz" => $"{v.Value:0} MHz",
        "RPM" => $"{v.Value:0} RPM",
        "°C" => $"{v.Value:0.0} °C",
        _ => $"{v.Value:0.#} {v.Unit}",
    };

    private async Task CheckSensorsAsync()
    {
        // Recheck: PawnIO may have been installed since the app started.
        if (HardwareSensors.CurrentState != HardwareSensorState.Ready) await HardwareSensors.StartAsync();
        _hwState = HardwareSensors.CurrentState;
        _source = await Task.Run(() => { using var s = new ThermalSensors(); return s.Source; });
        _sensorsChecked = true;
        SensorStatus = _source switch
        {
            SensorSource.BuiltIn => string.Format(Loc.Get("Stress_SensorBuiltIn"), HardwareSensors.Ready?.PawnIoVersion ?? "?"),
            SensorSource.LibreHardwareMonitor => Loc.Get("Stress_SensorLhm"),
            SensorSource.OpenHardwareMonitor => Loc.Get("Stress_SensorOhm"),
            SensorSource.AcpiThermalZone => Loc.Get("Stress_SensorAcpi"),
            _ when _hwState == HardwareSensorState.NeedsAdmin => Loc.Get("Stress_SensorNeedsAdmin"),
            _ => Loc.Get("Stress_SensorNone"),
        };
        SensorExplain = _hwState switch
        {
            HardwareSensorState.NeedsPawnIo => Loc.Get("Stress_ExplainPawnIo"),
            HardwareSensorState.NeedsAdmin => Loc.Get("Stress_ExplainAdmin"),
            HardwareSensorState.Failed => string.Format(Loc.Get("Stress_ExplainFailed"), HardwareSensors.LastError),
            _ => Loc.Get("Stress_SensorExplain"),
        };
        OnPropertiesChanged(nameof(HasTemperature), nameof(NoTemperature), nameof(NeedsPawnIo), nameof(NeedsAdmin), nameof(HasBuiltIn));
        if (HardwareSensors.Ready is { } hw) await RefreshAllSensorsAsync(hw);
        if (!IsRunning) ResetGauge();
    }

    private async Task StartAsync()
    {
        var laptop = IsOnBattery(out var onBattery);
        var details = new List<string> { Loc.Get("Stress_Confirm1"), Loc.Get("Stress_Confirm2"), Loc.Get("Stress_Confirm3") };
        if (_source == SensorSource.None) details.Add(Loc.Get("Stress_ConfirmNoSensor"));
        if (onBattery) details.Insert(0, Loc.Get("Stress_ConfirmBattery"));
        if (!ConfirmDialog.Show(Loc.Get("Stress_Start"), string.Format(Loc.Get("Stress_ConfirmMsg"), Minutes, LimitKey), details, Loc.Get("Stress_Start"), danger: onBattery))
            return;

        _options = new StressOptions
        {
            Duration = TimeSpan.FromMinutes(Minutes),
            TempLimitC = double.TryParse(LimitKey, out var l) ? l : 90,
        };
        OnPropertiesChanged(nameof(ChartCapacity), nameof(WorkCapacity));
        _temp.Clear(); _freq.Clear(); _work.Clear();
        Fans.Clear();
        HasResult = false;
        _verdict = null;
        IsRunning = true;
        PhaseText = Loc.Get("Stress_Phase_Preparing");
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<StressSample>(OnSample);
            var result = await StressTest.RunAsync(_options, laptop, progress, _cts.Token);
            ShowResult(result);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsRunning = false;
            Progress = 100;
            LoadHistory();
        }
    }

    private void OnSample(StressSample s)
    {
        if (s.Phase == StressPhase.Done) return;
        Progress = s.Fraction * 100;
        var total = (_options.IdleBaseline + _options.Duration + _options.Cooldown).TotalSeconds;
        PhaseText = Loc.Get("Stress_Phase_" + s.Phase);
        TimeText = string.Format(Loc.Get("Stress_Time"), Clock(s.Seconds), Clock(Math.Max(0, total - s.Seconds)));

        if (s.TempC is { } t) _temp.Add(t);
        _freq.Add(s.FreqMhz);
        if (s.Phase == StressPhase.Load) _work.Add(s.Throughput);
        FreqMax = Math.Max(FreqMax, Math.Ceiling(_freq.Max() / 500) * 500 + 250);
        OnPropertiesChanged(nameof(TempSeries), nameof(FreqSeries), nameof(WorkSeries));

        if (s.TempC is { } temp)
        {
            Gauge = temp; GaugeMax = 105;
            GaugeText = temp.ToString("0"); GaugeUnit = "°C"; GaugeLabel = Loc.Get("Stress_CpuTemp");
            GaugeSeverity = temp >= _options.TempLimitC - 5 ? "bad" : temp >= 80 ? "warn" : "good";
        }
        else
        {
            Gauge = s.FreqMhz; GaugeMax = FreqMax;
            GaugeText = (s.FreqMhz / 1000).ToString("0.00"); GaugeUnit = "GHz"; GaugeLabel = Loc.Get("Stress_EffectiveClock");
            GaugeSeverity = s.Limited ? "warn" : s.Phase == StressPhase.Load ? "good" : "info";
        }

        var peak = _temp.Count > 0 ? _temp.Max() : (double?)null;
        Tiles.Clear();
        Tiles.Add(new StressTile(Loc.Get("Stress_CpuTemp"), s.TempC is { } tc ? $"{tc:0} °C" : "—",
            s.TempC is null ? Loc.Get("Stress_NoSensorShort") : string.Format(Loc.Get("Stress_Peak"), $"{peak:0} °C"),
            s.TempC is null ? "info" : s.TempC >= 90 ? "bad" : s.TempC >= 80 ? "warn" : "good"));
        Tiles.Add(new StressTile(Loc.Get("Stress_EffectiveClock"), $"{s.FreqMhz / 1000:0.00} GHz",
            s.Limited ? Loc.Get("Stress_Limited") : Loc.Get("Stress_NotLimited"), s.Limited ? "warn" : "good"));
        Tiles.Add(new StressTile(Loc.Get("Stress_Throughput"), s.Phase == StressPhase.Load ? $"{s.Throughput:0}" : "—",
            string.Format(Loc.Get("Stress_Load"), $"{s.CpuLoad:0} %"), "info"));
        Tiles.Add(s.PowerW is { } w
            ? new StressTile(Loc.Get("Stress_Power"), $"{w:0} W", Loc.Get("Stress_Package"), "info")
            : new StressTile(Loc.Get("Stress_Errors"), s.Errors.ToString(), s.Errors == 0 ? Loc.Get("Stress_NoErrors") : Loc.Get("Stress_ErrorsFound"), s.Errors == 0 ? "good" : "bad"));

        if (s.Fans.Count > 0)
        {
            var peaks = Fans.ToDictionary(f => f.Name, f => double.TryParse(f.Peak.Split(' ')[0], out var p) ? p : 0);
            Fans.Clear();
            foreach (var f in s.Fans)
                Fans.Add(new StressFanRow(f.Name, $"{f.Rpm:0} RPM", $"{Math.Max(f.Rpm, peaks.GetValueOrDefault(f.Name)):0} RPM max"));
        }
    }

    private void ShowResult(StressResult r)
    {
        _verdict = StressAnalyzer.Analyze(r);
        Advice.Clear();
        foreach (var a in _verdict.Advice)
            Advice.Add(new StressAdviceRow(a.Level switch { AdviceLevel.Critical => "bad", AdviceLevel.Warning => "warn", AdviceLevel.Good => "good", _ => "info" },
                a.Level switch { AdviceLevel.Critical => "", AdviceLevel.Warning => "", AdviceLevel.Good => "", _ => "" },
                a.Title, a.Detail));

        Stats.Clear();
        string T(double? v, string unit, string f = "0") => v is { } x ? x.ToString(f) + unit : "—";
        Stats.Add(new(Loc.Get("Stress_StatLoad"), $"{Clock(r.LoadSeconds)} / {Clock(r.Planned.TotalSeconds)}"));
        Stats.Add(new(Loc.Get("Stress_StatReason"), Loc.Get("Stress_Reason_" + r.Reason)));
        Stats.Add(new(Loc.Get("Stress_StatTemp"), r.HasTemperature ? $"{T(r.IdleTemp, " °C")} → {T(r.AvgLoadTemp, " °C")} ({T(r.PeakTemp, " °C")} max)" : Loc.Get("Stress_NoSensorShort")));
        Stats.Add(new(Loc.Get("Stress_StatFreq"), $"{T(r.FreqStart / 1000, " GHz", "0.00")} → {T((r.FreqEnd ?? r.FreqAvg) / 1000, " GHz", "0.00")}"));
        Stats.Add(new(Loc.Get("Stress_StatLimited"), $"{r.LimitedShare * 100:0} %"));
        Stats.Add(new(Loc.Get("Stress_StatThroughput"), $"{T(r.ThroughputAvg, "")} ({(r.ThroughputDropPercent is { } d ? $"{-d:+0.0;−0.0;0} %" : "—")})"));
        if (r.PeakPowerW is { } pw) Stats.Add(new(Loc.Get("Stress_Power"), $"{pw:0} W max"));
        foreach (var (name, idle, max) in r.FanSummary()) Stats.Add(new(name, $"{idle:0} → {max:0} RPM"));
        Stats.Add(new(Loc.Get("Stress_StatErrors"), $"{r.Errors} / WHEA {r.HardwareErrorEvents}"));

        HasResult = true;
        PhaseText = Loc.Get("Stress_Phase_Done");
        OnPropertiesChanged(nameof(Headline), nameof(Summary), nameof(GradeText), nameof(GradeSeverity), nameof(GradeGlyph));
        if (r.Reason != StopReason.Cancelled) Notifier.Info(_verdict.Headline);
    }

    private void LoadHistory()
    {
        History.Clear();
        foreach (var h in StressHistory.Load().OrderByDescending(h => h.Time))
        {
            var grade = Enum.TryParse<StressGrade>(h.Grade, out var g) ? g : StressGrade.Incomplete;
            var temp = h.PeakTemp is { } p ? $"{p:0} °C max · " : "";
            var freq = h.FreqAvg is { } f ? $"{f / 1000:0.00} GHz" : "";
            var drop = h.FreqDropPercent is { } d ? $" ({-d:+0.#;−0.#;0} %)" : "";
            History.Add(new StressHistoryRow(h.Time.ToString("g"), Loc.Get("Stress_Grade_" + grade), Severity(grade),
                $"{h.Minutes:0.#} min · {temp}{freq}{drop} · {h.Errors} {Loc.Get("Stress_ErrorsWord")}"));
        }
    }

    private void ResetTiles()
    {
        Tiles.Clear();
        Tiles.Add(new StressTile(Loc.Get("Stress_CpuTemp"), "—", "", "info"));
        Tiles.Add(new StressTile(Loc.Get("Stress_EffectiveClock"), "—", "", "info"));
        Tiles.Add(new StressTile(Loc.Get("Stress_Throughput"), "—", "", "info"));
        Tiles.Add(new StressTile(Loc.Get("Stress_Errors"), "—", "", "info"));
        ResetGauge();
        PhaseText = Loc.Get("Stress_Ready");
    }

    private void ResetGauge()
    {
        Gauge = 0;
        GaugeText = "—";
        GaugeUnit = HasTemperature ? "°C" : "GHz";
        GaugeLabel = HasTemperature ? Loc.Get("Stress_CpuTemp") : Loc.Get("Stress_EffectiveClock");
        GaugeSeverity = "info";
    }

    private static string Severity(StressGrade? g) => g switch
    {
        StressGrade.Excellent or StressGrade.Good => "good",
        StressGrade.Warning => "warn",
        StressGrade.Critical => "bad",
        _ => "info",
    };

    private static string Clock(double seconds) => TimeSpan.FromSeconds(Math.Round(seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private static bool IsOnBattery(out bool onBattery)
    {
        var (laptop, battery) = StressTest.PowerSource();
        onBattery = battery;
        return laptop;
    }
}
