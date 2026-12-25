using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Tonewise.Desktop.Controls;

public sealed partial class CommandPaletteView : UserControl
{
    private readonly MainWindow _host;

    public CommandPaletteView(MainWindow host)
    {
        _host = host;
        InitializeComponent();
    }

    internal Grid Backdrop => PaletteBackdrop;
    internal Border Card => CommandPaletteCard;
    internal TextBox SearchBox => CommandPaletteSearchBox;
    internal ListView ListView => CommandPaletteListView;

    internal void FocusSearchBox() => CommandPaletteSearchBox.Focus(FocusState.Keyboard);

    internal void ApplyInitialQuery(string text)
    {
        CommandPaletteSearchBox.Text = text;
        CommandPaletteSearchBox.SelectionStart = text.Length;
        CommandPaletteSearchBox.Focus(FocusState.Keyboard);
    }

    private void OnBackdropPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, PaletteBackdrop))
        {
            _host.CloseCommandPalette();
        }
    }

    private void OnQuickFacetChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string snippet })
        {
            CommandPaletteSearchBox.Text = snippet;
            CommandPaletteSearchBox.SelectionStart = snippet.Length;
            CommandPaletteSearchBox.Focus(FocusState.Keyboard);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => _host.OnCommandPaletteSearchTextChanged(sender, e);
    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e) => _host.OnCommandPaletteSearchKeyDown(sender, e);
    private void OnItemClick(object sender, ItemClickEventArgs e) => _host.OnCommandPaletteItemClick(sender, e);
}
