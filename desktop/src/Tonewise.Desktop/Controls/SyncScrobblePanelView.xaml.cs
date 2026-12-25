using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Tonewise.Desktop.ViewModels;

namespace Tonewise.Desktop.Controls;

public sealed partial class SyncScrobblePanelView : UserControl
{
    private readonly MainWindow _host;

    public SyncScrobblePanelView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
    }

    public MainViewModel ViewModel => _host.ViewModel;

    private void OnClearLanOutboxClick(object sender, RoutedEventArgs e) => _host.OnClearLanOutboxClick(sender, e);
    private void OnExportUsbCarClick(object sender, RoutedEventArgs e) => _host.OnExportUsbCarClick(sender, e);
    private void OnLastFmSetupClick(object sender, RoutedEventArgs e) => _host.OnLastFmSetupClick(sender, e);
    private void OnRemoveLanOutboxItemClick(object sender, RoutedEventArgs e) => _host.OnRemoveLanOutboxItemClick(sender, e);
    private void OnRestoreSessionSlotClick(object sender, RoutedEventArgs e) => _host.OnRestoreSessionSlotClick(sender, e);
    private void OnSaveSessionSlotClick(object sender, RoutedEventArgs e) => _host.OnSaveSessionSlotClick(sender, e);
    private void OnUnpairLanDeviceClick(object sender, RoutedEventArgs e) => _host.OnUnpairLanDeviceClick(sender, e);
    private void OnMirrorPruneSwitchToggled(object sender, RoutedEventArgs e) => _host.OnMirrorPruneSwitchToggled(sender, e);
    private void OnSyncOutboxDragOver(object sender, DragEventArgs e) => _host.OnSyncOutboxDragOver(sender, e);
    private void OnSyncOutboxDrop(object sender, DragEventArgs e) => _host.OnSyncOutboxDrop(sender, e);
}
