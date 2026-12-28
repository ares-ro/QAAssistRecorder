using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace QAAssistRecorder.Views;

// 기존 ScrollViewer의 픽셀 스크롤을 유지하고 화면 주변의 행만 생성합니다.
public sealed class MediaPanel : VirtualizingPanel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(MediaPanel),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    private ScrollViewer? viewer;
    private double rowHeight;
    private int firstIndex;

    public MediaPanel()
    {
        Loaded += (_, _) =>
        {
            for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent != null;
                 parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer scroll) continue;
                viewer = scroll;
                viewer.ScrollChanged += ViewportChanged;
                InvalidateMeasure();
                break;
            }
        };
        Unloaded += (_, _) =>
        {
            if (viewer != null) viewer.ScrollChanged -= ViewportChanged;
            viewer = null;
        };
    }

    private void ViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0) InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = ItemsControl.GetItemsOwner(this).Items.Count;
        if (count == 0) return new Size();

        double width = availableSize.Width / Columns;
        var cell = new Size(width, double.PositiveInfinity);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (children.Count == 0) Generate(0, 1);
        children[0].Measure(cell);
        rowHeight = Math.Max(1, children[0].DesiredSize.Height);

        double top = viewer?.VerticalOffset ?? 0;
        double bottom = top + (viewer?.ViewportHeight ?? 0);
        int rows = (count + Columns - 1) / Columns;
        int firstRow = Math.Clamp((int)(top / rowHeight) - 1, 0, rows - 1);
        firstIndex = firstRow * Columns;
        int end = Math.Min(count, ((int)(bottom / rowHeight) + 2) * Columns);

        for (int i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= firstIndex && index < end) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }

        Generate(firstIndex, end);
        foreach (UIElement child in children) child.Measure(cell);
        return new Size(availableSize.Width, rows * rowHeight);
    }

    private void Generate(int start, int end)
    {
        var generator = ItemContainerGenerator;
        var position = generator.GeneratorPositionFromIndex(start);
        using var generation = generator.StartAt(position, GeneratorDirection.Forward, true);
        for (int index = start; index < end; index++)
        {
            var child = (UIElement)generator.GenerateNext(out bool created);
            if (!created) continue;
            InsertInternalChild(index - start, child);
            generator.PrepareItemContainer(child);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = finalSize.Width / Columns;
        int index = firstIndex;
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(new Rect(index % Columns * width, index / Columns * rowHeight, width, rowHeight));
            index++;
        }
        return finalSize;
    }

    protected override void BringIndexIntoView(int index)
    {
        viewer?.ScrollToVerticalOffset(index / Columns * rowHeight);
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.ItemUICount > 0 && args.Position.Index >= 0)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        InvalidateMeasure();
    }
}
