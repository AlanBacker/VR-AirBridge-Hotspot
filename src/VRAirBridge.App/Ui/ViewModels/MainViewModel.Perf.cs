using System.Windows.Input;
using VRAirBridge.Core;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Logging;
using VRAirBridge.Core.Settings;

namespace VRAirBridge.App.Ui.ViewModels;

/// <summary>
/// The "Performance" section: driver tweaks (switched here, written to the adapter's driver with "Apply") and the
/// latency test. The options that can break radio rules sit behind one switch that asks for the user's consent.
/// </summary>
public sealed partial class MainViewModel
{
    public SectionVm SecPerf { get; private set; } = null!;

    private bool _perfBeamforming, _perfRisk, _perfNoPowerLimit, _perfNoAdaptivity, _perfDfs;
    private bool _perfBusy;
    private ICommand? _perfApply, _latencyRun;

    private static SectionVm NewPerfSection() => new("perf", new[]
    {
        "ui.sec.perf", "ui.perf.beamforming", "ui.perf.risk", "ui.perf.noPowerLimit", "ui.perf.noAdaptivity", "ui.perf.dfs", "ui.perf.latency",
    });

    private bool SetPerf(ref bool field, bool value, string name)
    {
        if (!Set(ref field, value, name)) return false;
        OnPropertyChanged(nameof(PerfDirty));
        OnPropertyChanged(nameof(CanApplyPerf));
        return true;
    }

    public bool PerfBeamforming { get => _perfBeamforming; set => SetPerf(ref _perfBeamforming, value, nameof(PerfBeamforming)); }
    public bool PerfNoPowerLimit { get => _perfNoPowerLimit; set => SetPerf(ref _perfNoPowerLimit, value, nameof(PerfNoPowerLimit)); }
    public bool PerfNoAdaptivity { get => _perfNoAdaptivity; set => SetPerf(ref _perfNoAdaptivity, value, nameof(PerfNoAdaptivity)); }
    public bool PerfDfs { get => _perfDfs; set => SetPerf(ref _perfDfs, value, nameof(PerfDfs)); }

    /// <summary>"Experimental options": switching it on asks first; the options below it show only while it is on.</summary>
    public bool PerfRisk
    {
        get => _perfRisk;
        set
        {
            if (!SetPerf(ref _perfRisk, value, nameof(PerfRisk)) || _quiet || !value) return;
            if (_s.Tweaks.RiskAccepted) return;   // accepted before: no second question
            Later(() => _ = ConfirmRiskAsync());
        }
    }

    private async Task ConfirmRiskAsync()
    {
        var d = new DialogVm(Loc.T("ui.perf.risk"), Loc.T("ui.perf.riskConfirm"), DialogKind.Warning, new[]
        {
            new DialogButtonVm(Loc.T("ui.perf.riskEnable"), DialogVm.Yes, danger: true),
            new DialogButtonVm(Loc.T("dialog.cancel"), DialogVm.No, primary: true),
        }, DialogVm.No);
        if (await Show(d) != DialogVm.Yes) Quietly(() => PerfRisk = false);
    }

    private TweakSettings PerfFromUi()
    {
        var t = _s.Tweaks.Copy();
        t.Beamforming = _perfBeamforming;
        t.RiskAccepted = _perfRisk;
        t.NoPowerLimit = _perfNoPowerLimit;
        t.NoAdaptivity = _perfNoAdaptivity;
        t.Dfs = _perfDfs;
        return t;
    }

    private void LoadPerf()
    {
        var t = _s.Tweaks;
        Quietly(() =>
        {
            PerfBeamforming = t.Beamforming;
            PerfRisk = t.RiskAccepted;
            PerfNoPowerLimit = t.NoPowerLimit;
            PerfNoAdaptivity = t.NoAdaptivity;
            PerfDfs = t.Dfs;
        });
        OnPropertyChanged(nameof(PerfDirty));
        OnPropertyChanged(nameof(CanApplyPerf));
    }

    /// <summary>What is switched here differs from what is saved.</summary>
    public bool PerfDirty => !PerfFromUi().Same(_s.Tweaks);
    public bool CanApplyPerf => PerfDirty && CanOps && !_perfBusy;
    public ICommand PerfApplyCommand => _perfApply ??= new RelayCommand(() => _ = ApplyPerfAsync());

    private async Task ApplyPerfAsync()
    {
        if (_perfBusy || !Live || !PerfDirty) return;
        if (!RequireAdmin(Loc.T("tweak.title"))) return;
        _perfBusy = true;
        OnPropertyChanged(nameof(CanApplyPerf));
        try
        {
            var t = PerfFromUi();
            await RunUiOpAsync(async () =>
            {
                var (ok, msg) = await _wd!.SetTweaksAsync(t);
                Logger.Write(ok ? LogLevel.Ok : LogLevel.Warn, msg.Replace("\n", " "));
                if (!ok) Info(msg, DialogKind.Warning);
                else Toasts.Show(msg, Tone.Good);
            });
        }
        finally
        {
            _perfBusy = false;
            LoadPerf();
            Quietly(() => FillDirectChannels(_s.Channel.Direct));   // the radar channels come and go with their option
        }
    }

    /// <summary>Screenshots: the question asked before the experimental options are switched on.</summary>
    internal void ShowMockRiskConfirm()
    {
        Quietly(() => PerfRisk = true);
        _ = ConfirmRiskAsync();
    }

    /// <summary>Screenshots: a latency result as a test would leave it.</summary>
    internal void SetMockLatency(double average, double jitter, double max, double loss = 0, bool idle = false)
    {
        LatencyText = Loc.T("ui.perf.latencyResult", average.ToString("0.0"), jitter.ToString("0.0"), max.ToString("0.0"), loss.ToString("0.#"))
                      + (idle ? "\n" + Loc.T("ui.perf.latencyIdle") : "");
        LatencyTone = idle ? Tone.Normal : Tone.Good;
    }

    // ------------------------------------------------------------------ latency test

    private bool _latencyBusy;
    private string _latencyText = "";
    private Tone _latencyTone = Tone.Dim;
    private CancellationTokenSource? _latencyCts;

    public string LatencyText { get => _latencyText; private set => Set(ref _latencyText, value); }
    public Tone LatencyTone { get => _latencyTone; private set => Set(ref _latencyTone, value); }
    public bool LatencyBusy { get => _latencyBusy; private set { if (Set(ref _latencyBusy, value)) OnPropertyChanged(nameof(CanLatency)); } }
    public bool CanLatency => !_latencyBusy;
    public ICommand LatencyCommand => _latencyRun ??= new RelayCommand(() => _ = RunLatencyAsync());

    private async Task RunLatencyAsync()
    {
        if (_latencyBusy || !Live) return;
        LatencyBusy = true;
        LatencyTone = Tone.Dim;
        const int count = 200;
        _latencyCts = new CancellationTokenSource();
        try
        {
            LatencyText = Loc.T("ui.perf.latencyRunning", 0);
            var progress = new Progress<int>(n => { if (_latencyBusy) LatencyText = Loc.T("ui.perf.latencyRunning", n * 100 / count); });
            var r = await _wd!.TestLatencyAsync(null, count, progress, _latencyCts.Token);
            if (r == null) LatencyText = Loc.T("ui.perf.latencyNoDevice");
            else if (!r.Value.Result.Any) { LatencyText = Loc.T("ui.perf.latencyNoReply"); LatencyTone = Tone.Warn; }
            else
            {
                var x = r.Value.Result;
                // an idle device answers late (its Wi-Fi sleeps): say so instead of warning
                bool idleHigh = x.Poor && r.Value.Idle;
                LatencyText = Loc.T("ui.perf.latencyResult", x.Average.ToString("0.0"), x.Jitter.ToString("0.0"), x.Max.ToString("0.0"), x.LossPercent.ToString("0.#"))
                              + (idleHigh ? "\n" + Loc.T("ui.perf.latencyIdle") : "");
                LatencyTone = idleHigh ? Tone.Normal : x.Poor ? Tone.Warn : Tone.Good;
            }
        }
        catch (OperationCanceledException) { LatencyText = ""; }
        catch (Exception ex) { LatencyText = Loc.T("ui.opFailed", ex.Message); LatencyTone = Tone.Warn; }
        finally
        {
            LatencyBusy = false;
            _latencyCts?.Dispose();
            _latencyCts = null;
        }
    }
}
