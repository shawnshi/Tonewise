using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Tonewise.Desktop.Controls;

/// <summary>
/// Zero-dependency vertical drag splitter bar for WinUI 3 resizable split panes.
/// Double-click resets the associated pane to its default width.
/// </summary>
public sealed class ResizableSplitterBar : Grid
{
    private readonly Border _visualLine;
    private bool _isDragging;
    private uint? _capturedPointerId;
    private double _lastScreenX;

    public event EventHandler<double>? DragDelta;
    public event EventHandler? DragCompleted;
    public event EventHandler? ResetRequested;

    public ResizableSplitterBar()
    {
        Width = 6;
        Background = new SolidColorBrush(Colors.Transparent);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Stretch;
        IsTapEnabled = false;
        IsDoubleTapEnabled = true;

        _visualLine = new Border
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
        };
        Children.Add(_visualLine);
        ApplyIdleVisual();

        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        DoubleTapped += OnDoubleTapped;
        ActualThemeChanged += (_, _) =>
        {
            if (!_isDragging) ApplyIdleVisual();
        };
    }

    private void ApplyIdleVisual()
    {
        _visualLine.Width = 1;
        if (Application.Current?.Resources.TryGetValue("ZuneHairlineBrush", out object? res) == true && res is Brush brush)
        {
            _visualLine.Background = brush;
        }
        else if (Resources.TryGetValue("ZuneHairlineBrush", out object? localRes) == true && localRes is Brush localBrush)
        {
            _visualLine.Background = localBrush;
        }
        else
        {
            _visualLine.Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x26, 0x26, 0x2C));
        }
        _visualLine.Opacity = 0.85;
    }

    private void ApplyActiveVisual()
    {
        _visualLine.Width = 2;
        if (Application.Current?.Resources.TryGetValue("ZuneSplitterHoverBrush", out object? res) == true && res is Brush brush)
        {
            _visualLine.Background = brush;
        }
        else
        {
            _visualLine.Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE5, 0x00, 0x6B));
        }
        _visualLine.Opacity = 1.0;
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            ApplyActiveVisual();
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            ApplyIdleVisual();
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed) return;

        if (CapturePointer(e.Pointer))
        {
            _isDragging = true;
            _capturedPointerId = e.Pointer.PointerId;
            _lastScreenX = e.GetCurrentPoint(null).Position.X;
            ApplyActiveVisual();
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || _capturedPointerId != e.Pointer.PointerId) return;

        double currentX = e.GetCurrentPoint(null).Position.X;
        double deltaX = currentX - _lastScreenX;
        if (Math.Abs(deltaX) >= 0.5)
        {
            _lastScreenX = currentX;
            DragDelta?.Invoke(this, deltaX);
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || _capturedPointerId != e.Pointer.PointerId) return;
        EndDrag();
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging)
        {
            EndDrag();
        }
    }

    private void EndDrag()
    {
        _isDragging = false;
        _capturedPointerId = null;
        ReleasePointerCaptures();
        ApplyIdleVisual();
        DragCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ResetRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }
}
