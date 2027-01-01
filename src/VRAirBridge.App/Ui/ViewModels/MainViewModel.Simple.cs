using System.Collections.ObjectModel;
using System.Windows.Input;
using VRAirBridge.Core;
using VRAirBridge.Core.Hotspot;
using VRAirBridge.Core.Settings;
using VRAirBridge.Core.SystemSetup;

namespace VRAirBridge.App.Ui.ViewModels;

/// <summary>One short fact under the simple view ("5 GHz", "channel 149", "full speed").</summary>
public sealed record ChipVm(string Text, Tone Tone);

/// <summary>
/// The simple view: one on/off button, the hotspot's name and password, who is connected, and at most one problem
/// with one way out. Everything else is in the detailed view (dashboard + settings sidebar).
/// </summary>
public sealed partial class MainViewModel
{
    private const string SecretMask = "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";

    private bool _simpleSettingsOpen, _simplePwShown, _showSimpleDevices, _showSimpleQr, _issueIsFix;
    private string _simpleTitle = "", _simpleLine = "", _simpleName = "", _simpleJoinHint = "", _simpleHints = "", _chipsSig = "";
    private string _issueText = "", _issueActionText = "", _issueIcon = "I.triangle-alert";
    private Tone _powerTone = Tone.Dim, _issueTone = Tone.Warn;
    private ICommand? _issueCommand;
    private ICommand? _detailedCmd, _simpleCmd, _allSettingsCmd, _simpleSettingsCmd, _simpleEditCmd, _simpleBackCmd, _simplePwCmd, _copyPwCmd;

    /// <summary>The view changed between simple and detailed: the window takes the size that goes with it.</summary>
    internal event Action? ViewModeChanged;

    /// <summary>The simple settings page was opened to change the hotspot's name: the view focuses the name box.</summary>
    internal event Action? FocusSimpleNameRequested;

    // ================================================================== which view

    /// <summary>The simple view is shown (saved); false = the detailed dashboard.</summary>
    public bool IsSimple
    {
        get => _s.Ui.Simple;
        set
        {
            if (_s.Ui.Simple == value) return;
            _s.Ui.Simple = value;
            Save();
            OnPropertyChanged();
            ViewModeChanged?.Invoke();
        }
    }

    /// <summary>The settings page of the simple view is open (instead of its home page).</summary>
    public bool SimpleSettingsOpen
    {
        get => _simpleSettingsOpen;
        private set { if (Set(ref _simpleSettingsOpen, value)) OnPropertyChanged(nameof(SimpleHomeOpen)); }
    }

    public bool SimpleHomeOpen => !_simpleSettingsOpen;

    public ICommand DetailedViewCommand => _detailedCmd ??= new RelayCommand(() => ShowDetailed(settings: false));
    public ICommand AllSettingsCommand => _allSettingsCmd ??= new RelayCommand(() => ShowDetailed(settings: true));
    public ICommand SimpleViewCommand => _simpleCmd ??= new RelayCommand(ShowSimple);
    public ICommand SimpleSettingsCommand => _simpleSettingsCmd ??= new RelayCommand(() => OpenSimpleSettings(focusName: false));
    public ICommand SimpleEditCommand => _simpleEditCmd ??= new RelayCommand(() => OpenSimpleSettings(focusName: true));
    public ICommand SimpleBackCommand => _simpleBackCmd ??= new RelayCommand(CloseSimpleSettings);

    private void ShowDetailed(bool settings)
    {
        // Coming from the simple view, the three-step start page would only be in the way: it stays available in the options.
        _forceStart = false;
        _startDismissed = true;
        UpdateStartPage(_last);
        if (settings)
        {
            SidebarOpen = true;
            if (_search.Length > 0) SearchText = "";
        }
        IsSimple = false;
        SimpleSettingsOpen = false;
        SimplePasswordShown = false;
    }

    private void ShowSimple()
    {
        // The simple settings page shows the name and password only: edits left unsaved in the sidebar must not ride along.
        Quietly(LoadHotspotEdits);
        SimpleSettingsOpen = false;
        IsSimple = true;
    }

    private void OpenSimpleSettings(bool focusName)
    {
        if (!_simpleSettingsOpen) Quietly(LoadHotspotEdits);
        SimpleSettingsOpen = true;
        SimplePasswordShown = false; // a password revealed on the home page does not stay revealed behind the settings
        if (focusName) FocusSimpleNameRequested?.Invoke();
    }

    /// <summary>Back to the home page; a name or password that was typed but not saved is dropped.</summary>
    private void CloseSimpleSettings()
    {
        Quietly(LoadHotspotEdits);
        SimpleSettingsOpen = false;
    }

    // ================================================================== on/off button, state

    /// <summary>Look of the on/off button: Good = on, Accent = working, Warn = retrying, Bad = failed, Dim = off.</summary>
    public Tone PowerTone { get => _powerTone; private set => Set(ref _powerTone, value); }
    /// <summary>The state in a few words ("On", "Off", "Turning on…").</summary>
    public string SimpleTitle { get => _simpleTitle; private set => Set(ref _simpleTitle, value); }
    /// <summary>One line under the state: how many devices are connected, or what to do next.</summary>
    public string SimpleLine { get => _simpleLine; private set => Set(ref _simpleLine, value); }

    // ================================================================== name, password

    /// <summary>The name devices see: the running hotspot's, otherwise the saved one.</summary>
    public string SimpleName { get => _simpleName; private set => Set(ref _simpleName, value); }

    public bool SimplePasswordShown
    {
        get => _simplePwShown;
        private set
        {
            if (!Set(ref _simplePwShown, value)) return;
            OnPropertyChanged(nameof(SimplePasswordText));
            OnPropertyChanged(nameof(SimplePasswordTip));
            OnPropertyChanged(nameof(SimplePasswordIcon));
        }
    }

    /// <summary>The saved password, masked until the eye button reveals it. Never used as an automation name.</summary>
    public string SimplePasswordText => _simplePwShown ? _s.Password : SecretMask;
    public string SimplePasswordTip => Loc.T(_simplePwShown ? "ui.hs.hide" : "ui.hs.show");
    public string SimplePasswordIcon => _simplePwShown ? "I.eye-off" : "I.eye";
    public ICommand ToggleSimplePasswordCommand => _simplePwCmd ??= new RelayCommand(() => SimplePasswordShown = !SimplePasswordShown);

    public ICommand CopyPasswordCommand => _copyPwCmd ??= new RelayCommand(() =>
    {
        if (string.IsNullOrEmpty(_s.Password)) return;
        _host.CopyText(_s.Password);
        Toasts.Show(Loc.T("ui.simple.passwordCopied"), Tone.Good);
    });

    /// <summary>"Join by QR" is offered while the hotspot is on.</summary>
    public bool ShowSimpleQr { get => _showSimpleQr; private set => Set(ref _showSimpleQr, value); }

    // ================================================================== devices

    /// <summary>Devices that are connected now, and devices that tried and failed (with what to do about it).</summary>
    public ObservableCollection<DeviceRowVm> SimpleDevices { get; } = new();
    public bool HasSimpleDevices => SimpleDevices.Count > 0;
    /// <summary>The devices card is shown while the hotspot is on.</summary>
    public bool ShowSimpleDevices { get => _showSimpleDevices; private set => Set(ref _showSimpleDevices, value); }
    public string SimpleJoinHint { get => _simpleJoinHint; private set => Set(ref _simpleJoinHint, value); }

    /// <summary>Called when <see cref="Devices"/> was rebuilt.</summary>
    private void RebuildSimpleDevices()
    {
        SimpleDevices.Clear();
        foreach (var d in Devices)
            if (d.Online || d.Hint.Length > 0) SimpleDevices.Add(d);
        OnPropertyChanged(nameof(HasSimpleDevices));
    }

    // ================================================================== the one problem

    public string IssueText { get => _issueText; private set { if (Set(ref _issueText, value)) OnPropertyChanged(nameof(HasIssue)); } }
    public bool HasIssue => _issueText.Length > 0;
    public Tone IssueTone { get => _issueTone; private set => Set(ref _issueTone, value); }
    public string IssueIcon { get => _issueIcon; private set => Set(ref _issueIcon, value); }
    public string IssueActionText { get => _issueActionText; private set { if (Set(ref _issueActionText, value)) OnPropertyChanged(nameof(HasIssueAction)); } }
    public bool HasIssueAction => _issueActionText.Length > 0;
    public ICommand? IssueCommand { get => _issueCommand; private set => Set(ref _issueCommand, value); }
    /// <summary>The action removes the problem itself (install the driver, run as administrator): shown as the main button.</summary>
    public bool IssueIsFix { get => _issueIsFix; private set => Set(ref _issueIsFix, value); }

    /// <summary>"2 notes": hints that are no reason to stop (shown in full in the detailed view).</summary>
    public string SimpleHints { get => _simpleHints; private set => Set(ref _simpleHints, value); }

    // ================================================================== update, version

    /// <summary>The update line needs its second row: a download is running or the update failed.</summary>
    public bool ShowUpdateDetail => UpdateBusy || UpdateFailed;
    public string SimpleVersion => AppInfo.DisplayVersion;

    // ================================================================== footer

    public ObservableCollection<ChipVm> SimpleChips { get; } = new();
    public bool HasSimpleChips => SimpleChips.Count > 0;

    // ================================================================== status → simple view

    private void UpdateSimple(AppStatus st)
    {
        var hs = st.Hotspot;
        bool on = hs?.State == HotspotState.On;
        int online = SimpleDevices.Count(d => d.Online);

        SimpleName = on && !string.IsNullOrWhiteSpace(hs!.Ssid) ? hs.Ssid! : _s.Ssid;
        SimpleJoinHint = Loc.T("ui.simple.joinHint", SimpleName);
        ShowSimpleQr = on;
        ShowSimpleDevices = on;
        OnPropertyChanged(nameof(SimplePasswordText));

        var drv = st.Driver;
        bool blocked = drv.Kind == DriverStateKind.PresentNoDriver || (hs != null && !drv.DonglePresent && st.Dongle == null);
        if (st.BusyText != null)
        {
            // an operation is running ("Stopping the hotspot…", "Repairing the network…"): its own name says it best
            PowerTone = Tone.Accent;
            SimpleTitle = st.BusyText;
            SimpleLine = "";
        }
        else
        {
            (PowerTone, SimpleTitle, SimpleLine) = st.State switch
            {
                OverallState.Running => (Tone.Good, Loc.T("ui.simple.on"), Loc.T(online > 0 ? "ui.simple.connected" : "ui.simple.waiting", online)),
                OverallState.Starting => (Tone.Accent, Loc.T("ui.simple.starting"), ""),
                OverallState.Retrying => (Tone.Warn, Loc.T("ui.simple.retrying"), ""),
                OverallState.Error => (Tone.Bad, Loc.T("ui.simple.problem"), ""),
                _ => (Tone.Dim, Loc.T("ui.simple.off"), blocked ? "" : Loc.T("ui.simple.pressToStart")),
            };
        }

        UpdateIssue(st);
        UpdateChips(st, on);
    }

    /// <summary>The first thing that stands in the way, with one way out; everything else waits in the detailed view.</summary>
    private void UpdateIssue(AppStatus st)
    {
        var drv = st.Driver;
        bool known = st.Hotspot != null; // before the first check nothing is known: no false alarm
        int hints = HintItems.Count;
        string text = "", action = "", icon = "I.triangle-alert";
        var tone = Tone.Warn;
        ICommand? cmd = null;

        if (drv.Kind == DriverStateKind.PresentNoDriver)
        {
            (text, tone, icon) = (Loc.T("ui.simple.noDriver"), Tone.Bad, "I.cpu");
            (action, cmd) = (DriverStrings.ButtonInstall, InstallDriverCommand);
        }
        else if (known && !drv.DonglePresent && st.Dongle == null)
        {
            (text, icon) = (Loc.T("ui.simple.noDongle"), "I.plug");
        }
        else if (!IsAdmin)
        {
            (text, icon) = (Loc.T("ui.simple.notAdmin"), "I.shield-check");
            if (CanElevate) (action, cmd) = (Loc.T("ui.banner.elevate"), ElevateCommand);
        }
        else if (st.BusyText == null && st.State is OverallState.Error or OverallState.Retrying && !string.IsNullOrWhiteSpace(st.Detail))
        {
            (text, tone) = (st.Detail, st.State == OverallState.Error ? Tone.Bad : Tone.Warn);
            (action, cmd) = (Loc.T("ui.simple.seeDetails"), DetailedViewCommand);
        }
        else if (st.RxWeak)
        {
            (text, icon) = (Loc.T("ui.simple.weakSignal"), "I.plug");
            (action, cmd) = (Loc.T("ui.simple.seeDetails"), DetailedViewCommand);
            hints = Math.Max(0, hints - 1); // the weak-signal hint is the one shown here
        }

        IssueTone = tone;
        IssueIcon = icon;
        IssueIsFix = cmd == InstallDriverCommand || cmd == ElevateCommand;
        IssueCommand = cmd;
        IssueActionText = action;
        IssueText = text;
        SimpleHints = hints > 0 ? Loc.T("ui.simple.hints", hints) : "";
    }

    private void UpdateChips(AppStatus st, bool on)
    {
        var chips = new List<ChipVm>();
        if (on)
        {
            var hs = st.Hotspot!;
            if (!string.IsNullOrWhiteSpace(hs.BandText)) chips.Add(new ChipVm(hs.BandText!, Tone.Dim));
            int? ch = st.Beacon?.Info.Channel ?? st.Channel?.GoChannel;
            if (ch != null) chips.Add(new ChipVm(Loc.T("ui.sb.channel", ch), Tone.Dim));
            if (st.Beacon != null)
                chips.Add(st.Beacon.Info.IsFull ? new ChipVm(Loc.T("ui.dash.full"), Tone.Good) : new ChipVm(Loc.T("ui.dash.fullNo"), Tone.Warn));
            if (!st.InternetAllowed) chips.Add(new ChipVm(InternetStrings.LanOnly, Tone.Dim));
        }
        var sig = string.Join("|", chips.Select(c => c.Text + "/" + c.Tone));
        if (sig == _chipsSig) return;
        _chipsSig = sig;
        SimpleChips.Clear();
        foreach (var c in chips) SimpleChips.Add(c);
        OnPropertyChanged(nameof(HasSimpleChips));
    }
}
