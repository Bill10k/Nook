using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;

namespace LiveShelf;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const int ShelfHotkeyId = 0x5153;
    private const int ToggleShelfHotkeyId = 0x4848;
    private const int EmergencyRestoreHotkeyId = 0x5252;
    private const int DebugShowShelvesHotkeyId = 0x4444;
    private const int SettingsHotkeyId = 0x5353;
    private const int SettingsHotkeyVirtualKey = 0xBC; // comma
    private const int HotkeyModifiers = NativeMethods.MOD_ALT | NativeMethods.MOD_CONTROL | NativeMethods.MOD_NOREPEAT;
    private const int EmergencyRestoreHotkeyModifiers = NativeMethods.MOD_ALT | NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT;
    private const int ShelfHotkeyVirtualKey = 0x53; // S
    private const int ToggleShelfHotkeyVirtualKey = 0x48; // H
    private const int EmergencyRestoreHotkeyVirtualKey = 0x52; // R
    private const int DebugShowShelvesHotkeyVirtualKey = 0x44; // D

    private const double HiddenOffset = 18;
    private const int DockFadeInMs = 160;
    private const int DockFadeOutMs = 180;
    private const int IconEntryAnimationMs = 180;
    private const int HoverFadeInMs = 150;
    private const int HoverFadeOutMs = 120;
    private const int HoverRefreshIntervalMs = 500;
    private const int PeekDismissDelayMs = 150;
    private const int DragShelfPollMs = 80;
    private const int DragShelfDwellMs = 420;
    private const int DragShelfHotZoneSize = 120;
    private const int DragShelfTitleBandHeight = 96;

    private static readonly Color IconTileDefaultBorderColor = Color.FromArgb(38, 255, 255, 255);
    private static readonly Color IconTileAttentionBorderColor = Color.FromRgb(52, 211, 153);
    private static readonly Color IconTileDefaultBgColor = Color.FromArgb(136, 27, 32, 40);
    private static readonly Color IconTileAttentionBgColor = Color.FromArgb(200, 18, 48, 40);

    private readonly ObservableCollection<ShelvedWindow> _items = [];
    private readonly MultiMonitorShelfManager _coordinator;
    private DisplayMonitor _monitor;
    private readonly bool _isHotkeyHost;
    private readonly Dictionary<ShelvedWindow, FrameworkElement> _cardElements = [];
    private readonly HoverPreviewStateMachine _hoverStateMachine;
    private readonly DispatcherTimer _hoverShowTimer;
    private readonly DispatcherTimer _hoverHideTimer;
    private readonly DispatcherTimer _hoverRefreshTimer;
    private readonly DispatcherTimer _peekDismissTimer;
    private ShadowWindow? _shadow;
    private (double, double, double, bool) _appliedLayout;
    private readonly DispatcherTimer _dragShelfTimer;
    private ShelvedWindow? _peekItem;

    private HwndSource? _source;
    private IntPtr _windowHandle;
    private WindowShelver? _shelver;
    private HoverPreviewWindow? _previewWindow;
    private ShelvedWindow? _hoveredItem;
    private DateTime _hoverFadeStartedUtc;
    private double _hoverFadeStartOpacity;
    private bool _isHoverFadingIn;
    private bool _isHoverFadingOut;
    private bool _isPreparingHoverPreview;
    private bool _isHoverFadeRenderHooked;
    private bool _thumbnailRefreshQueued;
    private bool _isShelfHidden;
    private bool _hasRestoredShelvedWindowsForShutdown;
    private bool _isContextMenuOpen;
    private int _shelfAnimationGeneration;
    private DateTime _dragShelfCandidateEnteredUtc;
    private IntPtr _dragShelfCandidateHwnd;
    private bool _dragShelfTriggeredWhilePressed;

    private DockOrientation _dockOrientation = DockOrientation.Horizontal;
    private bool _hasCustomDockPosition;
    private AxisAnchor? _anchorX;
    private AxisAnchor? _anchorY;
    private int _dockLeftPx;
    private int _dockTopPx;
    private bool _isDraggingDock;
    private NativeMethods.POINT _dragStartCursorPx;
    private int _dragStartDockLeftPx;
    private int _dragStartDockTopPx;
    private int _dragLastWidthPx;
    private int _dragLastHeightPx;
    private IReadOnlyList<DisplayMonitor> _dragCachedMonitors = [];
    private NativeMethods.RECT _lastAppliedBoundsPx;
    private double _lastAppliedOpacity = -1;
    private bool _hasAppliedWindowBounds;
    private bool? _lastThumbnailsVisibleState;
    private bool _suppressQueuedThumbnailRefresh;
    private NativeMethods.SIZE _lastHoveredSourceSize;
    private IntPtr _lastUpdatedThumbnailHandle;
    private NativeMethods.RECT _lastUpdatedThumbnailDest;
    private byte _lastUpdatedThumbnailOpacity = 255;
    private NativeMethods.WinEventDelegate? _moveSizeWinEventDelegate;
    private IntPtr _moveSizeWinEventHook;

    private string _statusMessage = "Ready";

    internal MainWindow(DisplayMonitor monitor, MultiMonitorShelfManager coordinator, bool isHotkeyHost)
    {
        _monitor = monitor;
        _coordinator = coordinator;
        _isHotkeyHost = isHotkeyHost;

        InitializeComponent();
        LoadPersistedDockState();

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        Opacity = 0;
        Left = ScalePixelToDip(GetHiddenShelfLeft(), _monitor.DpiX);
        Top = ScalePixelToDip(_monitor.WorkArea.Top, _monitor.DpiY);
        Width = dockWidthDip;
        Height = dockHeightDip;
        DataContext = this;
        Items.CollectionChanged += Items_CollectionChanged;
        _appliedLayout = (SettingsService.Current.IconSize, SettingsService.Current.TileSpacing,
            SettingsService.Current.PreviewScale, SettingsService.Current.PeekEnabled);
        SettingsService.Changed += ApplySettings;

        _hoverShowTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(SettingsService.Current.HoverDelayMs)
        };
        _hoverShowTimer.Tick += HoverShowTimer_Tick;

        _hoverHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(SettingsService.Current.DismissDelayMs)
        };
        _hoverHideTimer.Tick += HoverHideTimer_Tick;

        _hoverRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(HoverRefreshIntervalMs)
        };
        _hoverRefreshTimer.Tick += HoverRefreshTimer_Tick;

        _peekDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(PeekDismissDelayMs)
        };
        _peekDismissTimer.Tick += PeekDismissTimer_Tick;

        _hoverStateMachine = new HoverPreviewStateMachine(
            startShowTimer: () => _hoverShowTimer.Start(),
            stopShowTimer: () => _hoverShowTimer.Stop(),
            startHideTimer: () => _hoverHideTimer.Start(),
            stopHideTimer: () => _hoverHideTimer.Stop());

        _dragShelfTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(DragShelfPollMs)
        };
        _dragShelfTimer.Tick += DragShelfTimer_Tick;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ShelvedWindow> Items => _items;

    internal DisplayMonitor Monitor => _monitor;

    internal IntPtr WindowHandle => _windowHandle;

    internal HoverPreviewWindow? PreviewWindow => _previewWindow;

    private bool IsHoverPreviewActive => _hoveredItem is not null && _previewWindow is { IsActivePreviewVisible: true };

    internal HoverPreviewState HoverState => _hoverStateMachine.State;

    internal ShelvedWindow? PendingHoverItem => _hoverStateMachine.PendingItem;

    public Orientation DockStackOrientation => _dockOrientation == DockOrientation.Horizontal
        ? Orientation.Horizontal
        : Orientation.Vertical;

    public double GripWidth => _dockOrientation == DockOrientation.Horizontal
        ? DockLayoutGeometry.GripThicknessDip
        : 24;

    public double GripHeight => _dockOrientation == DockOrientation.Horizontal
        ? 24
        : DockLayoutGeometry.GripThicknessDip;

    public Thickness GripMargin => _dockOrientation == DockOrientation.Horizontal
        ? new Thickness(0, 0, DockLayoutGeometry.GripGapDip, 0)
        : new Thickness(0, 0, 0, DockLayoutGeometry.GripGapDip);

    public Thickness IconItemMargin => _dockOrientation == DockOrientation.Horizontal
        ? new Thickness(0, 0, DockLayoutGeometry.IconSpacingDip, 0)
        : new Thickness(0, 0, 0, DockLayoutGeometry.IconSpacingDip);

    public Thickness IconListMargin => _dockOrientation == DockOrientation.Horizontal
        ? new Thickness(0, 0, -DockLayoutGeometry.IconSpacingDip, 0)
        : new Thickness(0, 0, 0, -DockLayoutGeometry.IconSpacingDip);

    public string ToggleOrientationMenuText => _dockOrientation == DockOrientation.Horizontal
        ? "Switch to Vertical Dock"
        : "Switch to Horizontal Dock";

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (_statusMessage == value)
            {
                return;
            }

            _statusMessage = value;
            OnPropertyChanged(nameof(StatusMessage));
        }
    }

    internal void EnsureHiddenHandle()
    {
        if (_windowHandle != IntPtr.Zero)
        {
            return;
        }

        new WindowInteropHelper(this).EnsureHandle();
    }

    internal void EnsureReadyForThumbnailRegistration()
    {
        if (!IsVisible)
        {
            Show();
        }

        PositionShelfWindow(animate: false);
    }

    internal bool ForceVisibleForShelving(out NativeMethods.RECT shelfBounds, out string reason)
    {
        reason = string.Empty;
        shelfBounds = default;
        if (!IsVisible)
        {
            Show();
        }

        _isShelfHidden = false;
        ClearHoverPreviewImmediate();

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var dockWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var dockHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));
        var (leftPx, topPx) = GetClampedDockOriginPx(dockWidthPx, dockHeightPx);
        _dockLeftPx = leftPx;
        _dockTopPx = topPx;

        // One shelve asks for this more than once; a dock already in place needs no second pass.
        if (Opacity > 0.99 &&
            _hasAppliedWindowBounds &&
            _lastAppliedBoundsPx.Equals(new NativeMethods.RECT(leftPx, topPx, leftPx + dockWidthPx, topPx + dockHeightPx)) &&
            NativeMethods.IsWindowVisible(_windowHandle) &&
            NativeMethods.GetWindowRect(_windowHandle, out shelfBounds))
        {
            RootSurface.IsHitTestVisible = true;
            return true;
        }

        BeginAnimation(Window.LeftProperty, null);
        BeginAnimation(Window.TopProperty, null);
        BeginAnimation(FrameworkElement.WidthProperty, null);
        BeginAnimation(FrameworkElement.HeightProperty, null);
        BeginAnimation(UIElement.OpacityProperty, null);
        // No Left/Top/Width/Height here: each would move the window separately before the SetWindowPos below.
        Opacity = 1;
        DockSurface.Width = dockWidthDip;
        DockSurface.Height = dockHeightDip;
        Canvas.SetLeft(DockSurface, 0);
        Canvas.SetTop(DockSurface, 0);
        RootSurface.IsHitTestVisible = true;
        UpdateLayout();

        NativeMethods.ShowWindow(_windowHandle, NativeMethods.SW_SHOWNOACTIVATE);
        if (!NativeMethods.SetWindowPos(
                _windowHandle,
                NativeMethods.HWND_TOPMOST,
                leftPx,
                topPx,
                dockWidthPx,
                dockHeightPx,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW))
        {
            reason = "SetWindowPos failed for shelf window";
            return false;
        }

        _lastAppliedBoundsPx = new NativeMethods.RECT(leftPx, topPx, leftPx + dockWidthPx, topPx + dockHeightPx);
        _lastAppliedOpacity = 1;
        _hasAppliedWindowBounds = true;

        if (!NativeMethods.GetWindowRect(_windowHandle, out shelfBounds))
        {
            reason = "GetWindowRect failed for shelf window";
            return false;
        }

        if (!NativeMethods.IsWindow(_windowHandle) ||
            !NativeMethods.IsWindowVisible(_windowHandle) ||
            shelfBounds.Width <= 0 ||
            shelfBounds.Height <= 0 ||
            Opacity <= 0.01)
        {
            reason = "Shelf window is not visibly ready";
            return false;
        }

        return true;
    }

    internal bool ForceRenderShelvingCard(
        ShelvedWindow item,
        out NativeMethods.RECT cardBounds,
        out string reason)
    {
        reason = string.Empty;
        cardBounds = default;

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var expectedWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var expectedHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));
        var isAlreadyVisibleAtTarget =
            IsVisible &&
            !_isShelfHidden &&
            Opacity > 0.99 &&
            _hasAppliedWindowBounds &&
            _lastAppliedBoundsPx.Width == expectedWidthPx &&
            _lastAppliedBoundsPx.Height == expectedHeightPx;

        if (!isAlreadyVisibleAtTarget && !ForceVisibleForShelving(out _, out reason))
        {
            return false;
        }

        if (!_cardElements.TryGetValue(item, out var card) ||
            card.ActualWidth <= 1 ||
            card.ActualHeight <= 1 ||
            card.Opacity <= 0.01 ||
            !card.IsVisible)
        {
            UpdateLayout();
            if (!_cardElements.TryGetValue(item, out card) ||
                card.ActualWidth <= 1 ||
                card.ActualHeight <= 1 ||
                card.Opacity <= 0.01 ||
                !card.IsVisible)
            {
                Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            }
        }

        if (!_cardElements.TryGetValue(item, out card) ||
            card.ActualWidth <= 1 ||
            card.ActualHeight <= 1 ||
            card.Opacity <= 0.01 ||
            !card.IsVisible)
        {
            reason = "Card did not render visibly";
            return false;
        }

        var topLeft = card.PointToScreen(new Point(0, 0));
        var bottomRight = card.PointToScreen(new Point(card.ActualWidth, card.ActualHeight));
        cardBounds = new NativeMethods.RECT(
            (int)Math.Round(topLeft.X),
            (int)Math.Round(topLeft.Y),
            (int)Math.Round(bottomRight.X),
            (int)Math.Round(bottomRight.Y));
        item.LastCardBounds = cardBounds;
        return true;
    }

    internal void ShowForDebug()
    {
        if (!IsVisible)
        {
            Show();
        }

        _isShelfHidden = false;
        StatusMessage = $"Debug {Monitor.Key} hwnd=0x{WindowHandle.ToInt64():X}";
        ForceVisibleForShelving(out _, out _);
    }

    internal void SetMonitor(DisplayMonitor monitor)
    {
        _monitor = monitor;
        PositionShelfWindow(animate: false);
        QueueThumbnailRefresh();
    }

    internal void AssignMonitorForShelving(DisplayMonitor monitor)
    {
        if (!_hasCustomDockPosition)
        {
            _monitor = monitor;
        }
    }

    internal void SetShelver(WindowShelver shelver)
    {
        if (ReferenceEquals(_shelver, shelver))
        {
            return;
        }

        DetachShelverHandlers();
        _shelver = shelver;
        _shelver.StatusChanged += Shelver_StatusChanged;
        _shelver.ThumbnailRefreshRequested += Shelver_ThumbnailRefreshRequested;
        _shelver.AttentionRequested += Shelver_AttentionRequested;
        _shelver.AgentCompletionRequested += Shelver_AgentCompletionRequested;
    }

    private void DetachShelverHandlers()
    {
        if (_shelver is null)
        {
            return;
        }

        _shelver.StatusChanged -= Shelver_StatusChanged;
        _shelver.ThumbnailRefreshRequested -= Shelver_ThumbnailRefreshRequested;
        _shelver.AttentionRequested -= Shelver_AttentionRequested;
        _shelver.AgentCompletionRequested -= Shelver_AgentCompletionRequested;
    }

    private void Shelver_StatusChanged(object? sender, string message) => StatusMessage = message;

    private void Shelver_ThumbnailRefreshRequested(object? sender, EventArgs e)
    {
        if (!_suppressQueuedThumbnailRefresh)
        {
            QueueThumbnailRefresh();
        }
    }

    private void Shelver_AttentionRequested(object? sender, ShelvedWindow item)
    {
        if (Items.Contains(item))
        {
            Dispatcher.InvokeAsync(() => RunAttentionAlert(item));
        }
    }

    private void Shelver_AgentCompletionRequested(object? sender, ShelvedWindow item)
    {
        if (!Items.Contains(item))
        {
            return;
        }

        if (_isShelfHidden)
        {
            SetShelfHidden(false);
        }

        Dispatcher.InvokeAsync(() => RunAttentionAlert(item), DispatcherPriority.Loaded);
    }

    internal void RevealAfterManualShelve(ShelvedWindow item)
    {
        if (!Items.Contains(item))
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (_isShelfHidden)
        {
            SetShelfHidden(false);
            return;
        }

        PositionShelfWindow(animate: false);
        QueueThumbnailRefresh();
    }

    internal void EnsureVisibleForItems()
    {
        if (!IsVisible)
        {
            Show();
        }

        PositionShelfWindow(animate: false);
        QueueThumbnailRefresh();
    }

    internal void ParkWhenEmpty()
    {
        if (Items.Count != 0)
        {
            return;
        }

        ClearHoverPreviewImmediate();
        PositionShelfWindow(animate: false);
    }

    internal void RestoreShelvedWindowsForShutdown()
    {
        if (_hasRestoredShelvedWindowsForShutdown)
        {
            return;
        }

        _hasRestoredShelvedWindowsForShutdown = true;
        _coordinator.RestoreAll();
    }

    public void ReportRuntimeError(Exception exception)
    {
        StatusMessage = exception.Message;
        SystemSounds.Exclamation.Play();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _windowHandle = new WindowInteropHelper(this).Handle;
        NativeMethods.MarkAsToolWindow(_windowHandle);
        Trace.WriteLine(
            $"LiveShelf overlay exstyle=0x{NativeMethods.GetWindowLong(_windowHandle, NativeMethods.GWL_EXSTYLE):X8}");

        _source = HwndSource.FromHwnd(_windowHandle);
        _source?.AddHook(WndProc);

        try
        {
            if (_source?.CompositionTarget is { } compositionTarget)
            {
                compositionTarget.BackgroundColor = Color.FromArgb(0, 0, 0, 0);
            }

            NativeMethods.EnableDarkWindowMode(_windowHandle);
        }
        catch
        {
            // DWM composition fallback
        }

        if (_isHotkeyHost)
        {
            RegisterHotkeys();
        }

        _coordinator.RegisterShelfWindow(this);
        _moveSizeWinEventDelegate = OnExternalWindowMoveSizeWinEvent;
        _moveSizeWinEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_MOVESIZESTART,
            NativeMethods.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero,
            _moveSizeWinEventDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        PositionShelfWindow(animate: false);
    }

    private void OnExternalWindowMoveSizeWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (eventType == NativeMethods.EVENT_SYSTEM_MOVESIZESTART)
        {
            if (!_dragShelfTimer.IsEnabled)
            {
                _dragShelfTimer.Start();
            }
        }
        else if (eventType == NativeMethods.EVENT_SYSTEM_MOVESIZEEND)
        {
            _dragShelfTimer.Stop();
            ResetDragShelfCandidate();
            _dragShelfTriggeredWhilePressed = false;
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureHoverPreviewWindowReady();
        PositionShelfWindow(animate: false);
        QueueThumbnailRefresh();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveDockState();
        AbandonPeek();
        SettingsService.Changed -= ApplySettings;
        _shadow?.Close();
        _shadow = null;
        _hoverShowTimer.Stop();
        _hoverHideTimer.Stop();
        _hoverRefreshTimer.Stop();
        _peekDismissTimer.Stop();
        StopHoverFadeLoop();
        _dragShelfTimer.Stop();
        if (_moveSizeWinEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_moveSizeWinEventHook);
            _moveSizeWinEventHook = IntPtr.Zero;
        }
        Items.CollectionChanged -= Items_CollectionChanged;
        DetachShelverHandlers();
        ClearHoverPreviewImmediate();
        if (_previewWindow is not null)
        {
            var previewWindow = _previewWindow;
            _previewWindow = null;
            previewWindow.Close();
        }
        if (_isHotkeyHost)
        {
            NativeMethods.UnregisterHotKey(_windowHandle, ShelfHotkeyId);
            NativeMethods.UnregisterHotKey(_windowHandle, ToggleShelfHotkeyId);
            NativeMethods.UnregisterHotKey(_windowHandle, EmergencyRestoreHotkeyId);
            NativeMethods.UnregisterHotKey(_windowHandle, DebugShowShelvesHotkeyId);
            NativeMethods.UnregisterHotKey(_windowHandle, SettingsHotkeyId);
        }

        _source?.RemoveHook(WndProc);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueThumbnailRefresh();
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _lastThumbnailsVisibleState = null;
        if (e.OldItems is not null)
        {
            foreach (var oldObj in e.OldItems)
            {
                if (oldObj is ShelvedWindow oldItem)
                {
                    var removedActive = _hoverStateMachine.OnItemRemoved(oldItem);
                    if (removedActive is not null)
                    {
                        CollapseHoverPreviewSurface(removedActive);
                    }
                }
            }
        }
        else if (_hoveredItem is not null && !Items.Contains(_hoveredItem))
        {
            ClearHoverPreviewImmediate();
        }

        PositionShelfWindow(animate: Items.Count == 0);
        QueueThumbnailRefresh();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            var screenX = GetSignedLoWord(lParam);
            var screenY = GetSignedHiWord(lParam);
            var inside = IsPointInsideShelfHitRegion(screenX, screenY);
            handled = true;
            return new IntPtr(inside ? NativeMethods.HTCLIENT : NativeMethods.HTTRANSPARENT);
        }

        // Alt+F4 on the dock hides it; only Exit ends Nook.
        if (msg == NativeMethods.WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_CLOSE)
        {
            handled = true;
            SetShelfHidden(true);
            return IntPtr.Zero;
        }

        if (msg == NativeMethods.WM_DISPLAYCHANGE)
        {
            _coordinator.RefreshMonitors();
            PositionShelfWindow(animate: false);
            QueueThumbnailRefresh();
            return IntPtr.Zero;
        }

        if (msg == NativeMethods.WM_DPICHANGED)
        {
            PositionShelfWindow(animate: false);
            QueueThumbnailRefresh();
            return IntPtr.Zero;
        }

        if (msg != NativeMethods.WM_HOTKEY)
        {
            return IntPtr.Zero;
        }

        if (wParam.ToInt32() == ShelfHotkeyId)
        {
            handled = true;
            ShelfForegroundWindow();
            return IntPtr.Zero;
        }

        if (wParam.ToInt32() == ToggleShelfHotkeyId)
        {
            handled = true;
            ToggleShelfVisibility();
            return IntPtr.Zero;
        }

        if (wParam.ToInt32() == EmergencyRestoreHotkeyId)
        {
            handled = true;
            RestoreAllShelvedWindows();
            return IntPtr.Zero;
        }

        if (wParam.ToInt32() == SettingsHotkeyId)
        {
            handled = true;
            SettingsWindow.ShowFor(this);
            return IntPtr.Zero;
        }

        if (wParam.ToInt32() == DebugShowShelvesHotkeyId)
        {
            handled = true;
            _coordinator.ShowAllShelvesForDebug();
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private bool IsPointInsideShelfHitRegion(int screenX, int screenY)
    {
        if (!ShouldShowDock || RootSurface is null)
        {
            return false;
        }

        Point local;
        try
        {
            local = PointFromScreen(new Point(screenX, screenY));
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (local.X < 0 || local.Y < 0 || local.X >= ActualWidth || local.Y >= ActualHeight)
        {
            return false;
        }

        if (IsPointInChildElement(DockSurface, local))
        {
            return true;
        }

        return false;
    }

    private bool IsPointInChildElement(FrameworkElement element, Point windowPoint)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            var bounds = element.TransformToAncestor(this)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return bounds.Contains(windowPoint);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static int GetSignedLoWord(IntPtr value) => unchecked((short)((long)value & 0xFFFF));

    private static int GetSignedHiWord(IntPtr value) => unchecked((short)(((long)value >> 16) & 0xFFFF));

    private void RegisterHotkeys()
    {
        var shelfHotkeyRegistered = NativeMethods.RegisterHotKey(
            _windowHandle,
            ShelfHotkeyId,
            HotkeyModifiers,
            ShelfHotkeyVirtualKey);
        var toggleHotkeyRegistered = NativeMethods.RegisterHotKey(
            _windowHandle,
            ToggleShelfHotkeyId,
            HotkeyModifiers,
            ToggleShelfHotkeyVirtualKey);
        var emergencyRestoreHotkeyRegistered = NativeMethods.RegisterHotKey(
            _windowHandle,
            EmergencyRestoreHotkeyId,
            EmergencyRestoreHotkeyModifiers,
            EmergencyRestoreHotkeyVirtualKey);
        // Best effort: if another app owns it, the dock menu still opens Settings.
        NativeMethods.RegisterHotKey(_windowHandle, SettingsHotkeyId, HotkeyModifiers, SettingsHotkeyVirtualKey);
        var debugShowShelvesHotkeyRegistered = NativeMethods.RegisterHotKey(
            _windowHandle,
            DebugShowShelvesHotkeyId,
            EmergencyRestoreHotkeyModifiers,
            DebugShowShelvesHotkeyVirtualKey);

        if (shelfHotkeyRegistered &&
            toggleHotkeyRegistered &&
            emergencyRestoreHotkeyRegistered &&
            debugShowShelvesHotkeyRegistered)
        {
            return;
        }

        StatusMessage = shelfHotkeyRegistered
            ? toggleHotkeyRegistered
                ? "Emergency restore hotkey unavailable"
                : "Hide hotkey unavailable"
            : toggleHotkeyRegistered
                ? "Shelf hotkey unavailable"
                : "Hotkeys unavailable";
        SystemSounds.Exclamation.Play();
    }

    private void ShelfForegroundWindow()
    {
        if (_coordinator.Shelver is null)
        {
            return;
        }

        try
        {
            var item = _coordinator.Shelver.ShelfForegroundWindow();
            _coordinator.RevealShelvedItem(item);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32InteropException)
        {
            StatusMessage = ex.Message;
            SystemSounds.Exclamation.Play();
        }
    }

    // Dock dragging (free positioning across monitors)
    private void DockSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        // Where the button went down, not where the cursor is now: if the UI thread is busy (just after
        // shelving, say) the pointer has already travelled, and that travel would be lost from the drag.
        var cursor = NativeMethods.GetMessageCursorPos();
        ClearHoverPreviewImmediate();
        PositionShelfWindow(animate: false);
        BeginAnimation(Window.LeftProperty, null);
        BeginAnimation(Window.TopProperty, null);
        BeginAnimation(FrameworkElement.WidthProperty, null);
        BeginAnimation(FrameworkElement.HeightProperty, null);

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        _dragLastWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        _dragLastHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));
        _dragCachedMonitors = MonitorService.GetMonitors();
        _isDraggingDock = true;
        _dragStartCursorPx = cursor;
        _dragStartDockLeftPx = _dockLeftPx;
        _dragStartDockTopPx = _dockTopPx;
        DockSurface.CaptureMouse();
        e.Handled = true;
    }

    private void DockSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingDock || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        MoveDraggedDock(cursor);
        e.Handled = true;
    }

    private void MoveDraggedDock(NativeMethods.POINT cursor)
    {
        var nextLeftPx = _dragStartDockLeftPx + (cursor.X - _dragStartCursorPx.X);
        var nextTopPx = _dragStartDockTopPx + (cursor.Y - _dragStartCursorPx.Y);
        if (nextLeftPx == _dockLeftPx && nextTopPx == _dockTopPx)
        {
            return;
        }

        var centerX = nextLeftPx + (_dragLastWidthPx / 2);
        var centerY = nextTopPx + (_dragLastHeightPx / 2);
        _monitor = DockLayoutGeometry.ResolveMonitorForPoint(centerX, centerY, _dragCachedMonitors, _monitor);

        _dockLeftPx = nextLeftPx;
        _dockTopPx = nextTopPx;
        _hasCustomDockPosition = true;

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var dockWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var dockHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));

        if (_windowHandle != IntPtr.Zero)
        {
            var sizeChanged = dockWidthPx != _dragLastWidthPx || dockHeightPx != _dragLastHeightPx;
            var swpFlags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
            if (!sizeChanged)
            {
                swpFlags |= NativeMethods.SWP_NOSIZE;
            }
            else
            {
                _dragLastWidthPx = dockWidthPx;
                _dragLastHeightPx = dockHeightPx;
                Width = dockWidthDip;
                Height = dockHeightDip;
            }

            NativeMethods.SetWindowPos(
                _windowHandle,
                NativeMethods.HWND_TOPMOST,
                nextLeftPx,
                nextTopPx,
                dockWidthPx,
                dockHeightPx,
                swpFlags);
            _lastAppliedBoundsPx = new NativeMethods.RECT(nextLeftPx, nextTopPx, nextLeftPx + dockWidthPx, nextTopPx + dockHeightPx);
            _hasAppliedWindowBounds = true;
            SyncShadow(_lastAppliedBoundsPx, visible: true);
        }
    }

    private void DockSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingDock)
        {
            return;
        }

        // Apply the release position: moves can still be queued, or coalesced away, when the button comes up.
        var released = NativeMethods.GetMessageCursorPos();
        MoveDraggedDock(released);
        _isDraggingDock = false;
        _dragCachedMonitors = [];
        if (DockSurface.IsMouseCaptured)
        {
            DockSurface.ReleaseMouseCapture();
        }

        // A plain click on the dock must not re-anchor it.
        if (_dockLeftPx == _dragStartDockLeftPx && _dockTopPx == _dragStartDockTopPx)
        {
            e.Handled = true;
            return;
        }

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var dockWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var dockHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));
        (_dockLeftPx, _dockTopPx) = DockLayoutGeometry.ClampOriginToWorkArea(
            _dockLeftPx,
            _dockTopPx,
            dockWidthPx,
            dockHeightPx,
            _monitor.WorkArea);
        _hasCustomDockPosition = true;
        CaptureDockAnchor(dockWidthPx, dockHeightPx);
        _hasAppliedWindowBounds = false;

        PositionShelfWindow(animate: false);
        SaveDockState();
        e.Handled = true;
    }

    // Opt-in hover diagnostics: create %LOCALAPPDATA%\LiveShelf\hover-trace.on before starting Nook.
    private static readonly string? HoverTracePath = GetHoverTracePath();

    private static string? GetHoverTracePath()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiveShelf");
        return File.Exists(Path.Combine(root, "hover-trace.on")) ? Path.Combine(root, "logs", "hover.log") : null;
    }

    private void TraceHover(string reason, ShelvedWindow? item = null)
    {
        if (HoverTracePath is null)
        {
            return;
        }

        item ??= _hoveredItem;
        NativeMethods.GetCursorPos(out var cursor);
        try
        {
            File.AppendAllText(HoverTracePath,
                $"{DateTime.Now:HH:mm:ss.fff} {reason} | app={item?.ProcessName} hwnd={item?.SourceHwnd} " +
                $"hover={_hoverStateMachine.State} pending={_hoverStateMachine.PendingItem?.SourceHwnd} " +
                $"active={_hoverStateMachine.ActiveItem?.SourceHwnd} peek={_peekItem?.SourceHwnd}/{item?.PeekPhase} " +
                $"cursor={cursor.X},{cursor.Y}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Tooltips open beyond the dock edge (WPF flips them to the other side when there is no room),
    // so they never cover an icon or the dock.
    private void DockToolTip_Opening(object sender, ToolTipEventArgs e)
    {
        if (sender is not FrameworkElement target || _isDraggingDock)
        {
            e.Handled = true;
            return;
        }

        // The preview already names a window, and one stays up between tiles: a tile tooltip would cover it.
        if (target.Tag is ShelvedWindow && _previewWindow is { IsActivePreviewVisible: true })
        {
            e.Handled = true;
            return;
        }

        var origin = target.TransformToAncestor(DockSurface).Transform(default);
        var horizontal = _dockOrientation == DockOrientation.Horizontal;
        ToolTipService.SetPlacement(target, horizontal
            ? System.Windows.Controls.Primitives.PlacementMode.Top
            : System.Windows.Controls.Primitives.PlacementMode.Right);
        ToolTipService.SetPlacementRectangle(target, horizontal
            ? new Rect(0, -origin.Y - 6, target.ActualWidth, DockSurface.ActualHeight + 12)
            : new Rect(-origin.X - 6, 0, DockSurface.ActualWidth + 12, target.ActualHeight));
    }

    // Dock icon interactions
    private void Card_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not ShelvedWindow item)
        {
            return;
        }

        _cardElements[item] = card;
        if (item.IsShelvingTransactionPending)
        {
            card.Opacity = 1;
            card.RenderTransform = new ScaleTransform(1, 1);
            return;
        }

        card.Opacity = 0;
        card.RenderTransform = new ScaleTransform(0.9, 0.9);
        AnimateDouble(card, UIElement.OpacityProperty, 1, IconEntryAnimationMs);
        if (card.RenderTransform is ScaleTransform scale)
        {
            AnimateDouble(scale, ScaleTransform.ScaleXProperty, 1, IconEntryAnimationMs);
            AnimateDouble(scale, ScaleTransform.ScaleYProperty, 1, IconEntryAnimationMs);
        }
    }

    private void Card_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ShelvedWindow item })
        {
            _cardElements.Remove(item);
        }
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Prevent DockSurface from starting a window drag when clicking an icon tile.
        e.Handled = true;
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (GetItemFromSender(sender) is not { } item)
        {
            return;
        }

        e.Handled = true;
        AbandonPeekFor(item);
        ClearHoverPreviewImmediate();
        _shelver?.Restore(item);
    }

    private void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isDraggingDock || _isShelfHidden || GetItemFromSender(sender) is not { } item)
        {
            TraceHover($"tile-enter ignored drag={_isDraggingDock} hidden={_isShelfHidden}");
            return;
        }

        TraceHover("tile-enter", item);
        if (_isHoverFadingOut &&
            ReferenceEquals(_hoveredItem, item) &&
            _previewWindow is { IsActivePreviewVisible: true })
        {
            _isHoverFadingOut = false;
            BeginHoverFadeIn(item);
        }

        _hoverStateMachine.OnIconEnter(item);
    }

    // If a leave was dropped, WPF still thinks the pointer is on the tile and raises no new enter when it
    // comes back, so movement on a tile that is neither pending nor shown counts as entering it.
    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (GetItemFromSender(sender) is { } item &&
            !_isDraggingDock &&
            !_isShelfHidden &&
            !ReferenceEquals(_hoverStateMachine.PendingItem, item) &&
            (_isHoverFadingOut || !ReferenceEquals(_hoverStateMachine.ActiveItem, item)))
        {
            TraceHover("tile-move without enter", item);
            Card_MouseEnter(sender, e);
        }
    }

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        var item = GetItemFromSender(sender);
        TraceHover("tile-leave", item);
        _hoverStateMachine.OnIconLeave(item, _previewWindow?.IsCursorOverCard() == true);
    }

    private void PreviewWindow_PreviewMouseEntered(object? sender, EventArgs e)
    {
        TraceHover("preview-enter");
        _hoverStateMachine.OnPreviewEnter();
        BeginPeekForHoveredItem();
        if (_isHoverFadingOut &&
            _hoveredItem is { } active &&
            _previewWindow is { IsActivePreviewVisible: true })
        {
            _isHoverFadingOut = false;
            BeginHoverFadeIn(active);
        }
    }

    private void PreviewWindow_PreviewMouseLeft(object? sender, EventArgs e)
    {
        TraceHover("preview-leave");
        _hoverStateMachine.OnPreviewLeave(IsCursorOverHoveredIconOrPreview());
        SchedulePeekDismiss();
    }

    private void PreviewWindow_PreviewClicked(object? sender, ShelvedWindow item)
    {
        AbandonPeek();
        ClearHoverPreviewImmediate();
        _shelver?.Restore(item);
    }

    private void PreviewWindow_RestoreRequested(object? sender, ShelvedWindow item)
    {
        AbandonPeek();
        ClearHoverPreviewImmediate();
        _shelver?.Restore(item);
    }

    private void PreviewWindow_CloseSourceRequested(object? sender, ShelvedWindow item)
    {
        AbandonPeek();
        ClearHoverPreviewImmediate();
        _shelver?.CloseSource(item);
    }

    private void PreviewWindow_RemoveRequested(object? sender, ShelvedWindow item)
    {
        AbandonPeek();
        ClearHoverPreviewImmediate();
        _shelver?.Remove(item, restoreIfAlive: true);
    }

    private void BeginPeekForHoveredItem()
    {
        _peekDismissTimer.Stop();
        if (!SettingsService.Current.PeekEnabled ||
            _hoveredItem is not { } item ||
            _shelver is null ||
            _previewWindow is not { IsActivePreviewVisible: true })
        {
            return;
        }

        if (_peekItem is not null && !ReferenceEquals(_peekItem, item))
        {
            EndPeekNow();
        }

        var began = _shelver.BeginWindowPeek(item);
        if (began)
        {
            _peekItem = item;
        }

        TraceHover($"peek-begin ok={began}", item);
    }

    private void SchedulePeekDismiss()
    {
        if (_peekItem is { } item && _shelver?.RequestPeekDismiss(item) == true)
        {
            _peekDismissTimer.Stop();
            _peekDismissTimer.Start();
        }
    }

    private void PeekDismissTimer_Tick(object? sender, EventArgs e)
    {
        _peekDismissTimer.Stop();
        if (_peekItem is not { } item || _shelver is null)
        {
            return;
        }

        if (_previewWindow?.IsCursorOverCard() == true)
        {
            // Pointer came back before the delay elapsed: cancel the pending hide.
            _shelver.BeginWindowPeek(item);
            return;
        }

        TraceHover("peek-dismiss-tick", item);
        if (_shelver.EndWindowPeek(item) || item.PeekPhase == PeekPhase.Shelved)
        {
            _peekItem = null;
        }
    }

    // Park the peeked window right now (preview closed or moved to another card).
    private void EndPeekNow()
    {
        _peekDismissTimer.Stop();
        if (_peekItem is { } item)
        {
            TraceHover("peek-end-now", item);
            _shelver?.EndWindowPeek(item, force: true);
            _peekItem = null;
        }
    }

    // Permanent restore/removal/shutdown: forget Peek state without parking the window again.
    private void AbandonPeek()
    {
        _peekDismissTimer.Stop();
        if (_peekItem is { } item)
        {
            _shelver?.ResetPeekState(item);
            _peekItem = null;
        }
    }

    private void AbandonPeekFor(ShelvedWindow item)
    {
        if (ReferenceEquals(_peekItem, item))
        {
            AbandonPeek();
        }
    }

    private void PreviewWindow_ContextMenuStateChanged(object? sender, bool isOpen)
    {
        _isContextMenuOpen = isOpen;
        if (isOpen)
        {
            _hoverHideTimer.Stop();
        }
        else
        {
            ScheduleHoverPreviewHide();
        }
    }

    private void PreviewWindow_SurfaceSizeChanged(object? sender, EventArgs e)
    {
        QueueThumbnailRefresh();
    }

    private void DockItemsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_dockOrientation == DockOrientation.Horizontal)
        {
            DockItemsScroll.ScrollToHorizontalOffset(DockItemsScroll.HorizontalOffset - (e.Delta / 3.0));
            e.Handled = true;
        }
    }

    private void FullShelfScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.HorizontalChange) > 0 || Math.Abs(e.VerticalChange) > 0)
        {
            _hoverStateMachine.OnIconLeave(
                _hoverStateMachine.PendingItem,
                _previewWindow?.IsCursorOverCard() == true);
        }

        QueueThumbnailRefresh();
    }

    private void DockContextMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        _isContextMenuOpen = true;
        _hoverHideTimer.Stop();
    }

    private void DockContextMenu_Closing(object sender, ContextMenuEventArgs e)
    {
        _isContextMenuOpen = false;
        ScheduleHoverPreviewHide();
    }

    private void ToggleOrientationMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetOrientation(_dockOrientation == DockOrientation.Horizontal
            ? DockOrientation.Vertical
            : DockOrientation.Horizontal);
    }

    internal DockOrientation CurrentOrientation => _dockOrientation;

    internal void SetOrientation(DockOrientation orientation)
    {
        if (orientation == _dockOrientation)
        {
            return;
        }

        ClearHoverPreviewImmediate();
        _dockOrientation = orientation;

        OnPropertyChanged(nameof(DockStackOrientation));
        OnPropertyChanged(nameof(GripWidth));
        OnPropertyChanged(nameof(GripHeight));
        OnPropertyChanged(nameof(GripMargin));
        OnPropertyChanged(nameof(IconItemMargin));
        OnPropertyChanged(nameof(IconListMargin));
        OnPropertyChanged(nameof(ToggleOrientationMenuText));

        PositionShelfWindow(animate: false);
        SaveDockState();
    }

    internal void ResetDockPosition()
    {
        ClearHoverPreviewImmediate();
        _hasCustomDockPosition = false;
        _anchorX = _anchorY = null;
        _monitor = MonitorService.GetMonitors().FirstOrDefault(m => m.IsPrimary, _monitor);
        PositionShelfWindow(animate: false);
        SaveDockState();
    }

    // Appearance and timing only. The preview is closed first, so no thumbnail or Peek state is
    // carried across a layout change; the dock window is resized in place, never recreated.
    private void ApplySettings()
    {
        // A purely visual change (theme, colours, shadow) restyles live, so an open preview and Peek stay up.
        var s = SettingsService.Current;
        var layout = (s.IconSize, s.TileSpacing, s.PreviewScale, s.PeekEnabled);
        if (layout != _appliedLayout)
        {
            _appliedLayout = layout;
            ClearHoverPreviewImmediate();
        }

        _hoverShowTimer.Interval = TimeSpan.FromMilliseconds(SettingsService.Current.HoverDelayMs);
        _hoverHideTimer.Interval = TimeSpan.FromMilliseconds(SettingsService.Current.DismissDelayMs);
        OnPropertyChanged(nameof(IconItemMargin));
        OnPropertyChanged(nameof(IconListMargin));

        // A live tile-size change leaves the tile row with its old measurement (clipped icons), so mark it
        // dirty before positioning; PositionShelfWindow lays it out before the window itself is resized.
        Remeasure(DockSurface);
        PositionShelfWindow(animate: false);
    }

    private static void Remeasure(DependencyObject node)
    {
        if (node is UIElement element)
        {
            element.InvalidateMeasure();
            element.InvalidateArrange();
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            Remeasure(VisualTreeHelper.GetChild(node, i));
        }
    }

    private void SettingsMenuItem_Click(object sender, RoutedEventArgs e) => SettingsWindow.ShowFor(this);

    private void SyncShadow(NativeMethods.RECT dockBoundsPx, bool visible)
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        _shadow ??= new ShadowWindow();
        _shadow.Sync(
            _windowHandle,
            dockBoundsPx,
            _monitor.DpiX / 96.0,
            SettingsService.Current.CornerRadius,
            visible ? SettingsService.Current.ShadowIntensity : 0);
    }

    private void HideDockMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetShelfHidden(true);
    }

    private void RestoreAllMenuItem_Click(object sender, RoutedEventArgs e)
    {
        RestoreAllShelvedWindows();
    }

    // Application shutdown, not Restore All: the dock closes (stopping timers, hooks, hotkeys, shadow and
    // preview), then App.OnExit disposes the coordinator, which restores every window and releases thumbnails.
    private void ExitMenuItem_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    internal void RestoreAllShelvedWindows()
    {
        AbandonPeek();
        ClearHoverPreviewImmediate();
        _coordinator.RestoreAllWindows();
        ParkWhenEmpty();
    }

    private void RestoreMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (GetItemFromContextMenu(sender) is { } item)
        {
            AbandonPeekFor(item);
            ClearHoverPreviewImmediate();
            _shelver?.Restore(item);
        }
    }

    private void CloseSourceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (GetItemFromContextMenu(sender) is { } item)
        {
            ClearHoverPreviewImmediate();
            _shelver?.CloseSource(item);
        }
    }

    private void RemoveCardMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (GetItemFromContextMenu(sender) is { } item)
        {
            ClearHoverPreviewImmediate();
            _shelver?.Remove(item, restoreIfAlive: true);
        }
    }

    private void EnableCodexTrackingMenuItem_Click(object sender, RoutedEventArgs e)
    {
        InstallAgentHooks(AgentHookInstaller.EnableCodexTracking);
    }

    private void EnableClaudeTrackingMenuItem_Click(object sender, RoutedEventArgs e)
    {
        InstallAgentHooks(AgentHookInstaller.EnableClaudeTracking);
    }

    private void EnableAllAgentTrackingMenuItem_Click(object sender, RoutedEventArgs e)
    {
        InstallAgentHooks(AgentHookInstaller.EnableAllTracking);
    }

    private void InstallAgentHooks(Func<AgentHookInstallResult> install)
    {
        try
        {
            var result = install();
            StatusMessage = result.Message;
            if (!result.Success)
            {
                SystemSounds.Exclamation.Play();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = ex.Message;
            SystemSounds.Exclamation.Play();
        }
    }

    // Hover live preview management
    private void HoverShowTimer_Tick(object? sender, EventArgs e)
    {
        var item = _hoverStateMachine.OnShowTimerTick(candidate =>
            !_isDraggingDock &&
            !_isShelfHidden &&
            ShouldShowDock &&
            Items.Contains(candidate) &&
            _cardElements.TryGetValue(candidate, out var card) &&
            card.IsVisible);

        if (item is null)
        {
            TraceHover("show-tick rejected");
            return;
        }

        TraceHover("show-tick", item);
        ShowHoverPreview(item);
    }

    private HoverPreviewWindow? EnsureHoverPreviewWindowReady()
    {
        if (_previewWindow is null)
        {
            var previewWindow = new HoverPreviewWindow();
            previewWindow.PreviewMouseEntered += PreviewWindow_PreviewMouseEntered;
            previewWindow.PreviewMouseLeft += PreviewWindow_PreviewMouseLeft;
            previewWindow.PreviewClicked += PreviewWindow_PreviewClicked;
            previewWindow.RestoreRequested += PreviewWindow_RestoreRequested;
            previewWindow.CloseSourceRequested += PreviewWindow_CloseSourceRequested;
            previewWindow.RemoveRequested += PreviewWindow_RemoveRequested;
            previewWindow.ContextMenuStateChanged += PreviewWindow_ContextMenuStateChanged;
            previewWindow.SurfaceSizeChanged += PreviewWindow_SurfaceSizeChanged;
            _previewWindow = previewWindow;
        }

        var hiddenLeftDip = (int)Math.Round(GetHiddenShelfLeft());
        var hiddenTopDip = (int)Math.Round(ScalePixelToDip(_monitor.WorkArea.Top, _monitor.DpiY));
        _previewWindow.EnsureReady(this, hiddenLeftDip, hiddenTopDip);
        return _previewWindow;
    }

    private void ShowHoverPreview(ShelvedWindow item)
    {
        _hoverRefreshTimer.Stop();
        StopHoverFadeLoop();
        _isHoverFadingIn = false;
        _isHoverFadingOut = false;

        if (_isShelfHidden || !ShouldShowDock)
        {
            _hoverStateMachine.ResetAll();
            return;
        }

        if (_hoveredItem is not null && !ReferenceEquals(_hoveredItem, item))
        {
            EndPeekNow();
            _shelver?.ReleaseHoverPreviewThumbnail(_hoveredItem);
        }

        var previewWindow = EnsureHoverPreviewWindowReady();
        if (previewWindow is null || previewWindow.WindowHandle == IntPtr.Zero)
        {
            _hoverStateMachine.ResetAll();
            return;
        }

        _hoverStateMachine.SetActiveDirectly(item);
        _hoveredItem = item;
        item.MarkAttentionSeen();
        _shelver?.RefreshSourceMetadataForPreview(item, previewWindow.WindowHandle);

        if (!item.IsSourceAlive)
        {
            ClearHoverPreviewImmediate();
            return;
        }

        var previewRectDip = PrepareHoverPreviewLayoutDip(item, previewWindow);
        var (leftPx, topPx, widthPx, heightPx) = ToPixelBounds(previewRectDip);

        // Establish the dedicated preview HWND's exact final bounds before registering and binding the DWM
        // thumbnail so frame 1 composites at the final destination. A preview that is already on screen keeps
        // its opacity: starting again from 0 makes it blink out whenever the next one beats the dismissal.
        var startOpacity = previewWindow.IsActivePreviewVisible ? previewWindow.Opacity : 0;
        item.IsThumbnailVisible = true;
        _isPreparingHoverPreview = true;
        _isHoverFadingIn = true;
        _isHoverFadingOut = false;
        _lastUpdatedThumbnailHandle = IntPtr.Zero;
        _lastUpdatedThumbnailDest = default;
        _lastUpdatedThumbnailOpacity = 0;

        _suppressQueuedThumbnailRefresh = true;
        try
        {
            previewWindow.ApplyBoundsPx(leftPx, topPx, widthPx, heightPx, startOpacity);
            _shelver?.PrepareHoverPreview(item, previewWindow.WindowHandle);
            UpdateThumbnailDestination(item);
            _lastHoveredSourceSize = item.LastThumbnailSourceSize;
            BeginHoverFadeIn(item);
        }
        finally
        {
            _isPreparingHoverPreview = false;
            _suppressQueuedThumbnailRefresh = false;
        }

        _hoverRefreshTimer.Start();
        if (_cardElements.TryGetValue(item, out var tile) && tile.ToolTip is System.Windows.Controls.ToolTip tip)
        {
            tip.IsOpen = false;
        }

        TraceHover($"shown thumb={item.ThumbnailHandle != IntPtr.Zero} source={item.LastThumbnailSourceSize.Width}x{item.LastThumbnailSourceSize.Height} update={item.LastDwmUpdateResult}", item);
    }

    private void BeginHoverFadeIn(ShelvedWindow item)
    {
        _isHoverFadingOut = false;
        _isHoverFadingIn = true;
        _hoverFadeStartOpacity = _previewWindow?.Opacity ?? 0;
        _hoverFadeStartedUtc = DateTime.UtcNow;
        EnsureHoverFadeLoop();
        if (!_hoverRefreshTimer.IsEnabled)
        {
            _hoverRefreshTimer.Start();
        }
    }

    private void BeginDismissHoverPreview()
    {
        if (_hoveredItem is not { } item || _previewWindow is not { IsActivePreviewVisible: true } previewWindow)
        {
            CompleteDismissHoverPreview();
            return;
        }

        TraceHover("dismiss-begin", item);
        _hoverRefreshTimer.Stop();
        _isHoverFadingIn = false;
        _isHoverFadingOut = true;
        _hoverFadeStartOpacity = previewWindow.Opacity;
        _hoverFadeStartedUtc = DateTime.UtcNow;
        EnsureHoverFadeLoop();
    }

    private void CompleteDismissHoverPreview()
    {
        _hoverRefreshTimer.Stop();
        StopHoverFadeLoop();
        _isHoverFadingIn = false;
        _isHoverFadingOut = false;

        var dismissed = _hoverStateMachine.CompleteDismiss();
        TraceHover("dismiss-complete", dismissed);
        var target = dismissed ?? _hoveredItem;
        if (target is not null)
        {
            CollapseHoverPreviewSurface(target);
        }
    }

    private void EnsureHoverFadeLoop()
    {
        if (_isHoverFadeRenderHooked)
        {
            return;
        }

        CompositionTarget.Rendering += OnHoverFadeRendering;
        _isHoverFadeRenderHooked = true;
    }

    private void StopHoverFadeLoop()
    {
        if (!_isHoverFadeRenderHooked)
        {
            return;
        }

        CompositionTarget.Rendering -= OnHoverFadeRendering;
        _isHoverFadeRenderHooked = false;
    }

    private void OnHoverFadeRendering(object? sender, EventArgs e)
    {
        if (_hoveredItem is not { } item || _previewWindow is not { IsActivePreviewVisible: true } previewWindow)
        {
            StopHoverFadeLoop();
            _isHoverFadingIn = false;
            _isHoverFadingOut = false;
            return;
        }

        if (_isHoverFadingIn)
        {
            var elapsedMs = (DateTime.UtcNow - _hoverFadeStartedUtc).TotalMilliseconds;
            var t = Math.Clamp(elapsedMs / HoverFadeInMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);
            var nextOpacity = _hoverFadeStartOpacity + ((1 - _hoverFadeStartOpacity) * eased);
            previewWindow.Opacity = nextOpacity;
            var alphaByte = (byte)Math.Round(nextOpacity * 255);
            _shelver?.SetThumbnailOpacity(item, alphaByte, visible: true);
            _lastUpdatedThumbnailOpacity = alphaByte;

            if (t >= 1)
            {
                StopHoverFadeLoop();
                _isHoverFadingIn = false;
                previewWindow.Opacity = 1;
                _shelver?.SetThumbnailOpacity(item, 255, visible: true);
                _lastUpdatedThumbnailOpacity = 255;
            }

            return;
        }

        if (_isHoverFadingOut)
        {
            var elapsedMs = (DateTime.UtcNow - _hoverFadeStartedUtc).TotalMilliseconds;
            var t = Math.Clamp(elapsedMs / HoverFadeOutMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 2);
            var nextOpacity = Math.Max(0, _hoverFadeStartOpacity * (1 - eased));
            previewWindow.Opacity = nextOpacity;
            var alphaByte = (byte)Math.Round(nextOpacity * 255);
            _shelver?.SetThumbnailOpacity(item, alphaByte, visible: nextOpacity > 0.01);
            _lastUpdatedThumbnailOpacity = alphaByte;

            if (t >= 1)
            {
                CompleteDismissHoverPreview();
            }

            return;
        }

        StopHoverFadeLoop();
    }

    private void HoverRefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (_hoveredItem is not { } item ||
            _previewWindow is not { IsActivePreviewVisible: true } previewWindow ||
            _isShelfHidden ||
            !ShouldShowDock)
        {
            _hoverRefreshTimer.Stop();
            return;
        }

        if (_shelver is not null && !_shelver.RefreshLivePreviewState(item))
        {
            ClearHoverPreviewImmediate();
            return;
        }

        // Windows can drop or badly delay a pointer-leave, which would leave the preview up until the mouse
        // next moved over Nook. Check the real cursor position and start the normal dismissal.
        if (_hoverStateMachine.State == HoverPreviewState.PreviewVisible &&
            !_isContextMenuOpen &&
            !IsCursorOverHoveredIconOrPreview())
        {
            TraceHover("pointer gone without leave", item);
            ScheduleHoverPreviewHide();
        }

        // Same safety net while Peek is showing the real window.
        if (_peekItem is not null && _previewWindow.IsCursorOverCard() == false)
        {
            SchedulePeekDismiss();
        }

        // Fallback completion if compositor rendering paused during a transition.
        if (_isHoverFadingIn && (DateTime.UtcNow - _hoverFadeStartedUtc).TotalMilliseconds >= HoverFadeInMs)
        {
            StopHoverFadeLoop();
            _isHoverFadingIn = false;
            previewWindow.Opacity = 1;
            _shelver?.SetThumbnailOpacity(item, 255, visible: true);
            _lastUpdatedThumbnailOpacity = 255;
        }
        else if (_isHoverFadingOut && (DateTime.UtcNow - _hoverFadeStartedUtc).TotalMilliseconds >= HoverFadeOutMs)
        {
            CompleteDismissHoverPreview();
            return;
        }

        var prevCardWidth = previewWindow.CardWidthDip;
        var prevHostHeight = previewWindow.HostHeightDip;
        var previewRectDip = PrepareHoverPreviewLayoutDip(item, previewWindow);
        var layoutChanged = Math.Abs(prevCardWidth - previewWindow.CardWidthDip) >= 1 ||
                            Math.Abs(prevHostHeight - previewWindow.HostHeightDip) >= 1;
        if (layoutChanged)
        {
            var (leftPx, topPx, widthPx, heightPx) = ToPixelBounds(previewRectDip);
            previewWindow.ApplyBoundsPx(leftPx, topPx, widthPx, heightPx, previewWindow.Opacity);
        }

        var sourceSizeChanged =
            item.LastThumbnailSourceSize.Width != _lastHoveredSourceSize.Width ||
            item.LastThumbnailSourceSize.Height != _lastHoveredSourceSize.Height;
        var handleChanged = item.ThumbnailHandle != _lastUpdatedThumbnailHandle;
        if (layoutChanged ||
            sourceSizeChanged ||
            handleChanged ||
            item.LastDwmQueryResult < 0 ||
            item.LastDwmUpdateResult < 0 ||
            _isHoverFadingIn ||
            _isHoverFadingOut)
        {
            _lastHoveredSourceSize = item.LastThumbnailSourceSize;
            UpdateThumbnailDestination(item);
        }

        if (_isHoverFadingIn || _isHoverFadingOut)
        {
            var alphaByte = (byte)Math.Round(previewWindow.Opacity * 255);
            _shelver?.SetThumbnailOpacity(item, alphaByte, visible: previewWindow.Opacity > 0.01);
            _lastUpdatedThumbnailOpacity = alphaByte;
        }
    }

    private void ScheduleHoverPreviewHide()
    {
        _hoverStateMachine.OnPreviewLeave(IsCursorOverHoveredIconOrPreview());
    }

    private void HoverHideTimer_Tick(object? sender, EventArgs e)
    {
        var shouldDismiss = _hoverStateMachine.OnHideTimerTick(_ =>
            _isContextMenuOpen || IsCursorOverHoveredIconOrPreview());
        if (!shouldDismiss)
        {
            return;
        }

        BeginDismissHoverPreview();
    }

    private void ClearHoverPreviewImmediate([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        TraceHover($"clear from {caller}");
        _hoverRefreshTimer.Stop();
        StopHoverFadeLoop();
        _isHoverFadingIn = false;
        _isHoverFadingOut = false;

        var active = _hoverStateMachine.ResetAll() ?? _hoveredItem;
        CollapseHoverPreviewSurface(active);
    }

    private void CollapseHoverPreviewSurface(ShelvedWindow? previous)
    {
        EndPeekNow();
        if (previous is not null)
        {
            _shelver?.ReleaseHoverPreviewThumbnail(previous);
        }

        _hoveredItem = null;
        _lastUpdatedThumbnailHandle = IntPtr.Zero;
        _lastUpdatedThumbnailDest = default;
        _previewWindow?.HideOffscreen(
            ScaleDipToPixel(GetHiddenShelfLeft(), _monitor.DpiX),
            _monitor.WorkArea.Top);
    }

    private bool IsCursorOverHoveredIconOrPreview()
    {
        if (_previewWindow?.IsCursorOverCard() == true)
        {
            return true;
        }

        if (_windowHandle == IntPtr.Zero || !NativeMethods.GetCursorPos(out var point))
        {
            return false;
        }

        try
        {
            var local = PointFromScreen(new Point(point.X, point.Y));
            return _hoveredItem is not null &&
                   _cardElements.TryGetValue(_hoveredItem, out var card) &&
                   IsPointInChildElement(card, local);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal void SetShelfHidden(bool hidden)
    {
        if (_isShelfHidden == hidden)
        {
            return;
        }

        if (hidden)
        {
            ClearHoverPreviewImmediate();
            SetWindowThumbnailsVisible(false);
        }

        _isShelfHidden = hidden;
        StatusMessage = hidden ? "Dock hidden" : "Dock visible";
        PositionShelfWindow(animate: true);
    }

    private void ToggleShelfVisibility()
    {
        SetShelfHidden(!_isShelfHidden);
    }

    private bool ShouldShowDock => Items.Count > 0 && !_isShelfHidden;

    internal bool IsDockShown => ShouldShowDock;

    private void SetWindowThumbnailsVisible(bool visible)
    {
        if (_shelver is null)
        {
            return;
        }

        if (!visible && _lastThumbnailsVisibleState == false)
        {
            return;
        }

        _lastThumbnailsVisibleState = visible && _hoveredItem is not null;
        foreach (var item in Items)
        {
            var isActiveHovered = visible && ReferenceEquals(item, _hoveredItem);
            if (!isActiveHovered)
            {
                _shelver.HideThumbnail(item);
                continue;
            }

            if (_isPreparingHoverPreview || _isHoverFadingIn || _isHoverFadingOut)
            {
                continue;
            }

            var previewOpacity = _previewWindow?.Opacity ?? 0;
            var alphaByte = (byte)Math.Round(Math.Clamp(previewOpacity, 0, 1) * 255);
            _shelver.SetThumbnailOpacity(item, alphaByte, visible: IsHoverPreviewActive && alphaByte > 0);
        }
    }

    private void PositionShelfWindow(bool animate = true)
    {
        if (_windowHandle == IntPtr.Zero || _isDraggingDock)
        {
            return;
        }

        var shouldShowDock = ShouldShowDock;
        RootSurface.IsHitTestVisible = shouldShowDock;
        SetWindowThumbnailsVisible(shouldShowDock);

        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var dockWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var dockHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));

        DockSurface.Width = dockWidthDip;
        DockSurface.Height = dockHeightDip;

        var scrollMaxMainDip = Math.Max(
            DockLayoutGeometry.IconSizeDip,
            (_dockOrientation == DockOrientation.Horizontal ? dockWidthDip : dockHeightDip)
            - (DockLayoutGeometry.DockPaddingDip * 2) - 2
            - DockLayoutGeometry.GripThicknessDip
            - DockLayoutGeometry.GripGapDip);
        if (_dockOrientation == DockOrientation.Horizontal)
        {
            DockItemsScroll.MaxWidth = scrollMaxMainDip;
            DockItemsScroll.MaxHeight = double.PositiveInfinity;
        }
        else
        {
            DockItemsScroll.MaxHeight = scrollMaxMainDip;
            DockItemsScroll.MaxWidth = double.PositiveInfinity;
        }

        Canvas.SetLeft(DockSurface, 0);
        Canvas.SetTop(DockSurface, 0);

        if (!shouldShowDock)
        {
            var hiddenLeftDip = ScalePixelToDip(GetHiddenShelfLeft(), _monitor.DpiX);
            var hiddenTopDip = ScalePixelToDip(_monitor.WorkArea.Top, _monitor.DpiY);
            ApplyWindowPlacement(hiddenLeftDip, hiddenTopDip, dockWidthDip, dockHeightDip, targetOpacity: 0, animate);
            return;
        }

        var (dockLeftPx, dockTopPx) = GetClampedDockOriginPx(dockWidthPx, dockHeightPx);
        _dockLeftPx = dockLeftPx;
        _dockTopPx = dockTopPx;

        var dockRectDip = new Rect(
            ScalePixelToDip(dockLeftPx, _monitor.DpiX),
            ScalePixelToDip(dockTopPx, _monitor.DpiY),
            dockWidthDip,
            dockHeightDip);

        ApplyWindowPlacement(
            dockRectDip.Left,
            dockRectDip.Top,
            dockRectDip.Width,
            dockRectDip.Height,
            targetOpacity: 1,
            animate);

        if (_hoveredItem is { } hovered && _previewWindow is { IsActivePreviewVisible: true } previewWindow)
        {
            var previewRectDip = PrepareHoverPreviewLayoutDip(hovered, previewWindow, dockRectDip);
            var (leftPx, topPx, widthPx, heightPx) = ToPixelBounds(previewRectDip);
            previewWindow.ApplyBoundsPx(leftPx, topPx, widthPx, heightPx, previewWindow.Opacity);
            UpdateThumbnailDestination(hovered);
        }
    }

    private void ApplyWindowPlacement(
        double leftDip,
        double topDip,
        double widthDip,
        double heightDip,
        double targetOpacity,
        bool animate)
    {
        var leftPx = ScaleDipToPixel(leftDip, _monitor.DpiX);
        var topPx = ScaleDipToPixel(topDip, _monitor.DpiY);
        var widthPx = Math.Max(1, ScaleDipToPixel(widthDip, _monitor.DpiX));
        var heightPx = Math.Max(1, ScaleDipToPixel(heightDip, _monitor.DpiY));
        var targetBoundsPx = new NativeMethods.RECT(leftPx, topPx, leftPx + widthPx, topPx + heightPx);

        // The shadow depends on settings as well as bounds, so refresh it even when nothing moved.
        if (_hasAppliedWindowBounds && _lastAppliedBoundsPx.Equals(targetBoundsPx))
        {
            SyncShadow(targetBoundsPx, targetOpacity > 0.5);
        }

        if (!animate &&
            _hasAppliedWindowBounds &&
            _lastAppliedBoundsPx.Equals(targetBoundsPx) &&
            Math.Abs(_lastAppliedOpacity - targetOpacity) < 0.001 &&
            Math.Abs(Opacity - targetOpacity) < 0.001)
        {
            return;
        }

        var generation = ++_shelfAnimationGeneration;
        if (!animate || !IsLoaded)
        {
            BeginAnimation(Window.LeftProperty, null);
            BeginAnimation(Window.TopProperty, null);
            BeginAnimation(FrameworkElement.WidthProperty, null);
            BeginAnimation(FrameworkElement.HeightProperty, null);
            BeginAnimation(UIElement.OpacityProperty, null);
            Opacity = targetOpacity;

            if (_windowHandle != IntPtr.Zero)
            {
                // Lay out the new content first: resizing the HWND paints whatever the visual tree holds now.
                UpdateLayout();

                // Apply move + size in one atomic SetWindowPos call instead of 4 separate WPF Left/Top/Width/Height updates.
                NativeMethods.SetWindowPos(
                    _windowHandle,
                    NativeMethods.HWND_TOPMOST,
                    leftPx,
                    topPx,
                    widthPx,
                    heightPx,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOCOPYBITS);
            }
            else
            {
                Left = leftDip;
                Top = topDip;
                Width = widthDip;
                Height = heightDip;
            }

            _lastAppliedBoundsPx = targetBoundsPx;
            _lastAppliedOpacity = targetOpacity;
            _hasAppliedWindowBounds = true;
            SyncShadow(targetBoundsPx, targetOpacity > 0.5);
            return;
        }

        BeginAnimation(Window.LeftProperty, null);
        BeginAnimation(Window.TopProperty, null);
        BeginAnimation(FrameworkElement.WidthProperty, null);
        BeginAnimation(FrameworkElement.HeightProperty, null);
        Left = leftDip;
        Top = topDip;
        Width = widthDip;
        Height = heightDip;

        _lastAppliedBoundsPx = targetBoundsPx;
        _lastAppliedOpacity = targetOpacity;
        _hasAppliedWindowBounds = true;
        SyncShadow(targetBoundsPx, targetOpacity > 0.5);

        var durationMs = targetOpacity > 0.5 ? DockFadeInMs : DockFadeOutMs;
        AnimateDouble(this, UIElement.OpacityProperty, targetOpacity, durationMs, () =>
        {
            if (generation == _shelfAnimationGeneration && !ShouldShowDock)
            {
                SetWindowThumbnailsVisible(false);
            }

            QueueThumbnailRefresh();
        });
    }

    private Rect GetCurrentDockRectDip()
    {
        var (dockWidthDip, dockHeightDip) = GetDockSizeDip();
        var dockWidthPx = Math.Max(1, ScaleDipToPixel(dockWidthDip, _monitor.DpiX));
        var dockHeightPx = Math.Max(1, ScaleDipToPixel(dockHeightDip, _monitor.DpiY));
        var (dockLeftPx, dockTopPx) = GetClampedDockOriginPx(dockWidthPx, dockHeightPx);
        _dockLeftPx = dockLeftPx;
        _dockTopPx = dockTopPx;
        return new Rect(
            ScalePixelToDip(dockLeftPx, _monitor.DpiX),
            ScalePixelToDip(dockTopPx, _monitor.DpiY),
            dockWidthDip,
            dockHeightDip);
    }

    private Rect PrepareHoverPreviewLayoutDip(ShelvedWindow item, HoverPreviewWindow previewWindow) =>
        PrepareHoverPreviewLayoutDip(item, previewWindow, GetCurrentDockRectDip());

    private Rect PrepareHoverPreviewLayoutDip(
        ShelvedWindow item,
        HoverPreviewWindow previewWindow,
        Rect dockRectDip)
    {
        var workLeftDip = ScalePixelToDip(_monitor.WorkArea.Left, _monitor.DpiX);
        var workTopDip = ScalePixelToDip(_monitor.WorkArea.Top, _monitor.DpiY);
        var workRightDip = ScalePixelToDip(_monitor.WorkArea.Right, _monitor.DpiX);
        var workBottomDip = ScalePixelToDip(_monitor.WorkArea.Bottom, _monitor.DpiY);
        var maxWidthDip = Math.Max(180, (workRightDip - workLeftDip) - (HoverPreviewLayout.WorkAreaMarginDip * 2));
        var maxHeightDip = Math.Max(120, (workBottomDip - workTopDip) - (HoverPreviewLayout.WorkAreaMarginDip * 2));

        var (cardWidthDip, hostHeightDip) = HoverPreviewLayout.ComputeAdaptiveCardSizeDip(item, _monitor);
        var previewSizeDip = previewWindow.PrepareContent(
            item,
            Math.Min(cardWidthDip, maxWidthDip),
            hostHeightDip,
            maxHeightDip);

        var iconCenterScreenDip = new Point(
            dockRectDip.Left + (dockRectDip.Width / 2),
            dockRectDip.Top + (dockRectDip.Height / 2));
        if (_cardElements.TryGetValue(item, out var card) && card.IsVisible && card.ActualWidth > 0)
        {
            try
            {
                var rel = card.TransformToAncestor(DockSurface)
                    .Transform(new Point(card.ActualWidth / 2, card.ActualHeight / 2));
                iconCenterScreenDip = new Point(dockRectDip.Left + rel.X, dockRectDip.Top + rel.Y);
            }
            catch (InvalidOperationException)
            {
            }
        }

        return HoverPreviewLayout.ComputePreviewRectDip(
            dockRectDip,
            iconCenterScreenDip,
            previewSizeDip.Width,
            previewSizeDip.Height,
            _dockOrientation,
            _monitor);
    }

    private (int LeftPx, int TopPx, int WidthPx, int HeightPx) ToPixelBounds(Rect rectDip)
    {
        var leftPx = ScaleDipToPixel(rectDip.Left, _monitor.DpiX);
        var topPx = ScaleDipToPixel(rectDip.Top, _monitor.DpiY);
        var widthPx = Math.Max(1, ScaleDipToPixel(rectDip.Width, _monitor.DpiX));
        var heightPx = Math.Max(1, ScaleDipToPixel(rectDip.Height, _monitor.DpiY));
        return (leftPx, topPx, widthPx, heightPx);
    }

    private (double WidthDip, double HeightDip) GetDockSizeDip()
    {
        var maxWidthDip = Math.Max(
            DockLayoutGeometry.DockCrossAxisDip,
            ScalePixelToDip(_monitor.WorkArea.Width, _monitor.DpiX) - 16);
        var maxHeightDip = Math.Max(
            DockLayoutGeometry.DockCrossAxisDip,
            ScalePixelToDip(_monitor.WorkArea.Height, _monitor.DpiY) - 16);
        return DockLayoutGeometry.ComputeDockSizeDip(
            Items.Count,
            _dockOrientation,
            maxWidthDip,
            maxHeightDip);
    }

    private (int LeftPx, int TopPx) GetClampedDockOriginPx(int dockWidthPx, int dockHeightPx)
    {
        if (!_hasCustomDockPosition)
        {
            var bottomMarginPx = ScaleDipToPixel(DockLayoutGeometry.DefaultBottomMarginDip, _monitor.DpiY);
            return DockLayoutGeometry.ComputeDefaultOriginPx(_monitor, dockWidthPx, dockHeightPx, bottomMarginPx);
        }

        // State saved before anchors existed: derive them from the saved position once.
        if (_anchorX is null || _anchorY is null)
        {
            (_dockLeftPx, _dockTopPx) = DockLayoutGeometry.ClampOriginToWorkArea(
                _dockLeftPx, _dockTopPx, dockWidthPx, dockHeightPx, _monitor.WorkArea);
            CaptureDockAnchor(dockWidthPx, dockHeightPx);
        }

        return DockLayoutGeometry.ClampOriginToWorkArea(
            _anchorX!.Resolve(dockWidthPx, _monitor.WorkArea.Left, _monitor.WorkArea.Right),
            _anchorY!.Resolve(dockHeightPx, _monitor.WorkArea.Top, _monitor.WorkArea.Bottom),
            dockWidthPx,
            dockHeightPx,
            _monitor.WorkArea);
    }

    private void CaptureDockAnchor(int dockWidthPx, int dockHeightPx)
    {
        _anchorX = AxisAnchor.Capture(_dockLeftPx, dockWidthPx, _monitor.WorkArea.Left, _monitor.WorkArea.Right);
        _anchorY = AxisAnchor.Capture(_dockTopPx, dockHeightPx, _monitor.WorkArea.Top, _monitor.WorkArea.Bottom);
    }

    private void LoadPersistedDockState()
    {
        var saved = DockLayoutPersistence.Load();
        if (saved is null)
        {
            return;
        }

        _dockOrientation = saved.Orientation;
        _hasCustomDockPosition = saved.HasCustomPosition;
        _dockLeftPx = saved.LeftPx;
        _dockTopPx = saved.TopPx;
        _anchorX = saved.AnchorX;
        _anchorY = saved.AnchorY;

        var monitors = MonitorService.GetMonitors();
        if (monitors.Count == 0)
        {
            return;
        }

        _monitor = MonitorGeometry.FindByKey(saved.MonitorKey, monitors)
            ?? DockLayoutGeometry.ResolveMonitorForPoint(saved.LeftPx, saved.TopPx, monitors, _monitor);
    }

    private void SaveDockState()
    {
        DockLayoutPersistence.Save(new DockSavedState(
            _monitor.Key,
            _dockLeftPx,
            _dockTopPx,
            _dockOrientation,
            _hasCustomDockPosition,
            _anchorX,
            _anchorY));
    }

    // DWM thumbnail positioning
    private void QueueThumbnailRefresh()
    {
        if (_thumbnailRefreshQueued || _suppressQueuedThumbnailRefresh || _isPreparingHoverPreview)
        {
            return;
        }

        _thumbnailRefreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _thumbnailRefreshQueued = false;
            UpdateThumbnailDestinations();
        }, DispatcherPriority.Render);
    }

    private void UpdateThumbnailDestinations()
    {
        if (_shelver is null || _windowHandle == IntPtr.Zero)
        {
            return;
        }

        if (_hoveredItem is { } hovered && Items.Contains(hovered))
        {
            UpdateThumbnailDestination(hovered);
            return;
        }

        if (_lastThumbnailsVisibleState != false)
        {
            foreach (var item in Items)
            {
                UpdateThumbnailDestination(item);
            }
        }
    }

    private void UpdateThumbnailDestination(ShelvedWindow item)
    {
        if (_shelver is null || _windowHandle == IntPtr.Zero)
        {
            return;
        }

        if (!ReferenceEquals(item, _hoveredItem))
        {
            _shelver.HideThumbnail(item);
            return;
        }

        if (TryGetPreviewBounds(item, out var thumbnailHostBounds, out var visibleThumbnailBounds))
        {
            var previewOpacity = _previewWindow?.Opacity ?? 0;
            var opacityByte = (_isHoverFadingIn || _isHoverFadingOut)
                ? (byte)Math.Round(Math.Clamp(previewOpacity, 0, 1) * 255)
                : (byte)255;

            if (item.ThumbnailHandle == _lastUpdatedThumbnailHandle &&
                item.ThumbnailHandle != IntPtr.Zero &&
                _lastUpdatedThumbnailDest.Equals(visibleThumbnailBounds) &&
                _lastUpdatedThumbnailOpacity == opacityByte &&
                item.LastDwmQueryResult >= 0 &&
                item.LastDwmUpdateResult >= 0)
            {
                return;
            }

            _shelver.UpdateThumbnailDestination(item, thumbnailHostBounds, visibleThumbnailBounds, opacityByte);
            _lastUpdatedThumbnailHandle = item.ThumbnailHandle;
            _lastUpdatedThumbnailDest = visibleThumbnailBounds;
            _lastUpdatedThumbnailOpacity = opacityByte;
            return;
        }

        _shelver.HideThumbnail(item);
    }

    private bool TryGetPreviewBounds(
        ShelvedWindow item,
        out NativeMethods.RECT thumbnailHostBounds,
        out NativeMethods.RECT visibleThumbnailBounds)
    {
        thumbnailHostBounds = default;
        visibleThumbnailBounds = default;

        if (!ReferenceEquals(item, _hoveredItem) || _previewWindow is not { IsActivePreviewVisible: true } previewWindow)
        {
            return false;
        }

        return previewWindow.TryGetSurfaceBounds(
            _monitor.DpiX,
            _monitor.DpiY,
            out thumbnailHostBounds,
            out visibleThumbnailBounds);
    }

    private static double GetHiddenShelfLeft()
    {
        var bounds = MonitorGeometry.GetCompleteVirtualDesktopBounds(
            NativeMethods.GetVirtualScreenRect(),
            MonitorService.GetMonitors());
        return MonitorGeometry.GetHiddenShelfLeft(bounds, HiddenOffset);
    }

    private static int ScaleDipToPixel(double value, uint dpi) =>
        (int)Math.Round(value * Math.Max(1, dpi) / 96.0);

    private static double ScalePixelToDip(double value, uint dpi) =>
        value * 96.0 / Math.Max(1, dpi);

    // Drag-to-shelf edge hotzone (preserved from upstream)
    private void DragShelfTimer_Tick(object? sender, EventArgs e)
    {
        var leftButtonDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & unchecked((short)0x8000)) != 0;
        if (!leftButtonDown)
        {
            ResetDragShelfCandidate();
            _dragShelfTriggeredWhilePressed = false;
            if (_moveSizeWinEventHook != IntPtr.Zero)
            {
                _dragShelfTimer.Stop();
            }
            return;
        }

        if (_isDraggingDock ||
            _dragShelfTriggeredWhilePressed ||
            !NativeMethods.GetCursorPos(out var point) ||
            !IsPointInDragShelfHotZone(point))
        {
            ResetDragShelfCandidate();
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero ||
            foreground == _windowHandle ||
            !NativeMethods.IsNormalAppWindow(foreground, _windowHandle, out _) ||
            !IsLikelyTitleBandDrag(foreground, point))
        {
            ResetDragShelfCandidate();
            return;
        }

        var now = DateTime.UtcNow;
        if (foreground != _dragShelfCandidateHwnd)
        {
            _dragShelfCandidateHwnd = foreground;
            _dragShelfCandidateEnteredUtc = now;
            return;
        }

        if ((now - _dragShelfCandidateEnteredUtc).TotalMilliseconds < DragShelfDwellMs)
        {
            return;
        }

        _dragShelfTriggeredWhilePressed = true;
        ResetDragShelfCandidate();
        ShelfForegroundWindow();
    }

    private bool IsPointInDragShelfHotZone(NativeMethods.POINT point)
    {
        var bounds = _monitor.WorkArea;
        return point.X >= bounds.Right - DragShelfHotZoneSize &&
               point.X <= bounds.Right &&
               point.Y >= bounds.Bottom - DragShelfHotZoneSize &&
               point.Y <= bounds.Bottom;
    }

    private static bool IsLikelyTitleBandDrag(IntPtr hwnd, NativeMethods.POINT point)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        return point.X >= rect.Left &&
               point.X <= rect.Right &&
               point.Y >= rect.Top &&
               point.Y <= rect.Bottom &&
               point.Y - rect.Top <= DragShelfTitleBandHeight;
    }

    private void ResetDragShelfCandidate()
    {
        _dragShelfCandidateHwnd = IntPtr.Zero;
        _dragShelfCandidateEnteredUtc = DateTime.MinValue;
    }

    // Attention pulse & animation helpers
    private void RunAttentionAlert(ShelvedWindow item)
    {
        if (!_cardElements.TryGetValue(item, out var card) || card is not Border border || !ShouldShowDock)
        {
            return;
        }

        var borderBrush = EnsureMutableBrush(border.BorderBrush, IconTileDefaultBorderColor);
        var backgroundBrush = EnsureMutableBrush(border.Background, IconTileDefaultBgColor);
        border.BorderBrush = borderBrush;
        border.Background = backgroundBrush;

        AnimateColor(borderBrush, SolidColorBrush.ColorProperty, IconTileAttentionBorderColor, 260, () =>
        {
            AnimateColor(borderBrush, SolidColorBrush.ColorProperty, IconTileDefaultBorderColor, 520);
        });

        AnimateColor(backgroundBrush, SolidColorBrush.ColorProperty, IconTileAttentionBgColor, 260, () =>
        {
            AnimateColor(backgroundBrush, SolidColorBrush.ColorProperty, IconTileDefaultBgColor, 520);
        });
    }

    private static void AnimateDouble(
        DependencyObject target,
        DependencyProperty property,
        double to,
        int durationMs,
        Action? completed = null)
    {
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        if (completed is not null)
        {
            animation.Completed += (_, _) => completed();
        }

        if (target is UIElement element)
        {
            element.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        if (target is Animatable animatable)
        {
            animatable.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void AnimateColor(
        Animatable target,
        DependencyProperty property,
        Color to,
        int durationMs,
        Action? completed = null)
    {
        var animation = new ColorAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        if (completed is not null)
        {
            animation.Completed += (_, _) => completed();
        }

        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static SolidColorBrush EnsureMutableBrush(Brush brush, Color fallback)
    {
        if (brush is SolidColorBrush solid && !solid.IsFrozen)
        {
            return solid;
        }

        return new SolidColorBrush(fallback);
    }

    private static ShelvedWindow? GetItemFromSender(object sender)
    {
        return sender is FrameworkElement { Tag: ShelvedWindow item } ? item : null;
    }

    private static ShelvedWindow? GetItemFromContextMenu(object sender)
    {
        if (sender is not MenuItem menuItem ||
            menuItem.Parent is not ContextMenu contextMenu ||
            contextMenu.PlacementTarget is not FrameworkElement { Tag: ShelvedWindow item })
        {
            return null;
        }

        return item;
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
