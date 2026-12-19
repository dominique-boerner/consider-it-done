using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>The colours of the page's own, for text, in the dark and the light look.</summary>
public partial class CidColors : ResourceDictionary
{
    public CidColors() => AvaloniaXamlLoader.Load(this);
}
