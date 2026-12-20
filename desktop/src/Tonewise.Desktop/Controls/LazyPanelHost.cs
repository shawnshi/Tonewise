using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Tonewise.Desktop.Controls;

/// <summary>
/// Controllable lazy container for heavy WinUI 3 panels inside a <see cref="Window"/>.
/// Avoids <c>Window</c>-level <c>x:Load</c> issues by deferring <see cref="Content"/> creation
/// until <see cref="IsActive"/> first becomes <see langword="true"/> (or <see cref="EnsureRealized"/> is called),
/// and supports explicit release via <see cref="UnloadContent"/>.
/// </summary>
public sealed class LazyPanelHost : UserControl
{
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(
            nameof(IsActive),
            typeof(bool),
            typeof(LazyPanelHost),
            new PropertyMetadata(false, OnIsActiveChanged));

    public LazyPanelHost()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Visibility = Visibility.Collapsed;
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Func<UIElement>? ContentFactory { get; set; }

    public bool IsRealized => Content is not null;

    public event Action<UIElement>? ContentRealized;

    public UIElement? EnsureRealized()
    {
        if (Content is UIElement existing)
        {
            return existing;
        }
        if (ContentFactory is null)
        {
            return null;
        }
        var created = ContentFactory();
        Content = created;
        ContentRealized?.Invoke(created);
        return created;
    }

    public void UnloadContent()
    {
        Content = null;
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not LazyPanelHost host) return;
        bool active = e.NewValue is true;
        host.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            host.EnsureRealized();
        }
    }
}
