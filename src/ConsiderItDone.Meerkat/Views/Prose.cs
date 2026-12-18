using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// What an agent wrote, as it means it: paragraphs and lists with room between them, code as
/// chips in its own font. A long text can fold to its beginning, with a way to read the rest.
/// </summary>
public sealed class Prose : Control
{
    /// <summary>Code longer than this wraps as text: a chip cannot break and would run out of the bubble.</summary>
    private const int LongestChip = 48;

    private const double MoreGap = 6;

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Prose, string?>(nameof(Text));

    /// <summary>Whether a text clearly taller than <see cref="FoldHeight"/> shows only its beginning, until asked for more.</summary>
    public static readonly StyledProperty<bool> FoldsProperty = AvaloniaProperty.Register<Prose, bool>(nameof(Folds));

    public static readonly StyledProperty<double> FoldHeightProperty = AvaloniaProperty.Register<Prose, double>(nameof(FoldHeight), 180);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<Prose>();
    public static readonly StyledProperty<double> FontSizeProperty = TextElement.FontSizeProperty.AddOwner<Prose>();

    public static readonly StyledProperty<FontFamily> CodeFontProperty =
        AvaloniaProperty.Register<Prose, FontFamily>(nameof(CodeFont), FontFamily.Parse("Cascadia Mono, Consolas, Menlo, monospace"));

    public static readonly StyledProperty<IBrush?> CodeBackgroundProperty = AvaloniaProperty.Register<Prose, IBrush?>(nameof(CodeBackground));
    public static readonly StyledProperty<IBrush?> CodeBorderProperty = AvaloniaProperty.Register<Prose, IBrush?>(nameof(CodeBorder));

    /// <summary>The color of "Show more".</summary>
    public static readonly StyledProperty<IBrush?> LinkBrushProperty = AvaloniaProperty.Register<Prose, IBrush?>(nameof(LinkBrush));

    private static readonly IBrush Fade = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Black, 0.6), new GradientStop(Colors.Transparent, 1) },
    }.ToImmutable();

    private readonly StackPanel _blocks = new();
    private readonly Border _clip;
    private readonly Button _more;
    private readonly TextBlock _moreText = new() { FontSize = 12 };
    private bool _overflows;
    private bool _expanded;

    static Prose()
    {
        AffectsMeasure<Prose>(FoldsProperty, FoldHeightProperty);
    }

    public Prose()
    {
        _clip = new Border { ClipToBounds = true, Child = _blocks };
        _more = new Button
        {
            Name = "MoreButton",
            Content = _moreText,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent,
            Padding = default,
            BorderThickness = default,
            IsVisible = false,
        };
        _more.Click += (_, _) => IsExpanded = !IsExpanded;
        _moreText[!TextBlock.ForegroundProperty] = this[!LinkBrushProperty];
        VisualChildren.Add(_clip);
        VisualChildren.Add(_more);
        LogicalChildren.Add(_clip);
        LogicalChildren.Add(_more);
        Label();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool Folds
    {
        get => GetValue(FoldsProperty);
        set => SetValue(FoldsProperty, value);
    }

    public double FoldHeight
    {
        get => GetValue(FoldHeightProperty);
        set => SetValue(FoldHeightProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily CodeFont
    {
        get => GetValue(CodeFontProperty);
        set => SetValue(CodeFontProperty, value);
    }

    public IBrush? CodeBackground
    {
        get => GetValue(CodeBackgroundProperty);
        set => SetValue(CodeBackgroundProperty, value);
    }

    public IBrush? CodeBorder
    {
        get => GetValue(CodeBorderProperty);
        set => SetValue(CodeBorderProperty, value);
    }

    public IBrush? LinkBrush
    {
        get => GetValue(LinkBrushProperty);
        set => SetValue(LinkBrushProperty, value);
    }

    /// <summary>Whether the text is folded away below its beginning, as a long one is at first.</summary>
    public bool IsFolded => _overflows && !_expanded;

    /// <summary>Whether a folded text was opened to its end.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Label();
            InvalidateMeasure();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _expanded = false;
            Label();
            Build();
        }
        else if (change.Property == FontSizeProperty || change.Property == CodeFontProperty
                 || change.Property == CodeBackgroundProperty || change.Property == CodeBorderProperty)
        {
            Build();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // "Show more" reads as a link, as the page's other quiet buttons do.
        if (this.TryFindResource("Bare", out var theme) && theme is ControlTheme bare) _more.Theme = bare;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _clip.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var natural = _clip.DesiredSize.Height;

        // A text only a little longer than the fold is shown whole: folding it would hide a line or two.
        _overflows = Folds && natural > FoldHeight * 1.3;
        _more.IsVisible = _overflows;
        _clip.OpacityMask = IsFolded ? Fade : null;

        var size = new Size(_clip.DesiredSize.Width, IsFolded ? FoldHeight : natural);
        if (!_overflows) return size;

        _more.Measure(availableSize);
        return new Size(Math.Max(size.Width, _more.DesiredSize.Width), size.Height + MoreGap + _more.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = IsFolded ? FoldHeight : _clip.DesiredSize.Height;
        _clip.Arrange(new Rect(0, 0, finalSize.Width, shown));
        if (_overflows) _more.Arrange(new Rect(0, shown + MoreGap, _more.DesiredSize.Width, _more.DesiredSize.Height));
        return finalSize;
    }

    private void Label() => _moreText.Text = _expanded ? "Show less" : "Show more";

    private void Build()
    {
        _blocks.Children.Clear();
        Block? previous = null;
        foreach (var block in Markdown.Parse(Text))
        {
            var element = block.Kind switch
            {
                BlockKind.Code => CodeBlock(block.Code),
                BlockKind.Item => ItemRow(block),
                _ => Paragraph(block),
            };
            element.Margin = new Thickness(block.Depth * 18, previous is null ? 0 : Gap(previous, block), 0, 0);
            _blocks.Children.Add(element);
            previous = block;
        }
    }

    /// <summary>Items of a list stand closer to each other than to the paragraphs around them.</summary>
    private static double Gap(Block previous, Block next) => (previous.Kind, next.Kind) switch
    {
        (_, BlockKind.Heading) => 14,
        (BlockKind.Heading, _) => 6,
        (BlockKind.Item, BlockKind.Item) => 7,
        _ => 10,
    };

    private Control Paragraph(Block block)
    {
        var text = Lines(block.Spans);
        if (block.Kind == BlockKind.Heading)
        {
            text.FontWeight = FontWeight.SemiBold;
            text.FontSize = FontSize + 1;
        }

        return text;
    }

    private Control ItemRow(Block block)
    {
        var marker = new TextBlock { Text = block.Marker, FontSize = FontSize, Opacity = 0.65 };
        marker[!TextBlock.ForegroundProperty] = this[!ForegroundProperty];
        return new ItemPanel(marker, Lines(block.Spans), numbered: block.Marker != "•");
    }

    private Control CodeBlock(string code)
    {
        var text = new SelectableTextBlock
        {
            Text = code,
            FontFamily = CodeFont,
            FontSize = Math.Max(FontSize - 1.5, 10),
            TextWrapping = TextWrapping.Wrap,
        };
        text[!TextBlock.ForegroundProperty] = this[!ForegroundProperty];
        return new Border
        {
            Background = CodeBackground,
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = text,
        };
    }

    private ProseText Lines(IReadOnlyList<Span> spans)
    {
        var text = new ProseText { FontSize = FontSize };
        text[!TextBlock.ForegroundProperty] = this[!ForegroundProperty];
        foreach (var span in spans)
        {
            if (span.IsCode && span.Text.Length <= LongestChip && !span.Text.Contains('\n'))
            {
                text.AddChip(Chip(span.Text), span.Text);
                continue;
            }

            var lines = span.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) text.Inlines!.Add(new LineBreak());
                if (lines[i].Length == 0) continue;
                var run = new Run(lines[i]);
                if (span.IsStrong) run.FontWeight = FontWeight.SemiBold;
                if (span.IsCode)
                {
                    run.FontFamily = CodeFont;
                    run.Background = CodeBackground;
                }

                text.Inlines!.Add(run);
            }
        }

        return text;
    }

    private Border Chip(string code)
    {
        var text = new TextBlock { Text = code, FontFamily = CodeFont, FontSize = Math.Max(FontSize - 2, 10) };
        text[!TextBlock.ForegroundProperty] = this[!ForegroundProperty];
        return new Border
        {
            Background = CodeBackground,
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 0),
            Margin = new Thickness(1, 0),
            Child = text,
        };
    }

    /// <summary>
    /// An item of a list: its marker in a column of its own, so that the text hangs beside it, and
    /// on the line of the text's first line, however high a chip in that line makes it.
    /// </summary>
    private sealed class ItemPanel : Panel
    {
        private const double Gutter = 6;

        private readonly TextBlock _marker;
        private readonly TextBlock _text;
        private readonly bool _numbered;

        public ItemPanel(TextBlock marker, TextBlock text, bool numbered)
        {
            _marker = marker;
            _text = text;
            _numbered = numbered;
            Children.Add(marker);
            Children.Add(text);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _marker.Measure(Size.Infinity);
            var column = Column();
            _text.Measure(new Size(Math.Max(availableSize.Width - column, 0), double.PositiveInfinity));
            return new Size(column + _text.DesiredSize.Width, Math.Max(_text.DesiredSize.Height, Shift() + _marker.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var column = Column();
            var x = _numbered ? column - Gutter - _marker.DesiredSize.Width : 2;
            _marker.Arrange(new Rect(new Point(x, Shift()), _marker.DesiredSize));
            _text.Arrange(new Rect(column, 0, Math.Max(finalSize.Width - column, 0), _text.DesiredSize.Height));
            return finalSize;
        }

        /// <summary>Numbers stand right-aligned, so that 9. and 10. end in one place.</summary>
        private double Column() => _numbered ? Math.Max(22, _marker.DesiredSize.Width) + Gutter : 14;

        private double Shift() => Math.Max(Baseline(_text) - Baseline(_marker), 0);

        private static double Baseline(TextBlock block) => block.TextLayout.TextLines is { Count: > 0 } lines ? lines[0].Baseline : 0;
    }
}

/// <summary>
/// Text that can be selected), with chips of code in it. A chip counts as one character there;
/// what is copied has its code in that place.
/// </summary>
internal sealed class ProseText : SelectableTextBlock
{
    private const char Embedded = '\uFFFC';
    private readonly List<string> _chips = [];

    public ProseText()
    {
        TextWrapping = TextWrapping.Wrap;
        CopyingToClipboard += OnCopying;
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    /// <summary>The text as it reads, the code of each chip in its place.</summary>
    public string Plain => Replaced(Inlines?.Text ?? "", 0);

    public void AddChip(Control chip, string code)
    {
        Inlines!.Add(new InlineUIContainer(chip) { BaselineAlignment = BaselineAlignment.TextBottom });
        _chips.Add(code);
    }

    /// <summary>What the selection copies: the code of the chips in it in their places.</summary>
    internal string Copied()
    {
        var all = Inlines?.Text ?? "";
        var start = Math.Clamp(Math.Min(SelectionStart, SelectionEnd), 0, all.Length);
        var end = Math.Clamp(Math.Max(SelectionStart, SelectionEnd), 0, all.Length);
        return Replaced(all[start..end], all[..start].Count(c => c == Embedded));
    }

    private string Replaced(string text, int firstChip)
    {
        var copied = new StringBuilder(text.Length);
        var chip = firstChip;
        foreach (var c in text)
        {
            if (c != Embedded) copied.Append(c);
            else if (chip < _chips.Count) copied.Append(_chips[chip++]);
        }

        return copied.ToString();
    }

    private async void OnCopying(object? sender, RoutedEventArgs e)
    {
        if (_chips.Count == 0) return;
        e.Handled = true;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(Copied());
    }
}
