using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LiveShelf;

public partial class HoverPreviewWindow : Window
{
    private const double ThumbnailFrameInsetDip = 2;

    private HwndSource? _source;
    private IntPtr _windowHandle;
    private bool _isActivePreviewVisible;
    private NativeMethods.RECT _lastBoundsPx;
    private bool _hasAppliedBounds;
    private ShadowWindow? _shadow;

    internal HoverPreviewWindow()
    {
        InitializeComponent();
        Opacity = 0;
        IsHitTestVisible = false;
    }

    internal IntPtr WindowHandle => _windowHandle;

    internal bool IsActivePreviewVisible => _isActivePreviewVisible;

    internal double CardWidthDip => HoverPreviewCard.Width;

    internal double HostHeightDip => HoverPreviewHost.Height;

    internal event EventHandler? PreviewMouseEntered;

    internal event EventHandler? PreviewMouseLeft;

    internal event EventHandler<ShelvedWindow>? PreviewClicked;

    internal event EventHandler<ShelvedWindow>? RestoreRequested;

    internal event EventHandler<ShelvedWindow>? CloseSourceRequested;

    internal event EventHandler<ShelvedWindow>? RemoveRequested;

    internal event EventHandler<bool>? ContextMenuStateChanged;

    internal event EventHandler? SurfaceSizeChanged;

    internal void EnsureReady(Window owner, int hiddenLeftPx, int hiddenTopPx)
    {
        if (Owner is null && owner.IsLoaded)
        {
            Owner = owner;
        }

        if (!IsVisible)
        {
            Opacity = 0;
            IsHitTestVisible = false;
            Left = hiddenLeftPx;
            Top = hiddenTopPx;
            Width = 1;
            Height = 1;
            Show();
        }
    }

    internal Size PrepareContent(ShelvedWindow item, double cardWidthDip, double hostHeightDip, double maxHeightDip)
    {
        HoverPreviewCard.DataContext = item;
        HoverPreviewCard.Width = cardWidthDip;
        HoverPreviewHost.Height = hostHeightDip;
        HoverPreviewCard.Measure(new Size(cardWidthDip, maxHeightDip));
        var measuredHeight = Math.Clamp(HoverPreviewCard.DesiredSize.Height, 132, maxHeightDip);
        return new Size(cardWidthDip, measuredHeight);
    }

    internal void ApplyBoundsPx(int leftPx, int topPx, int widthPx, int heightPx, double opacity)
    {
        BeginAnimation(Window.LeftProperty, null);
        BeginAnimation(Window.TopProperty, null);
        BeginAnimation(FrameworkElement.WidthProperty, null);
        BeginAnimation(FrameworkElement.HeightProperty, null);
        BeginAnimation(UIElement.OpacityProperty, null);

        Opacity = opacity;
        IsHitTestVisible = true;
        _isActivePreviewVisible = true;

        var targetBounds = new NativeMethods.RECT(leftPx, topPx, leftPx + widthPx, topPx + heightPx);
        if (_windowHandle != IntPtr.Zero && (!_hasAppliedBounds || !_lastBoundsPx.Equals(targetBounds)))
        {
            NativeMethods.SetWindowPos(
                _windowHandle,
                NativeMethods.HWND_TOPMOST,
                leftPx,
                topPx,
                widthPx,
                heightPx,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOCOPYBITS);
            _lastBoundsPx = targetBounds;
            _hasAppliedBounds = true;
        }

        _shadow ??= new ShadowWindow { Opacity = Opacity };
        _shadow.Sync(
            _windowHandle,
            targetBounds,
            VisualTreeHelper.GetDpi(this).DpiScaleX,
            SettingsService.Current.CornerRadius,
            SettingsService.Current.ShadowIntensity);

        UpdateLayout();
    }

    // The shadow fades with its card, instead of standing around an invisible one.
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == OpacityProperty && _shadow is not null)
        {
            _shadow.Opacity = Opacity;
        }
    }

    internal void HideOffscreen(int hiddenLeftPx, int hiddenTopPx)
    {
        _isActivePreviewVisible = false;
        IsHitTestVisible = false;
        BeginAnimation(UIElement.OpacityProperty, null);
        Opacity = 0;
        HoverPreviewCard.DataContext = null;
        _shadow?.Hide();

        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                _windowHandle,
                NativeMethods.HWND_TOPMOST,
                hiddenLeftPx,
                hiddenTopPx,
                1,
                1,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOCOPYBITS);
            _lastBoundsPx = new NativeMethods.RECT(hiddenLeftPx, hiddenTopPx, hiddenLeftPx + 1, hiddenTopPx + 1);
            _hasAppliedBounds = true;
        }
    }

    internal bool TryGetSurfaceBounds(
        uint monitorDpiX,
        uint monitorDpiY,
        out NativeMethods.RECT thumbnailHostBounds,
        out NativeMethods.RECT visibleThumbnailBounds)
    {
        thumbnailHostBounds = default;
        visibleThumbnailBounds = default;

        if (!_isActivePreviewVisible ||
            HoverPreviewSurface.ActualWidth <= 0 ||
            HoverPreviewSurface.ActualHeight <= 0 ||
            !HoverPreviewSurface.IsVisible)
        {
            return false;
        }

        Rect rootBounds;
        try
        {
            var inset = Math.Min(
                ThumbnailFrameInsetDip,
                Math.Max(0, Math.Min(HoverPreviewSurface.ActualWidth, HoverPreviewSurface.ActualHeight) / 4));
            var previewRect = new Rect(
                inset,
                inset,
                Math.Max(0, HoverPreviewSurface.ActualWidth - (inset * 2)),
                Math.Max(0, HoverPreviewSurface.ActualHeight - (inset * 2)));
            rootBounds = HoverPreviewSurface.TransformToAncestor(PreviewRoot).TransformBounds(previewRect);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (rootBounds.IsEmpty || rootBounds.Width <= 0 || rootBounds.Height <= 0)
        {
            return false;
        }

        var source = PresentationSource.FromVisual(this);
        var toDevice = source?.CompositionTarget?.TransformToDevice;
        if (toDevice is { } matrix)
        {
            var topLeft = matrix.Transform(rootBounds.TopLeft);
            var bottomRight = matrix.Transform(rootBounds.BottomRight);
            thumbnailHostBounds = new NativeMethods.RECT(
                (int)Math.Round(topLeft.X),
                (int)Math.Round(topLeft.Y),
                (int)Math.Round(bottomRight.X),
                (int)Math.Round(bottomRight.Y));
        }
        else
        {
            var scaleX = Math.Max(1u, monitorDpiX) / 96.0;
            var scaleY = Math.Max(1u, monitorDpiY) / 96.0;
            thumbnailHostBounds = new NativeMethods.RECT(
                (int)Math.Round(rootBounds.Left * scaleX),
                (int)Math.Round(rootBounds.Top * scaleY),
                (int)Math.Round(rootBounds.Right * scaleX),
                (int)Math.Round(rootBounds.Bottom * scaleY));
        }

        visibleThumbnailBounds = thumbnailHostBounds;
        return thumbnailHostBounds.Width > 0 && thumbnailHostBounds.Height > 0;
    }

    internal bool IsCursorOverCard()
    {
        if (!_isActivePreviewVisible ||
            _windowHandle == IntPtr.Zero ||
            !IsVisible ||
            Opacity <= 0.01 ||
            !NativeMethods.GetCursorPos(out var point) ||
            !NativeMethods.GetWindowRect(_windowHandle, out var rect))
        {
            return false;
        }

        return point.X >= rect.Left &&
               point.X < rect.Right &&
               point.Y >= rect.Top &&
               point.Y < rect.Bottom;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _windowHandle = new WindowInteropHelper(this).Handle;
        NativeMethods.MarkAsToolWindow(_windowHandle);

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
    }

    protected override void OnClosed(EventArgs e)
    {
        _source?.RemoveHook(WndProc);
        _shadow?.Close();
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            handled = true;
            return new IntPtr(_isActivePreviewVisible && IsHitTestVisible
                ? NativeMethods.HTCLIENT
                : NativeMethods.HTTRANSPARENT);
        }

        return IntPtr.Zero;
    }

    private void HoverPreviewCard_MouseEnter(object sender, MouseEventArgs e)
    {
        PreviewMouseEntered?.Invoke(this, EventArgs.Empty);
    }

    private void HoverPreviewCard_MouseLeave(object sender, MouseEventArgs e)
    {
        PreviewMouseLeft?.Invoke(this, EventArgs.Empty);
    }

    private void HoverPreviewCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void HoverPreviewCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (HoverPreviewCard.DataContext is ShelvedWindow item)
        {
            e.Handled = true;
            PreviewClicked?.Invoke(this, item);
        }
    }

    private void HoverPreviewSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isActivePreviewVisible)
        {
            SurfaceSizeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void PreviewContextMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        ContextMenuStateChanged?.Invoke(this, true);
    }

    private void PreviewContextMenu_Closing(object sender, ContextMenuEventArgs e)
    {
        ContextMenuStateChanged?.Invoke(this, false);
    }

    private void RestoreMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (HoverPreviewCard.DataContext is ShelvedWindow item)
        {
            RestoreRequested?.Invoke(this, item);
        }
    }

    private void CloseSourceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (HoverPreviewCard.DataContext is ShelvedWindow item)
        {
            CloseSourceRequested?.Invoke(this, item);
        }
    }

    private void RemoveCardMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (HoverPreviewCard.DataContext is ShelvedWindow item)
        {
            RemoveRequested?.Invoke(this, item);
        }
    }
}
