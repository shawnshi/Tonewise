using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Tonewise.Desktop.ViewModels;
using Windows.UI.Text;

namespace Tonewise.Desktop.Controls;

public sealed partial class FilterDrawerView : UserControl
{
    private readonly MainWindow _host;

    public FilterDrawerView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
    }

    public MainViewModel ViewModel => _host.ViewModel;

    public FontWeight FilterChipFontWeight(bool isActive) => _host.FilterChipFontWeight(isActive);

    private void OnPrimaryNavClick(object sender, RoutedEventArgs e) => _host.OnPrimaryNavClick(sender, e);
    private void OnGenreFilterFlyoutOpening(object sender, object e) => _host.OnGenreFilterFlyoutOpening(sender, e);
    private void OnSceneMenuFlyoutOpening(object sender, object e) => _host.OnSceneMenuFlyoutOpening(sender, e);
    private void OnEnergyMenuFlyoutOpening(object sender, object e) => _host.OnEnergyMenuFlyoutOpening(sender, e);
    private void OnVocalsMenuFlyoutOpening(object sender, object e) => _host.OnVocalsMenuFlyoutOpening(sender, e);
    private void OnTempoMenuFlyoutOpening(object sender, object e) => _host.OnTempoMenuFlyoutOpening(sender, e);
    private void OnMoodMenuFlyoutOpening(object sender, object e) => _host.OnMoodMenuFlyoutOpening(sender, e);
    private void OnArcMenuFlyoutOpening(object sender, object e) => _host.OnArcMenuFlyoutOpening(sender, e);
    private void OnSceneFilterItemClick(object sender, RoutedEventArgs e) => _host.OnSceneFilterItemClick(sender, e);
    private void OnEnergyFilterItemClick(object sender, RoutedEventArgs e) => _host.OnEnergyFilterItemClick(sender, e);
    private void OnVocalsFilterItemClick(object sender, RoutedEventArgs e) => _host.OnVocalsFilterItemClick(sender, e);
    private void OnTempoFilterItemClick(object sender, RoutedEventArgs e) => _host.OnTempoFilterItemClick(sender, e);
    private void OnMoodFilterItemClick(object sender, RoutedEventArgs e) => _host.OnMoodFilterItemClick(sender, e);
    private void OnArcFilterItemClick(object sender, RoutedEventArgs e) => _host.OnArcFilterItemClick(sender, e);
}
