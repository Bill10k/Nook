using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace LiveShelf;

// Soft shadow behind the dock. A separate click-through window, so the dock window keeps its exact
// size and position and the area around it never swallows clicks.
internal sealed class ShadowWindow : Window
{
    private const double MarginDip = 24;

    private readonly Grid _root = new();
    private readonly Border _caster = new() { Background = Brushes.Black, Margin = new Thickness(MarginDip) };
    private IntPtr _handle;

    internal ShadowWindow()
    {
        Title = "Nook Shadow";
        Icon = App.WindowIcon;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        _root.Children.Add(_caster);
        Content = _root;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        NativeMethods.MarkAsToolWindow(_handle);
        NativeMethods.MakeClickThrough(_handle);
    }

    internal void Sync(IntPtr dockHandle, NativeMethods.RECT dock, double dpiScale, double cornerRadius, double intensity)
    {
        if (intensity <= 0 || dock.Width <= 1)
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        var width = dock.Width / dpiScale;
        var height = dock.Height / dpiScale;
        _caster.CornerRadius = new CornerRadius(cornerRadius);
        _caster.Effect = new DropShadowEffect
        {
            BlurRadius = 20,
            ShadowDepth = 4,
            Direction = 270,
            Color = Color.FromRgb(0, 0, 0),
            Opacity = 0.9 * intensity
        };

        // Cut out the dock itself so the shadow never darkens a translucent surface.
        _root.Clip = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, width + (MarginDip * 2), height + (MarginDip * 2))),
            new RectangleGeometry(new Rect(MarginDip, MarginDip, width, height), cornerRadius, cornerRadius));

        var margin = (int)Math.Round(MarginDip * dpiScale);
        NativeMethods.SetWindowPos(
            _handle,
            dockHandle,
            dock.Left - margin,
            dock.Top - margin,
            dock.Width + (margin * 2),
            dock.Height + (margin * 2),
            NativeMethods.SWP_NOACTIVATE);
    }
}
