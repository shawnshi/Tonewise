using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkiaSharp.Views.Windows;
using Tonewise.Desktop.ViewModels;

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

    public void InvalidateDspCanvas() => DspResponseCanvas?.Invalidate();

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
