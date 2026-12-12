using Avalonia;
using Avalonia.Markup.Xaml;

namespace ConsiderItDone.Meerkat.Tests;

/// <summary>Loads the theme as the shell does, and nothing else.</summary>
public sealed partial class TestApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
}
