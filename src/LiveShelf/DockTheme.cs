using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace LiveShelf;

// The single definition of the dock's look. XAML refers to these keys with DynamicResource.
internal static class DockTheme
{
    internal static void Apply(ResourceDictionary resources, NookSettings settings)
    {
        var s = settings.Sanitized();
        var glass = s.Theme == DockThemeKind.TransparentGlass;
        Color Surface(uint argb) => Scale(argb, s.DockOpacity);
        Color Accent(uint argb) => Scale(argb, s.AccentIntensity);

        resources["DockBackgroundBrush"] = glass
            ? Gradient(Surface(0x80303640), Surface(0x66181C22), Surface(0x732A303A))
            : Gradient(Surface(0xF01C1F25), Surface(0xEB121418), Surface(0xF0191C21));
        resources["DockBorderBrush"] = glass
            ? Gradient(Argb(0x80FFFFFF), Argb(0x40FFFFFF), Argb(0x33FFFFFF))
            : Gradient(Argb(0x33FFFFFF), Argb(0x1FFFFFFF), Argb(0x14FFFFFF));
        resources["DockBorderThickness"] = new Thickness(s.ShowBorder ? 1 : 0);

        resources["TileBackgroundBrush"] = Solid(Surface(glass ? 0x26FFFFFFu : 0xCC22262D));
        resources["TileBorderBrush"] = Solid(s.ShowBorder ? Argb(glass ? 0x33FFFFFFu : 0x1FFFFFFF) : Argb(0));
        resources["TileHoverBackgroundBrush"] = Solid(Surface(glass ? 0x4DFFFFFFu : 0xE62C3139));
        resources["TileHoverBorderBrush"] = Solid(Accent(0x5534D399));
        resources["TileActiveBackgroundBrush"] = Solid(Surface(glass ? 0x3310B981u : 0xD9262E2D));
        resources["TileActiveBorderBrush"] = Solid(Accent(0x6610B981));
        resources["IndicatorActiveBrush"] = Solid(Accent(0xFF10B981));
        resources["IndicatorIdleBrush"] = Solid(Argb(0x33FFFFFF));
        resources["GripBrush"] = Solid(Argb(0x4DFFFFFF));

        // The preview card follows the dock. It keeps a higher alpha floor than the dock so its text stays
        // readable over bright windows, even in Transparent Glass or at low dock opacity.
        Color Card(uint argb) => Scale(argb, Math.Max(0.85, s.DockOpacity));
        resources["PreviewBackgroundBrush"] = glass
            ? Gradient(Card(0xD9363D48), Card(0xCC1D222A), Card(0xD930363F))
            : Gradient(Card(0xF71C1F25), Card(0xF5121418), Card(0xF7191C21));
        resources["PreviewSurfaceBrush"] = Solid(Card(glass ? 0x801A1F27u : 0xFF0C0E12));
        resources["PreviewPanelBrush"] = Solid(Argb(glass ? 0x2EFFFFFFu : 0x18FFFFFF));
        resources["PreviewTextBrush"] = Solid(Argb(0xFFF3F6FA));
        resources["PreviewMutedBrush"] = Solid(Argb(glass ? 0xFFD0D7E0u : 0xFF9AA3AF));
        resources["PreviewSurfaceCornerRadius"] = new CornerRadius(Math.Min(8, s.CornerRadius));

        resources["TileSize"] = DockLayoutGeometry.TileSizeFor(s.IconSize);
        resources["IconImageSize"] = s.IconSize;
        resources["DockCornerRadius"] = new CornerRadius(s.CornerRadius);
        resources["TileCornerRadius"] = new CornerRadius(Math.Round(s.CornerRadius * 0.7));
    }

    private static Color Argb(uint v) =>
        Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);

    private static Color Scale(uint argb, double alphaFactor)
    {
        var color = Argb(argb);
        color.A = (byte)Math.Round(color.A * alphaFactor);
        return color;
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Gradient(Color first, Color middle, Color last)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop(first, 0));
        brush.GradientStops.Add(new GradientStop(middle, 0.5));
        brush.GradientStops.Add(new GradientStop(last, 1));
        brush.Freeze();
        return brush;
    }
}

// Process-wide current settings. Knows nothing about window parking, thumbnails or Peek.
internal static class SettingsService
{
    internal static NookSettings Current { get; private set; } = new();

    internal static event Action? Changed;

    internal static void Initialize() => Use(NookSettingsStore.Load(NookSettingsStore.DefaultPath));

    internal static void Update(NookSettings settings)
    {
        var next = settings.Sanitized();
        if (next == Current)
        {
            return;
        }

        Use(next);
        NookSettingsStore.Save(next, NookSettingsStore.DefaultPath);
        Changed?.Invoke();
    }

    private static void Use(NookSettings settings)
    {
        Current = settings;
        DockLayoutGeometry.SetTileMetrics(settings.IconSize, settings.TileSpacing);
        HoverPreviewLayout.SizeScale = settings.PreviewScale;
        if (System.Windows.Application.Current is { } app)
        {
            DockTheme.Apply(app.Resources, settings);
        }
    }
}
