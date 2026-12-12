using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidView : UserControl
{
    public CidView() => InitializeComponent();

    /// <summary>Opens the settings of Meerkat, where the repositories are named.</summary>
    public Action? OpenSettings { get; init; }

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => OpenSettings?.Invoke();
}
