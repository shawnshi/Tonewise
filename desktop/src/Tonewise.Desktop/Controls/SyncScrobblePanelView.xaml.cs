using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Tonewise.Desktop.ViewModels;

namespace Tonewise.Desktop.Controls;

public sealed partial class SyncScrobblePanelView : UserControl
{
    private readonly MainWindow _host;
    private bool _isPanelInteractive;

    public SyncScrobblePanelView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
        Loaded += (_, _) => DispatcherQueue?.TryEnqueue(() => _isPanelInteractive = true);
        Unloaded += (_, _) => _isPanelInteractive = false;
    }

    public MainViewModel ViewModel => _host.ViewModel;

    private void OnSyncRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width > 0 && e.NewSize.Width < 1040;
        ApplyTwoColumnBreakpoint(SyncTopChannelsGrid, SyncTopCol1, SyncLanCard, SyncUsbCard, compact, starRatioRight: 1.0);
        ApplyTwoColumnBreakpoint(SyncBottomQueuesGrid, SyncBottomCol1, SyncOutboxCard, SyncDevicesRelayCard, compact, starRatioRight: 1.0);
        ApplyTwoColumnBreakpoint(SyncLastFmGrid, SyncLastFmCol1, SyncLastFmMainCard, SyncLastFmSpecCard, compact, starRatioRight: 1.0);
        ApplyTwoColumnBreakpoint(SyncUsbExportGrid, SyncUsbExportCol1, SyncUsbExportMainCard, SyncUsbExportSpecCard, compact, starRatioRight: 1.0);
    }

    private static void ApplyTwoColumnBreakpoint(
        Grid? container,
        ColumnDefinition? rightCol,
        FrameworkElement? first,
        FrameworkElement? second,
        bool stackSingleColumn,
        double starRatioRight)
    {
        if (container is null || rightCol is null || first is null || second is null) return;
        if (stackSingleColumn)
        {
            rightCol.Width = new GridLength(0);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetRow(second, 1);
            Grid.SetColumn(second, 0);
        }
        else
        {
            rightCol.Width = new GridLength(starRatioRight, GridUnitType.Star);
            Grid.SetRow(first, 0);
            Grid.SetColumn(first, 0);
            Grid.SetRow(second, 0);
            Grid.SetColumn(second, 1);
        }
    }

    private void OnClearLanOutboxClick(object sender, RoutedEventArgs e) => _host.OnClearLanOutboxClick(sender, e);
    private void OnExportUsbCarClick(object sender, RoutedEventArgs e) => _host.OnExportUsbCarClick(sender, e);
    private void OnLastFmSetupClick(object sender, RoutedEventArgs e) => _host.OnLastFmSetupClick(sender, e);
    private void OnRemoveLanOutboxItemClick(object sender, RoutedEventArgs e) => _host.OnRemoveLanOutboxItemClick(sender, e);
    private void OnRestoreSessionSlotClick(object sender, RoutedEventArgs e) => _host.OnRestoreSessionSlotClick(sender, e);
    private void OnSaveSessionSlotClick(object sender, RoutedEventArgs e) => _host.OnSaveSessionSlotClick(sender, e);
    private void OnUnpairLanDeviceClick(object sender, RoutedEventArgs e) => _host.OnUnpairLanDeviceClick(sender, e);
    private void OnSelectSyncTargetDeviceClick(object sender, RoutedEventArgs e) => _host.OnSelectSyncTargetDeviceClick(sender, e);
    private void OnMirrorPruneSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (!_isPanelInteractive) return;
        _host.OnMirrorPruneSwitchToggled(sender, e);
    }
    private void OnSyncOutboxDragOver(object sender, DragEventArgs e) => _host.OnSyncOutboxDragOver(sender, e);
    private void OnSyncOutboxDrop(object sender, DragEventArgs e) => _host.OnSyncOutboxDrop(sender, e);
}
