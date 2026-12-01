using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Parallel.Core.Files.Scanning;
using Parallel.Core.Files.Treemap;

namespace Parallel.Gui.Controls;

/// <summary>
/// WinDirStat-style treemap. The tiles are rendered once into a bitmap whenever the data or size
/// changes; selection highlighting is drawn on top each frame.
/// </summary>
public sealed class TreemapControl : Control
{
    public static readonly StyledProperty<FsNode?> RootProperty =
        AvaloniaProperty.Register<TreemapControl, FsNode?>(nameof(Root));

    public static readonly StyledProperty<FsNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<TreemapControl, FsNode?>(nameof(SelectedNode), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<FsNode?> HoveredNodeProperty =
        AvaloniaProperty.Register<TreemapControl, FsNode?>(nameof(HoveredNode), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyDictionary<string, Color>?> ExtensionColorsProperty =
        AvaloniaProperty.Register<TreemapControl, IReadOnlyDictionary<string, Color>?>(nameof(ExtensionColors));

    /// <summary>Bump to force a relayout after the tree was modified in place (e.g. a deletion).</summary>
    public static readonly StyledProperty<int> VersionProperty =
        AvaloniaProperty.Register<TreemapControl, int>(nameof(Version));

    /// <summary>Executed with the clicked node on double-click.</summary>
    public static readonly StyledProperty<ICommand?> ActivateCommandProperty =
        AvaloniaProperty.Register<TreemapControl, ICommand?>(nameof(ActivateCommand));

    private static readonly Color FallbackFileColor = Color.FromRgb(0x8A, 0x8F, 0x98);
    private static readonly Color DirectoryLeafColor = Color.FromRgb(0x5A, 0x5F, 0x68);
    private static readonly IBrush DefaultBackground = new SolidColorBrush(Color.FromRgb(0x26, 0x28, 0x2C));

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<TreemapControl, IBrush?>(nameof(Background));

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }
    private static readonly IPen TileBorder = new Pen(new SolidColorBrush(Color.FromArgb(0x50, 0, 0, 0)), 0.5);
    private static readonly IPen SelectionOuter = new Pen(Brushes.Black, 3);
    private static readonly IPen SelectionInner = new Pen(Brushes.White, 1.5);

    private readonly Dictionary<Color, IBrush> _brushes = [];
    private TreemapLayout? _layout;
    private RenderTargetBitmap? _bitmap;
    private Size _layoutSize;

    static TreemapControl()
    {
        AffectsRender<TreemapControl>(SelectedNodeProperty);
        ClipToBoundsProperty.OverrideDefaultValue<TreemapControl>(true);
        FocusableProperty.OverrideDefaultValue<TreemapControl>(true);
    }

    public FsNode? Root
    {
        get => GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    public FsNode? SelectedNode
    {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public FsNode? HoveredNode
    {
        get => GetValue(HoveredNodeProperty);
        set => SetValue(HoveredNodeProperty, value);
    }

    public IReadOnlyDictionary<string, Color>? ExtensionColors
    {
        get => GetValue(ExtensionColorsProperty);
        set => SetValue(ExtensionColorsProperty, value);
    }

    public int Version
    {
        get => GetValue(VersionProperty);
        set => SetValue(VersionProperty, value);
    }

    public ICommand? ActivateCommand
    {
        get => GetValue(ActivateCommandProperty);
        set => SetValue(ActivateCommandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RootProperty || change.Property == VersionProperty ||
            change.Property == ExtensionColorsProperty || change.Property == BackgroundProperty)
        {
            if (change.Property == ExtensionColorsProperty) _brushes.Clear();
            InvalidateLayoutCache();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        InvalidateLayoutCache();
    }

    private void InvalidateLayoutCache()
    {
        _layout = null;
        _bitmap?.Dispose();
        _bitmap = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.FillRectangle(Background ?? DefaultBackground, new Rect(size));
        if (Root is null || size.Width < 1 || size.Height < 1) return;

        if (_layout is null || _bitmap is null || _layoutSize != size)
            Rebuild(size);

        if (_bitmap is not null)
            context.DrawImage(_bitmap, new Rect(size));

        if (SelectedNode is { } selected && _layout?.FindBounds(selected) is { } r)
        {
            var rect = new Rect(r.X, r.Y, r.Width, r.Height).Deflate(1);
            if (rect.Width > 0 && rect.Height > 0)
            {
                context.DrawRectangle(null, SelectionOuter, rect);
                context.DrawRectangle(null, SelectionInner, rect);
            }
        }
    }

    private void Rebuild(Size size)
    {
        _layoutSize = size;
        _layout = TreemapBuilder.Build(Root!, new RectD(0, 0, size.Width, size.Height), minArea: 4);

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var pixels = new PixelSize(
            Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(size.Height * scale)));

        _bitmap?.Dispose();
        _bitmap = new RenderTargetBitmap(pixels, new Vector(96 * scale, 96 * scale));
        using var dc = _bitmap.CreateDrawingContext();

        var directoryBrush = Background ?? DefaultBackground;
        foreach (var dir in _layout.Directories)
            dc.FillRectangle(directoryBrush, ToRect(dir.Rect));

        foreach (var leaf in _layout.Leaves)
        {
            var rect = ToRect(leaf.Rect);
            var brush = BrushFor(leaf.Node);
            if (rect.Width > 3 && rect.Height > 3) dc.DrawRectangle(brush, TileBorder, rect);
            else dc.FillRectangle(brush, rect);
        }
    }

    private IBrush BrushFor(FsNode node)
    {
        var color = node.IsDirectory
            ? DirectoryLeafColor
            : ExtensionColors is { } map && map.TryGetValue(node.Extension, out var c) ? c : FallbackFileColor;

        if (_brushes.TryGetValue(color, out var brush)) return brush;

        // A diagonal gradient gives each tile a soft "cushion" look.
        brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Blend(color, Colors.White, 0.35), 0),
                new GradientStop(color, 0.5),
                new GradientStop(Blend(color, Colors.Black, 0.35), 1),
            },
        }.ToImmutable();
        _brushes[color] = brush;
        return brush;
    }

    private static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));

    private static Rect ToRect(RectD r) => new(r.X, r.Y, r.Width, r.Height);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        HoveredNode = _layout?.HitTest(p.X, p.Y);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        HoveredNode = null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var p = e.GetPosition(this);
        if (_layout?.HitTest(p.X, p.Y) is not { } node) return;

        Focus();
        SelectedNode = node;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsLeftButtonPressed && e.ClickCount == 2 && ActivateCommand?.CanExecute(node) == true)
            ActivateCommand.Execute(node);
        e.Handled = point.Properties.IsLeftButtonPressed;
    }
}
