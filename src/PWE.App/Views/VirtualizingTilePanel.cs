using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace PWE.App.Views;

/// <summary>
/// Lays fixed-size tiles left to right, top to bottom, and creates containers only for the rows in view (B2-05 icon view).
/// It scrolls vertically by itself (IScrollInfo), so a folder with many thousand entries costs about one screen of tiles.
/// </summary>
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(nameof(TileWidth), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(104.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty TileHeightProperty = DependencyProperty.Register(nameof(TileHeight), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(92.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double TileWidth { get => (double)GetValue(TileWidthProperty); set => SetValue(TileWidthProperty, value); }
    public double TileHeight { get => (double)GetValue(TileHeightProperty); set => SetValue(TileHeightProperty, value); }

    private Size extent, viewport;
    private Point offset;
    private int columns = 1;

    /// <summary>Tiles per row at the current width, for keyboard navigation.</summary>
    public int Columns => columns;

    private int ItemCount => ItemsControl.GetItemsOwner(this) is { } owner ? owner.Items.Count : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        // InternalChildren must be touched before the generator is used, or the generator may not exist yet.
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        double width = double.IsInfinity(availableSize.Width) ? TileWidth * 8 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? TileHeight * 6 : availableSize.Height;
        int count = ItemCount;
        columns = Math.Max(1, (int)(width / TileWidth));
        int rows = (count + columns - 1) / columns;
        UpdateScroll(new Size(width, height), new Size(columns * TileWidth, rows * TileHeight));

        if (count == 0) { CleanUp(0, -1); return new Size(width, height); }
        int firstRow = (int)(offset.Y / TileHeight);
        int lastRow = (int)Math.Ceiling((offset.Y + viewport.Height) / TileHeight);
        int first = Math.Min(count - 1, firstRow * columns);
        int last = Math.Min(count - 1, (lastRow + 1) * columns - 1);

        var start = generator.GeneratorPositionFromIndex(first);
        int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, true))
        {
            for (int index = first; index <= last; index++, childIndex++)
            {
                if (generator.GenerateNext(out bool isNew) is not UIElement child) break;
                if (isNew)
                {
                    if (childIndex >= children.Count) AddInternalChild(child);
                    else InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(TileWidth, TileHeight));
            }
        }
        CleanUp(first, last);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < 0) continue;
            int row = index / columns, column = index % columns;
            InternalChildren[i].Arrange(new Rect(column * TileWidth - offset.X, row * TileHeight - offset.Y, TileWidth, TileHeight));
        }
        return finalSize;
    }

    private void CleanUp(int first, int last)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= first && index <= last) continue;
            // A focused tile stays, so keyboard focus is not lost while scrolling.
            if (children[i].IsKeyboardFocusWithin && index >= 0) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
        }
        base.OnItemsChanged(sender, args);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || columns <= 0) return;
        double top = index / columns * TileHeight;
        if (top < offset.Y) SetVerticalOffset(top);
        else if (top + TileHeight > offset.Y + viewport.Height) SetVerticalOffset(top + TileHeight - viewport.Height);
    }

    private void UpdateScroll(Size newViewport, Size newExtent)
    {
        bool changed = newViewport != viewport || newExtent != extent;
        viewport = newViewport;
        extent = newExtent;
        double maxY = Math.Max(0, extent.Height - viewport.Height);
        if (offset.Y > maxY) { offset.Y = maxY; changed = true; }
        if (offset.X != 0) { offset.X = 0; changed = true; }
        if (changed) ScrollOwner?.InvalidateScrollInfo();
    }

    // ── IScrollInfo ────────────────────────────────────────────────────────────

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => extent.Width;
    public double ExtentHeight => extent.Height;
    public double ViewportWidth => viewport.Width;
    public double ViewportHeight => viewport.Height;
    public double HorizontalOffset => offset.X;
    public double VerticalOffset => offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(offset.Y - TileHeight / 3);
    public void LineDown() => SetVerticalOffset(offset.Y + TileHeight / 3);
    public void PageUp() => SetVerticalOffset(offset.Y - viewport.Height);
    public void PageDown() => SetVerticalOffset(offset.Y + viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(offset.Y - TileHeight);
    public void MouseWheelDown() => SetVerticalOffset(offset.Y + TileHeight);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double value) { }

    public void SetVerticalOffset(double value)
    {
        value = Math.Max(0, Math.Min(value, Math.Max(0, extent.Height - viewport.Height)));
        if (double.IsNaN(value) || value == offset.Y) return;
        offset.Y = value;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is UIElement element && InternalChildren.IndexOf(FindChild(element)) is var i and >= 0)
        {
            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index >= 0) BringIndexIntoView(index);
        }
        return rectangle;
    }

    private UIElement? FindChild(UIElement element)
    {
        DependencyObject? current = element;
        while (current is not null && !ReferenceEquals(VisualTreeHelper.GetParent(current), this)) current = VisualTreeHelper.GetParent(current);
        return current as UIElement;
    }
}
