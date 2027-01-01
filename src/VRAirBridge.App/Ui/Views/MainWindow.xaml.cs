using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VRAirBridge.App.Ui.Native;
using VRAirBridge.App.Ui.Theme;
using VRAirBridge.App.Ui.ViewModels;

namespace VRAirBridge.App.Ui.Views;

/// <summary>
/// Main window. Simple view: one on/off button, name and password, devices. Detailed view: header, start page /
/// dashboard, sidebar, status bar. Toasts and the in-app dialog layer serve both.
/// Code-behind only handles view concerns (the window size of each view, compact header, keyboard shortcuts for
/// dialogs, focus requests).
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>Header shows icon-only buttons below this width (DIP).</summary>
    public const double CompactWidth = 1120;
    /// <summary>Window of the detailed view (DIP): default and minimum size.</summary>
    public const double DetailedWidth = 1200, DetailedHeight = 780, DetailedMinWidth = 1000, DetailedMinHeight = 640;
    /// <summary>Window of the simple view (DIP): default and minimum size.</summary>
    public const double SimpleWidth = 420, SimpleHeight = 680, SimpleMinWidth = 380, SimpleMinHeight = 520;

    // Each view has a window size and place of its own; what the user chose for a view is kept for this run.
    private Size _simpleSize = new(SimpleWidth, SimpleHeight), _detailedSize = new(DetailedWidth, DetailedHeight);
    private Point? _simplePlace, _detailedPlace;
    private bool _simpleShown;

    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }

    internal MainViewModel Vm { get; }

    internal MainWindow(MainViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        DataContext = vm;
        try
        {
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/VRAirBridgeHotspot;component/app.ico", UriKind.Absolute));
        }
        catch { /* the window simply has no icon */ }
        ThemeManager.Attach(this);
        ApplyViewMode(initial: true);
        SizeChanged += (_, _) => IsCompact = ActualWidth < CompactWidth;
        PreviewKeyDown += OnPreviewKeyDown;
        vm.ViewModeChanged += () => ApplyViewMode(initial: false);
        vm.FocusHotspotSettingsRequested += () => Dispatcher.BeginInvoke(() => Sidebar.FocusHotspotName(),
            System.Windows.Threading.DispatcherPriority.Background);
        vm.FocusSimpleNameRequested += () => Dispatcher.BeginInvoke(() => Simple.FocusName(),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Gives the window the size of the view in use (simple: small, detailed: large). Switching back returns to where
    /// that view's window was; the first switch keeps the window's top edge and centre, inside the screen.
    /// </summary>
    private void ApplyViewMode(bool initial)
    {
        bool simple = Vm.IsSimple;
        if (!initial && WindowState != WindowState.Normal) WindowState = WindowState.Normal; // a maximized window has no size to change
        double oldLeft = Left, oldTop = Top, oldWidth = Width;
        bool placed = !initial && !double.IsNaN(oldLeft) && !double.IsNaN(oldTop);
        if (!initial)
        {
            if (_simpleShown) _simpleSize = new Size(Width, Height);
            else _detailedSize = new Size(Width, Height);
            if (placed)
            {
                if (_simpleShown) _simplePlace = new Point(oldLeft, oldTop);
                else _detailedPlace = new Point(oldLeft, oldTop);
            }
        }
        _simpleShown = simple;

        var size = simple ? _simpleSize : _detailedSize;
        MinWidth = 0;
        MinHeight = 0;
        Width = size.Width;
        Height = size.Height;
        MinWidth = simple ? SimpleMinWidth : DetailedMinWidth;
        MinHeight = simple ? SimpleMinHeight : DetailedMinHeight;
        var wa = Monitors.WorkAreaDip(this) ?? SystemParameters.WorkArea;
        FitToWorkArea(wa);
        IsCompact = Width < CompactWidth;
        if (!placed || wa.Width <= 0 || wa.Height <= 0) return;

        var place = (simple ? _simplePlace : _detailedPlace) ?? new Point(oldLeft + (oldWidth - Width) / 2, oldTop);
        Left = Math.Max(wa.Left, Math.Min(place.X, wa.Right - Width));
        Top = Math.Max(wa.Top, Math.Min(place.Y, wa.Bottom - Height));
    }

    /// <summary>Never larger than the work area (1080p at 125 % is 1536×~820 DIP).</summary>
    private void FitToWorkArea(Rect wa)
    {
        if (wa.Width <= 0 || wa.Height <= 0) return;
        if (Width > wa.Width - 16) Width = Math.Max(MinWidth, wa.Width - 16);
        if (Height > wa.Height - 16) Height = Math.Max(MinHeight, wa.Height - 16);
        if (MinWidth > wa.Width) MinWidth = Math.Max(640, wa.Width);
        if (MinHeight > wa.Height) MinHeight = Math.Max(480, wa.Height);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var dialogs = Vm.Dialogs;
        if (!dialogs.IsOpen) return;
        if (e.Key == Key.Escape)
        {
            dialogs.Cancel();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is not ButtonBase
                 && Keyboard.FocusedElement is not System.Windows.Controls.TextBox { AcceptsReturn: true, IsReadOnly: false })
        {
            dialogs.Accept();
            e.Handled = true;
        }
    }

    /// <summary>Lays the window out at its current size without showing it (screenshots).</summary>
    internal void LayoutOffscreen(double width, double height)
    {
        Width = width;
        Height = height;
        IsCompact = width < CompactWidth;
    }
}
