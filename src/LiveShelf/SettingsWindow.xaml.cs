using System.Windows;
using System.Windows.Controls;

namespace LiveShelf;

public partial class SettingsWindow : Window
{
    private static SettingsWindow? _open;

    private readonly MainWindow _dock;
    private readonly StartupRegistration _startup = new(Environment.ProcessPath);
    private bool _loading = true;

    private SettingsWindow(MainWindow dock)
    {
        _dock = dock;
        InitializeComponent();
        ShortcutList.Text =
            "Ctrl+Alt+S Shelve the focused window\n" +
            "Ctrl+Alt+H Hide or show the dock\n" +
            "Ctrl+Alt+Shift+R Restore all windows\n" +
            "Ctrl+Alt+, Open settings";
        VersionText.Text = $"Version {typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3)}";
        Nav.SelectedIndex = 0;
        LoadControls(SettingsService.Current);
        SettingsService.Changed += UpdateSample;
        Closed += (_, _) =>
        {
            SettingsService.Changed -= UpdateSample;
            _open = null;
        };
    }

    internal static void ShowFor(MainWindow dock)
    {
        _open ??= new SettingsWindow(dock);
        _open.ShowStartupState(error: null);
        _open.Show();
        _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    // Not part of NookSettings: the registry is read each time, so the box shows what Windows will really do.
    private void ShowStartupState(string? error)
    {
        var state = _startup.Read();
        var wasLoading = _loading;
        _loading = true;
        StartupCheck.IsChecked = state.Enabled;
        _loading = wasLoading;

        StartupStatus.Text = error ?? (state.OtherPath is { } other
            ? $"Windows starts a different copy of Nook: {other}. Turn this off and on again to start this one."
            : string.Empty);
        StartupStatus.Visibility = StartupStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            ShowStartupState(_startup.Set(StartupCheck.IsChecked == true));
        }
    }

    private void LoadControls(NookSettings s)
    {
        _loading = true;
        ObsidianTheme.IsChecked = s.Theme == DockThemeKind.SmokedObsidian;
        GlassTheme.IsChecked = s.Theme == DockThemeKind.TransparentGlass;
        DockOpacitySlider.Value = s.DockOpacity;
        IconSizeSlider.Value = s.IconSize;
        SpacingSlider.Value = s.TileSpacing;
        RadiusSlider.Value = s.CornerRadius;
        AccentSlider.Value = s.AccentIntensity;
        ShadowSlider.Value = s.ShadowIntensity;
        BorderCheck.IsChecked = s.ShowBorder;
        HoverDelaySlider.Value = s.HoverDelayMs;
        DismissDelaySlider.Value = s.DismissDelayMs;
        PreviewScaleSlider.Value = s.PreviewScale;
        PeekCheck.IsChecked = s.PeekEnabled;
        HorizontalRadio.IsChecked = _dock.CurrentOrientation == DockOrientation.Horizontal;
        VerticalRadio.IsChecked = _dock.CurrentOrientation == DockOrientation.Vertical;
        _loading = false;
        UpdateSample();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SettingsService.Update(new NookSettings
        {
            Theme = GlassTheme.IsChecked == true ? DockThemeKind.TransparentGlass : DockThemeKind.SmokedObsidian,
            DockOpacity = DockOpacitySlider.Value,
            IconSize = IconSizeSlider.Value,
            TileSpacing = SpacingSlider.Value,
            CornerRadius = RadiusSlider.Value,
            AccentIntensity = AccentSlider.Value,
            ShadowIntensity = ShadowSlider.Value,
            ShowBorder = BorderCheck.IsChecked == true,
            HoverDelayMs = (int)HoverDelaySlider.Value,
            DismissDelayMs = (int)DismissDelaySlider.Value,
            PreviewScale = PreviewScaleSlider.Value,
            PeekEnabled = PeekCheck.IsChecked == true
        });
    }

    private void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => Setting_Changed(sender, e);

    private void Defaults_Click(object sender, RoutedEventArgs e)
    {
        SettingsService.Update(new NookSettings());
        LoadControls(SettingsService.Current);
    }

    private void Orientation_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            _dock.SetOrientation(VerticalRadio.IsChecked == true ? DockOrientation.Vertical : DockOrientation.Horizontal);
        }
    }

    private void ResetPosition_Click(object sender, RoutedEventArgs e) => _dock.ResetDockPosition();

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        for (var i = 0; i < Pages.Children.Count; i++)
        {
            Pages.Children[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // Three sample tiles: one active, two idle.
    private void UpdateSample()
    {
        SampleTiles.Children.Clear();
        for (var i = 0; i < 3; i++)
        {
            var tile = new Border { BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, i < 2 ? SettingsService.Current.TileSpacing : 0, 0) };
            tile.SetResourceReference(WidthProperty, "TileSize");
            tile.SetResourceReference(HeightProperty, "TileSize");
            tile.SetResourceReference(Border.CornerRadiusProperty, "TileCornerRadius");
            tile.SetResourceReference(Border.BackgroundProperty, i == 0 ? "TileActiveBackgroundBrush" : "TileBackgroundBrush");
            tile.SetResourceReference(Border.BorderBrushProperty, i == 0 ? "TileActiveBorderBrush" : "TileBorderBrush");
            var indicator = new Border
            {
                Width = 12,
                Height = 3,
                Margin = new Thickness(0, 0, 0, 3),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            indicator.SetResourceReference(Border.BackgroundProperty, i == 0 ? "IndicatorActiveBrush" : "IndicatorIdleBrush");
            tile.Child = indicator;
            SampleTiles.Children.Add(tile);
        }
    }
}
