using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Tonewise.Desktop.ViewModels;
using Windows.UI.Text;

namespace Tonewise.Desktop.Controls;

public sealed partial class ScenesDeckView : UserControl
{
    private readonly MainWindow _host;

    public ScenesDeckView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
    }

    public MainViewModel ViewModel => _host.ViewModel;

    public FontWeight FilterChipFontWeight(bool isActive) => _host.FilterChipFontWeight(isActive);
    public double PivotInkOpacity(bool isActive) => _host.PivotInkOpacity(isActive);

    private void OnScenesModeSwitchClick(object sender, RoutedEventArgs e) => _host.OnScenesModeSwitchClick(sender, e);
    private void OnSelectEnergyArcClick(object sender, RoutedEventArgs e) => _host.OnSelectEnergyArcClick(sender, e);
    private void OnGenreFilterFlyoutOpening(object sender, object e) => _host.OnGenreFilterFlyoutOpening(sender, e);
    private void OnSceneMenuFlyoutOpening(object sender, object e) => _host.OnSceneMenuFlyoutOpening(sender, e);
    private void OnEnergyMenuFlyoutOpening(object sender, object e) => _host.OnEnergyMenuFlyoutOpening(sender, e);
    private void OnVocalsMenuFlyoutOpening(object sender, object e) => _host.OnVocalsMenuFlyoutOpening(sender, e);
    private void OnTempoMenuFlyoutOpening(object sender, object e) => _host.OnTempoMenuFlyoutOpening(sender, e);
    private void OnMoodMenuFlyoutOpening(object sender, object e) => _host.OnMoodMenuFlyoutOpening(sender, e);
    private void OnSceneFilterItemClick(object sender, RoutedEventArgs e) => _host.OnSceneFilterItemClick(sender, e);
    private void OnEnergyFilterItemClick(object sender, RoutedEventArgs e) => _host.OnEnergyFilterItemClick(sender, e);
    private void OnVocalsFilterItemClick(object sender, RoutedEventArgs e) => _host.OnVocalsFilterItemClick(sender, e);
    private void OnTempoFilterItemClick(object sender, RoutedEventArgs e) => _host.OnTempoFilterItemClick(sender, e);
    private void OnMoodFilterItemClick(object sender, RoutedEventArgs e) => _host.OnMoodFilterItemClick(sender, e);
}
