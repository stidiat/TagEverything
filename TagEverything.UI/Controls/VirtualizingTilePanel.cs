using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TagEverything.UI.Controls;

/// <summary>Uniform tiles, realizing only the visible rows and one buffer row.</summary>
public sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    public double ItemWidth { get; set; } = 236;
    public double ItemHeight { get; set; } = 296;
    public double MinimumItemWidth { get; set; }
    private int _columns = 1;
    private double _horizontalInset;
    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;
    public double ExtentWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }

    public Rect GetItemBounds(int index) => new(_horizontalInset + index % _columns * ItemWidth,
        index / _columns * ItemHeight - VerticalOffset, ItemWidth, ItemHeight);

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null) return new();
        ViewportWidth = double.IsInfinity(available.Width) ? ItemWidth : Math.Max(1, available.Width);
        ViewportHeight = double.IsInfinity(available.Height) ? 600 : Math.Max(0, available.Height);
        var minimum = MinimumItemWidth > 0 ? MinimumItemWidth : ItemWidth;
        _columns = Math.Max(1, (int)(ViewportWidth / minimum));
        // Align both the slot and the marquee hit area to the same physical pixels.
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (MinimumItemWidth > 0)
            ItemWidth = Math.Floor(Math.Min(310, ViewportWidth / _columns) * scale) / scale;
        _horizontalInset = Math.Max(0, (ViewportWidth - Math.Min(_columns, owner.Items.Count) * ItemWidth) / 2);
        if (UseLayoutRounding) _horizontalInset = Math.Round(_horizontalInset * scale) / scale;
        ExtentWidth = ViewportWidth;
        ExtentHeight = Math.Ceiling(owner.Items.Count / (double)_columns) * ItemHeight;
        VerticalOffset = Math.Clamp(VerticalOffset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        var first = Math.Max(0, ((int)(VerticalOffset / ItemHeight) - 1) * _columns);
        var last = Math.Min(owner.Items.Count - 1, ((int)Math.Ceiling((VerticalOffset + ViewportHeight) / ItemHeight) + 1) * _columns - 1);
        _ = InternalChildren;
        var generator = ItemContainerGenerator;
        // Selection can generate containers without adding them to our visual children.
        // Recycle those too, otherwise ScrollIntoView may find a detached container and never scroll.
        for (var index = owner.Items.Count - 1; index >= 0; index--)
        {
            if ((index < first || index > last) && owner.ItemContainerGenerator.ContainerFromIndex(index) is UIElement child)
            {
                var position = generator.GeneratorPositionFromIndex(index);
                if (generator is IRecyclingItemContainerGenerator recycling) recycling.Recycle(position, 1);
                else generator.Remove(position, 1);
                var childIndex = InternalChildren.IndexOf(child);
                if (childIndex >= 0) RemoveInternalChildRange(childIndex, 1);
            }
        }
        if (last >= first)
        {
            var position = generator.GeneratorPositionFromIndex(first);
            var childIndex = 0;
            using (generator.StartAt(position, GeneratorDirection.Forward, true))
            {
                for (var index = first; index <= last; index++, childIndex++)
                {
                    var child = (UIElement)generator.GenerateNext(out var newlyRealized);
                    if (childIndex >= InternalChildren.Count || !ReferenceEquals(InternalChildren[childIndex], child))
                    {
                        var previousIndex = InternalChildren.IndexOf(child);
                        if (previousIndex >= 0) RemoveInternalChildRange(previousIndex, 1);
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        generator.PrepareItemContainer(child);
                    }
                    else if (newlyRealized) generator.PrepareItemContainer(child);
                    child.Measure(new(ItemWidth, ItemHeight));
                }
            }
        }
        ScrollOwner?.InvalidateScrollInfo();
        return new(ViewportWidth, ViewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        foreach (UIElement child in InternalChildren)
        {
            var index = owner.ItemContainerGenerator.IndexFromContainer(child);
            child.Arrange(GetItemBounds(index));
        }
        return finalSize;
    }
    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
        ItemContainerGenerator.RemoveAll();
        InvalidateMeasure();
    }
    protected override void BringIndexIntoView(int index) => SetVerticalOffset(index / _columns * ItemHeight);
    public void SetVerticalOffset(double offset)
    {
        var next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (Math.Abs(next - VerticalOffset) < .1) return;
        VerticalOffset = next;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }
    public void SetHorizontalOffset(double offset) { }
    public void LineUp() => SetVerticalOffset(VerticalOffset - 40);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 40);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 120);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 120);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        var item = ItemsControl.ContainerFromElement(owner, visual);
        if (item != null)
        {
            var index = owner.ItemContainerGenerator.IndexFromContainer(item);
            var top = index / _columns * ItemHeight;
            if (top < VerticalOffset) SetVerticalOffset(top);
            else if (top + ItemHeight > VerticalOffset + ViewportHeight) SetVerticalOffset(top + ItemHeight - ViewportHeight);
        }
        return rectangle;
    }
}
