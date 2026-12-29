using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SkiaSharp.Views.Windows;
using Tonewise.Desktop.ViewModels;
using Windows.UI;

namespace Tonewise.Desktop.Controls;

public sealed partial class SettingsPanelView : UserControl
{
    private readonly MainWindow _host;

    public SettingsPanelView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
    }

    public MainViewModel ViewModel => _host.ViewModel;

    public string FormatDb(double db) => _host.FormatDb(db);

    public Brush ResolvePurityBrush(string? hex)
    {
        string brushKey = hex switch
        {
            "#A855F7" => "ZuneStatusPurpleBrush",
            "#38BDF8" => "ZuneSignalDspBrush",
            "#F59E0B" => "ZuneSignalSharedBrush",
            _ => "ZuneSignalBitPerfectBrush",
        };
        if (_host.ResolveActiveThemeBrush(brushKey) is { } themedBrush)
        {
            return themedBrush;
        }
        return hex switch
        {
            "#A855F7" => new SolidColorBrush(Color.FromArgb(0xFF, 0xC0, 0x84, 0xFC)),
            "#38BDF8" => new SolidColorBrush(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8)),
            "#F59E0B" => new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B)),
            _ => new SolidColorBrush(Color.FromArgb(0xFF, 0x10, 0xB9, 0x81)),
        };
    }

    public void InvalidateDspCanvas() => DspResponseCanvas?.Invalidate();

    public void RefreshThemeDependentVisuals()
    {
        Bindings.Update();
        InvalidateDspCanvas();
    }

    private void OnSettingsRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        if (w <= 0) return;

        bool compact = w < 1040;
        if (SettingsRackGrid is not null && SettingsRackLeftCol is not null && SettingsRackRightCol is not null
            && SettingsRackModulesRail is not null && SettingsRackStagePane is not null)
        {
            if (compact)
            {
                SettingsRackLeftCol.Width = new GridLength(1, GridUnitType.Star);
                SettingsRackRightCol.Width = new GridLength(0);
                Grid.SetRow(SettingsRackModulesRail, 0);
                Grid.SetColumn(SettingsRackModulesRail, 0);
                Grid.SetRow(SettingsRackStagePane, 1);
                Grid.SetColumn(SettingsRackStagePane, 0);
            }
            else
            {
                SettingsRackLeftCol.Width = new GridLength(300);
                SettingsRackRightCol.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(SettingsRackModulesRail, 0);
                Grid.SetColumn(SettingsRackModulesRail, 0);
                Grid.SetRow(SettingsRackStagePane, 0);
                Grid.SetColumn(SettingsRackStagePane, 1);
            }
        }

        if (SettingsSwatchesGrid is not null && SettingsSwatchCol2 is not null && SettingsSwatchCol3 is not null
            && SwatchCardWarmPaper is not null && SwatchCardSystem is not null)
        {
            if (compact)
            {
                SettingsSwatchCol2.Width = new GridLength(0);
                SettingsSwatchCol3.Width = new GridLength(0);
                Grid.SetRow(SwatchCardWarmPaper, 1);
                Grid.SetColumn(SwatchCardWarmPaper, 0);
                Grid.SetRow(SwatchCardSystem, 1);
                Grid.SetColumn(SwatchCardSystem, 1);
            }
            else
            {
                SettingsSwatchCol2.Width = new GridLength(1, GridUnitType.Star);
                SettingsSwatchCol3.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(SwatchCardWarmPaper, 0);
                Grid.SetColumn(SwatchCardWarmPaper, 2);
                Grid.SetRow(SwatchCardSystem, 0);
                Grid.SetColumn(SwatchCardSystem, 3);
            }
        }

        if (SettingsKeycapsGrid is not null && SettingsKeycapCol1 is not null && SettingsKeycapCol2 is not null
            && KeycapPanePlayback is not null && KeycapPaneCuration is not null)
        {
            if (compact)
            {
                SettingsKeycapCol1.Width = new GridLength(0);
                SettingsKeycapCol2.Width = new GridLength(0);
                Grid.SetRow(KeycapPanePlayback, 1);
                Grid.SetColumn(KeycapPanePlayback, 0);
                Grid.SetRow(KeycapPaneCuration, 2);
                Grid.SetColumn(KeycapPaneCuration, 0);
            }
            else
            {
                SettingsKeycapCol1.Width = new GridLength(1, GridUnitType.Star);
                SettingsKeycapCol2.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(KeycapPanePlayback, 0);
                Grid.SetColumn(KeycapPanePlayback, 1);
                Grid.SetRow(KeycapPaneCuration, 0);
                Grid.SetColumn(KeycapPaneCuration, 2);
            }
        }
    }

    private void OnSelectDspRackModuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string moduleId } && !string.IsNullOrWhiteSpace(moduleId))
        {
            ViewModel.SelectedDspRackModule = moduleId;
            InvalidateDspCanvas();
        }
    }

    private void OnSelectThemeCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string preset }) return;
        switch (preset)
        {
            case "oled_black":
                ViewModel.UseStudioSlateDark = false;
                ViewModel.AppTheme = "dark";
                break;
            case "studio_slate":
                ViewModel.UseStudioSlateDark = true;
                ViewModel.AppTheme = "dark";
                break;
            case "warm_paper":
                ViewModel.AppTheme = "light";
                break;
            case "system":
                ViewModel.AppTheme = "system";
                break;
        }
        ViewModel.NotifyThemePresetSelectionChanged();
    }

    private void OnCheckDuplicatesClick(object sender, RoutedEventArgs e) => _host.InvokeCheckDuplicatesClick(sender, e);
    private void OnConvertOggToFlacClick(object sender, RoutedEventArgs e) => _host.InvokeConvertOggToFlacClick(sender, e);
    private void OnImportAutoEqRuleApoClick(object sender, RoutedEventArgs e) => _host.OnImportAutoEqRuleApoClick(sender, e);
    private void OnLoadEqClick(object sender, RoutedEventArgs e) => _host.OnLoadEqClick(sender, e);
    private void OnLoadFirClick(object sender, RoutedEventArgs e) => _host.OnLoadFirClick(sender, e);
    private void OnOpenFolderClick(object sender, RoutedEventArgs e) => _host.OnOpenFolderClick(sender, e);
    private void OnOrganizeLibraryFoldersClick(object sender, RoutedEventArgs e) => _host.OnOrganizeLibraryFoldersClick(sender, e);
    private void OnDspSliderDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => _host.OnDspSliderDoubleTapped(sender, e);
    private void OnPaintDspResponse(object? sender, SKPaintGLSurfaceEventArgs e) => _host.OnPaintDspResponse(sender, e);
}
