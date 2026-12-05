using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using YuiAssistant.Models;

namespace YuiAssistant.UI.Controls;

public partial class AudioVisualizer : UserControl, INotifyPropertyChanged
{
    public static readonly DependencyProperty StateProperty =
        DependencyProperty.Register(nameof(State), typeof(AssistantState), typeof(AudioVisualizer), new PropertyMetadata(AssistantState.Idle, OnStateChanged));

    public AssistantState State
    {
        get => (AssistantState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public string StrokeColor1 { get; set; } = "#757575";
    public string StrokeColor2 { get; set; } = "#505050";

    public AudioVisualizer()
    {
        InitializeComponent();
        // УДАЛЕНО: DataContext = this; (Это ломало привязки из MainWindow)
        UpdateColors();
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AudioVisualizer visualizer) visualizer.UpdateColors();
    }

    private void UpdateColors()
    {
        (StrokeColor1, StrokeColor2) = State switch
        {
            AssistantState.Listening => ("#0078D4", "#005A9E"),
            AssistantState.Thinking => ("#FFA500", "#FF8C00"),
            AssistantState.Talking => ("#00C853", "#009624"),
            AssistantState.Error => ("#FF3D00", "#D50000"),
            _ => ("#757575", "#505050")
        };
        OnPropertyChanged(nameof(StrokeColor1));
        OnPropertyChanged(nameof(StrokeColor2));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}