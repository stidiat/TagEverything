using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using TagEverything.UI.ViewModels;

namespace TagEverything.UI.Controls;

/// <summary>Content-sized tag chips, filling each row before wrapping, with only visible rows realized.</summary>
public sealed class VirtualizingTagPanel : VirtualizingPanel, IScrollInfo
{
    private readonly List<Rect> _slots = [];
    private readonly Dictionary<string, Size> _sizes = [];
    private FrameworkElement? _probe;
    private double _measuredWidth = -1;
    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;
    public double ExtentWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null) return new();
        var width = double.IsInfinity(available.Width) ? 480 : Math.Max(1, available.Width);
        if (_measuredWidth != width)
        {
            _sizes.Clear();
            _measuredWidth = width;
        }
        if (_probe == null)
        {
            // Inherit the list's font through a host; the chip's own style must still override it normally.
            _probe = new Border { Child = (FrameworkElement)owner.ItemTemplate.LoadContent() };
            TextElement.SetFontFamily(_probe, owner.FontFamily);
            TextElement.SetFontSize(_probe, owner.FontSize);
            TextElement.SetFontWeight(_probe, owner.FontWeight);
            TextElement.SetFontStyle(_probe, owner.FontStyle);
            _probe.FlowDirection = owner.FlowDirection;
        }
        _slots.Clear();
        double x = 0, y = 0, rowHeight = 0;
        foreach (var item in owner.Items)
        {
            var name = item is TagSummary tag ? tag.Name : item as string ?? "";
            if (!_sizes.TryGetValue(name, out var size))
            {
                // Measure the chip template directly so each label updates before its size is cached.
                _probe.DataContext = item;
                UpdateProbeLabels(_probe, name);
                InvalidateProbeMeasure(_probe);
                _probe.Measure(new Size(width, double.PositiveInfinity));
                size = _probe.DesiredSize;
                _sizes[name] = size;
            }
            var itemWidth = Math.Min(width, size.Width);
            if (x > 0 && x + itemWidth > width)
            {
                y += rowHeight; x = 0; rowHeight = 0;
            }
            _slots.Add(new Rect(x, y, itemWidth, size.Height));
            x += itemWidth;
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        _probe.DataContext = null;
        ExtentWidth = ViewportWidth = width;
        ExtentHeight = y + rowHeight;
        ViewportHeight = Math.Min(ExtentHeight, double.IsInfinity(available.Height) ? 300 : Math.Max(0, available.Height));
        VerticalOffset = Math.Clamp(VerticalOffset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        var first = _slots.FindIndex(r => r.Bottom >= VerticalOffset);
        var last = _slots.FindLastIndex(r => r.Top <= VerticalOffset + ViewportHeight);
        _ = InternalChildren; // Initialize the panel's item generator before the first realization.
        var generator = ItemContainerGenerator;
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
        var correctedSizes = false;
        if (first >= 0 && last >= first)
        {
            using (generator.StartAt(generator.GeneratorPositionFromIndex(first), GeneratorDirection.Forward, true))
            {
                for (var index = first; index <= last; index++)
                {
                    var child = (UIElement)generator.GenerateNext(out var created);
                    var childIndex = index - first;
                    if (childIndex >= InternalChildren.Count || !ReferenceEquals(InternalChildren[childIndex], child))
                    {
                        var previous = InternalChildren.IndexOf(child);
                        if (previous >= 0) RemoveInternalChildRange(previous, 1);
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        generator.PrepareItemContainer(child);
                    }
                    else if (created) generator.PrepareItemContainer(child);
                    // Validate estimates against a real container, including inherited theme fonts and padding.
                    child.Measure(new Size(width, double.PositiveInfinity));
                    var natural = child.DesiredSize;
                    var item = owner.Items[index];
                    var name = item is TagSummary tag ? tag.Name : item as string ?? "";
                    if (Math.Abs(natural.Width - _slots[index].Width) > .1 || Math.Abs(natural.Height - _slots[index].Height) > .1)
                    {
                        _sizes[name] = natural;
                        correctedSizes = true;
                    }
                    child.Measure(_slots[index].Size);
                }
            }
        }
        if (correctedSizes) return MeasureOverride(available);
        ScrollOwner?.InvalidateScrollInfo();
        return new Size(width, ViewportHeight);
    }

    private static void UpdateProbeLabels(FrameworkElement element, string name)
    {
        // Bindings on this detached measuring copy may be deferred, so give its label the text directly.
        if (element is TextBlock label) label.Text = name;
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<FrameworkElement>())
            UpdateProbeLabels(child, name);
    }

    private static void InvalidateProbeMeasure(DependencyObject element)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            InvalidateProbeMeasure(VisualTreeHelper.GetChild(element, i));
        if (element is UIElement visual) visual.InvalidateMeasure();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        foreach (UIElement child in InternalChildren)
        {
            var index = owner.ItemContainerGenerator.IndexFromContainer(child);
            if (index < 0 || index >= _slots.Count) continue;
            var rect = _slots[index]; rect.Offset(0, -VerticalOffset);
            child.Arrange(rect);
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
        ItemContainerGenerator.RemoveAll();
        _sizes.Clear(); _probe = null;
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= _slots.Count) return;
        var rect = _slots[index];
        if (rect.Top < VerticalOffset) SetVerticalOffset(rect.Top);
        else if (rect.Bottom > VerticalOffset + ViewportHeight) SetVerticalOffset(rect.Bottom - ViewportHeight);
    }
    public void SetVerticalOffset(double offset)
    {
        var next = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (Math.Abs(next - VerticalOffset) < .1) return;
        VerticalOffset = next;
        InvalidateMeasure(); ScrollOwner?.InvalidateScrollInfo();
    }
    public void SetHorizontalOffset(double offset) { }
    public void LineUp() => SetVerticalOffset(VerticalOffset - 32);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 32);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 96);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 96);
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
        if (ItemsControl.ContainerFromElement(owner, visual) is { } item)
            BringIndexIntoView(owner.ItemContainerGenerator.IndexFromContainer(item));
        return rectangle;
    }
}
