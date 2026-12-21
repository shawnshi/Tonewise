using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Tonewise.Desktop.ViewModels;

namespace Tonewise.Desktop.Controls;

public sealed partial class ClassicalCollectionView : UserControl
{
    private readonly MainWindow _host;

    public ClassicalCollectionView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
        if (Resources.TryGetValue("ClassicalWorkContextFlyout", out object? wf)
            && wf is Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase workFlyout)
        {
            _host.AttachFlyoutBaseThemeSync(workFlyout);
        }
        if (Resources.TryGetValue("ClassicalMovementContextFlyout", out object? mf)
            && mf is Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase movFlyout)
        {
            _host.AttachFlyoutBaseThemeSync(movFlyout);
        }
    }

    public MainViewModel ViewModel => _host.ViewModel;

    internal void ScrollComposerIntoView(object target) =>
        ClassicalComposerListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);

    private void OnClassicalContextFlyoutOpening(object sender, object e) => _host.OnClassicalContextFlyoutOpening(sender, e);
    private void OnClassicalSubModeClick(object sender, RoutedEventArgs e) => _host.OnClassicalSubModeClick(sender, e);
    private void OnClassicalEraFilterClick(object sender, RoutedEventArgs e) => _host.OnClassicalEraFilterClick(sender, e);
    private void OnOpenClassicalJumpMatrixClick(object sender, RoutedEventArgs e) => _host.OnOpenClassicalJumpMatrixClick(sender, e);
    private void OnCloseClassicalJumpMatrixClick(object sender, RoutedEventArgs e) => _host.OnCloseClassicalJumpMatrixClick(sender, e);
    private void OnClassicalComposerItemClick(object sender, ItemClickEventArgs e) => _host.OnClassicalComposerItemClick(sender, e);
    private void OnCloseClassicalComposerDetailClick(object sender, RoutedEventArgs e) => _host.OnCloseClassicalComposerDetailClick(sender, e);
    private void OnClassicalFormFilterClick(object sender, RoutedEventArgs e) => _host.OnClassicalFormFilterClick(sender, e);
    private void OnClassicalRowPointerEntered(object sender, PointerRoutedEventArgs e) => _host.OnClassicalRowPointerEntered(sender, e);
    private void OnClassicalRowPointerExited(object sender, PointerRoutedEventArgs e) => _host.OnClassicalRowPointerExited(sender, e);
    private void OnClassicalWorkCheckboxClick(object sender, RoutedEventArgs e) => _host.OnClassicalWorkCheckboxClick(sender, e);
    private void OnClassicalWorkHeaderClick(object sender, RoutedEventArgs e) => _host.OnClassicalWorkHeaderClick(sender, e);
    private void OnEditClassicalWorkClick(object sender, RoutedEventArgs e) => _host.OnEditClassicalWorkClick(sender, e);
    private void OnClassicalWorkRightTapped(object sender, RightTappedRoutedEventArgs e) => _host.OnClassicalWorkRightTapped(sender, e);
    private void OnPlayClassicalWorkClick(object sender, RoutedEventArgs e) => _host.OnPlayClassicalWorkClick(sender, e);
    private void OnSelectClassicalRecordingClick(object sender, RoutedEventArgs e) => _host.OnSelectClassicalRecordingClick(sender, e);
    private void OnClassicalMovementKeyDown(object sender, KeyRoutedEventArgs e) => _host.OnClassicalMovementKeyDown(sender, e);
    private void OnClassicalMovementTapped(object sender, TappedRoutedEventArgs e) => _host.OnClassicalMovementTapped(sender, e);
    private void OnClassicalMovementCheckboxClick(object sender, RoutedEventArgs e) => _host.OnClassicalMovementCheckboxClick(sender, e);
    private void OnClassicalMovementDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => _host.OnClassicalMovementDoubleTapped(sender, e);
    private void OnClassicalMovementRightTapped(object sender, RightTappedRoutedEventArgs e) => _host.OnClassicalMovementRightTapped(sender, e);
    private void OnPlayClassicalMovementClick(object sender, RoutedEventArgs e) => _host.OnPlayClassicalMovementClick(sender, e);
    private void OnClassicalJumpEraTileClick(object sender, RoutedEventArgs e) => _host.OnClassicalJumpEraTileClick(sender, e);
    private void OnClassicalJumpInitialTileClick(object sender, RoutedEventArgs e) => _host.OnClassicalJumpInitialTileClick(sender, e);

    private void OnContextF2BasicMetadataClick(object sender, RoutedEventArgs e) => _host.OnContextF2BasicMetadataClick(sender, e);
    private void OnContextTagMatrixClick(object sender, RoutedEventArgs e) => _host.OnContextTagMatrixClick(sender, e);
    private void OnContextSendTracksToPhoneClick(object sender, RoutedEventArgs e) => _host.OnContextSendTracksToPhoneClick(sender, e);
    private void OnContextEnrichClassicalWorkClick(object sender, RoutedEventArgs e) => _host.OnContextEnrichClassicalWorkClick(sender, e);
    private void OnContextRenumberClassicalWorkClick(object sender, RoutedEventArgs e) => _host.OnContextRenumberClassicalWorkClick(sender, e);
    private void OnContextAddToPlaylistClick(object sender, RoutedEventArgs e) => _host.OnContextAddToPlaylistClick(sender, e);
    private void OnContextDeleteTracksClick(object sender, RoutedEventArgs e) => _host.OnContextDeleteTracksClick(sender, e);
    private void OnContextEnqueueNextClick(object sender, RoutedEventArgs e) => _host.OnContextEnqueueNextClick(sender, e);
    private void OnContextEnqueueEndClick(object sender, RoutedEventArgs e) => _host.OnContextEnqueueEndClick(sender, e);
    private void OnContextToggleLovedClick(object sender, RoutedEventArgs e) => _host.OnContextToggleLovedClick(sender, e);
    private void OnContextRevealInExplorerClick(object sender, RoutedEventArgs e) => _host.OnContextRevealInExplorerClick(sender, e);
}
