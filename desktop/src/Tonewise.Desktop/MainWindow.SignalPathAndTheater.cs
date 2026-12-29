using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Tonewise.Desktop.Models;
using Tonewise.SyncHost.Workbench;
using Windows.System;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private bool _isTheaterFullscreen;
    private AppWindowPresenterKind _prevPresenterKind = AppWindowPresenterKind.Overlapped;
    private DispatcherTimer? _zenIdleTimer;

    private void OnToggleTheaterFullscreen()
    {
        try
        {
            if (!_isTheaterFullscreen)
            {
                _prevPresenterKind = AppWindow.Presenter.Kind;
                ViewModel.NavigateToPrimary("now_playing");
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                _isTheaterFullscreen = true;
                StartZenIdleWatch();
                ViewModel.Notify("已进入纯净音乐厅全屏模式（F11 或 Esc 退出）", "info");
            }
            else
            {
                ExitTheaterFullscreen();
            }
        }
        catch (Exception ex)
        {
            ViewModel.Notify($"全屏切换失败：{ex.Message}", "warning");
        }
    }

    private void ExitTheaterFullscreen()
    {
        if (!_isTheaterFullscreen) return;
        _isTheaterFullscreen = false;
        _zenIdleTimer?.Stop();
        SetZenChromeOpacity(1.0);
        try
        {
            AppWindow.SetPresenter(_prevPresenterKind == AppWindowPresenterKind.FullScreen
                ? AppWindowPresenterKind.Overlapped
                : _prevPresenterKind);
        }
        catch
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        }
    }

    private void StartZenIdleWatch()
    {
        if (_zenIdleTimer is null)
        {
            _zenIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
            _zenIdleTimer.Tick += (_, _) =>
            {
                _zenIdleTimer.Stop();
                if (_isTheaterFullscreen)
                {
                    SetZenChromeOpacity(0.0);
                }
            };
        }
        SetZenChromeOpacity(1.0);
        _zenIdleTimer.Stop();
        _zenIdleTimer.Start();
    }

    private void NotifyZenPointerActivity()
    {
        if (!_isTheaterFullscreen) return;
        SetZenChromeOpacity(1.0);
        _zenIdleTimer?.Stop();
        _zenIdleTimer?.Start();
    }

    private void SetZenChromeOpacity(double opacity)
    {
        if (TopHeaderContainer is not null)
        {
            TopHeaderContainer.Opacity = opacity;
            TopHeaderContainer.IsHitTestVisible = opacity > 0.1;
        }
        if (TransportBarBorder is not null)
        {
            TransportBarBorder.Opacity = opacity;
            TransportBarBorder.IsHitTestVisible = opacity > 0.1;
        }
    }

    private void OnToggleTheaterFullscreenShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnToggleTheaterFullscreen();
    }

    private void OnToggleTheaterFullscreenClick(object sender, RoutedEventArgs e) =>
        OnToggleTheaterFullscreen();

    private void OnSignalPathPopoverOpened(object sender, object e)
    {
        ViewModel.RefreshSignalPathGraph();
        SignalPathTopologyView?.Bind(
            ViewModel.SignalPathTierLabel,
            ViewModel.SignalPathTierSummary,
            ViewModel.SignalPathOverallTier,
            ViewModel.SignalPathNodes,
            ResolveActiveThemeBrush);
    }

    private void OnToggleVolumeDisplayUnitClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleVolumeDisplayUnit();
    }

    private void OnToggleNowPlayingBookletStageClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleNowPlayingBookletStage();
        if (ViewModel.IsNowPlayingBookletStageMode)
        {
            _ = RenderCurrentBookletPageForStageAsync();
        }
    }

    private async Task RenderCurrentBookletPageForStageAsync()
    {
        if (NowPlayingStageBookletImage is null || !ViewModel.HasBookletPdf) return;
        if (NowPlayingBookletImage.Source is not null)
        {
            NowPlayingStageBookletImage.Source = NowPlayingBookletImage.Source;
        }
        await Task.CompletedTask;
        if (NowPlayingBookletImage?.Source is not null)
        {
            NowPlayingStageBookletImage.Source = NowPlayingBookletImage.Source;
        }
    }

    private void SyncNowPlayingTextScrimBrush()
    {
        if (NowPlayingCreditsHost is null) return;
        // Keep the concert-hall typography column completely frameless on the gallery canvas;
        // legibility is provided by the directional atmospheric veil on the backdrop renderer.
        NowPlayingCreditsHost.Background = null;
        NowPlayingCreditsHost.BorderThickness = new Thickness(0);
        NowPlayingCreditsHost.Padding = new Thickness(0);
    }

    private void OnNowPlayingWhisperDockPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el) el.Opacity = 1.0;
    }

    private void OnNowPlayingWhisperDockPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el) el.Opacity = 0.62;
    }
}
