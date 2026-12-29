using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.Controls;

public sealed partial class SignalPathPopoverView : UserControl
{
    public static readonly DependencyProperty TierLabelProperty =
        DependencyProperty.Register(nameof(TierLabel), typeof(string), typeof(SignalPathPopoverView), new PropertyMetadata("待机 (Idle)"));

    public static readonly DependencyProperty TierSummaryProperty =
        DependencyProperty.Register(nameof(TierSummary), typeof(string), typeof(SignalPathPopoverView), new PropertyMetadata("未加载音频流"));

    public static readonly DependencyProperty TierBrushProperty =
        DependencyProperty.Register(nameof(TierBrush), typeof(Brush), typeof(SignalPathPopoverView), new PropertyMetadata(null));

    public string TierLabel
    {
        get => (string)GetValue(TierLabelProperty);
        set => SetValue(TierLabelProperty, value);
    }

    public string TierSummary
    {
        get => (string)GetValue(TierSummaryProperty);
        set => SetValue(TierSummaryProperty, value);
    }

    public Brush? TierBrush
    {
        get => (Brush?)GetValue(TierBrushProperty);
        set => SetValue(TierBrushProperty, value);
    }

    public SignalPathPopoverView()
    {
        InitializeComponent();
    }

    public void Bind(
        string tierLabel,
        string tierSummary,
        SignalPurityTier overallTier,
        ObservableCollection<SignalPathNodeItem> nodes,
        Func<string, Brush?>? themeBrushResolver = null)
    {
        TierLabel = tierLabel;
        TierSummary = tierSummary;
        string brushKey = overallTier switch
        {
            SignalPurityTier.BitPerfect => "ZuneSignalBitPerfectBrush",
            SignalPurityTier.LosslessDsp => "ZuneSignalDspBrush",
            SignalPurityTier.SharedMixer => "ZuneSignalSharedBrush",
            _ => "ZuneInkTertiaryBrush",
        };
        Brush? resolved = themeBrushResolver?.Invoke(brushKey);
        if (resolved is null && Application.Current?.Resources.TryGetValue(brushKey, out object? res) == true)
        {
            resolved = res as Brush;
        }
        if (resolved is not null)
        {
            TierBrush = resolved;
        }
        SignalNodesControl.ItemsSource = nodes;
    }
}
