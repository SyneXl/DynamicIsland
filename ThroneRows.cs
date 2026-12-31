using System.Windows;
using System.Windows.Controls;

namespace DynamicIsland;

// The island scrolls in pixels using its own ScrollViewer template. Keep only the
// visible 46-DIP rows plus overscan, retaining existing buttons during scrolling.
public sealed class ThroneRows : StackPanel
{
    const int RowHeight = 46;
    ScrollViewer? _scroll;
    Func<int, UIElement>? _create;
    int _first, _count;
    internal void Bind(ScrollViewer scroll, int count, Func<int, UIElement> create, bool reset = false)
    {
        if (_scroll == null)
        {
            _scroll = scroll;
            scroll.ScrollChanged += (_, e) =>
            {
                if (e.OriginalSource == scroll) Realize(scroll.VerticalOffset);
            };
        }
        _create = create;
        _count = count;
        Children.Clear();
        if (reset) scroll.ScrollToTop();
        Realize(reset ? 0 : scroll.VerticalOffset);
        InvalidateMeasure();
    }

    void Realize(double offset)
    {
        if (_create == null || _scroll == null) return;
        int visible = Math.Max(10, (int)Math.Ceiling(_scroll.ViewportHeight / RowHeight));
        int first = Math.Clamp((int)(offset / RowHeight) - 3, 0, Math.Max(0, _count - visible - 6));
        int end = Math.Min(_count, first + visible + 6);
        while (Children.Count > 0 && _first < first) { Children.RemoveAt(0); _first++; }
        while (Children.Count > 0 && _first + Children.Count > end) Children.RemoveAt(Children.Count - 1);
        if (Children.Count == 0) _first = first;
        while (_first > first) Children.Insert(0, _create(--_first));
        while (_first + Children.Count < end) Children.Add(_create(_first + Children.Count));
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var size = base.MeasureOverride(constraint);
        return new Size(size.Width, _count * (double)RowHeight);
    }

    protected override Size ArrangeOverride(Size size)
    {
        for (int i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(0, (_first + i) * (double)RowHeight, size.Width, RowHeight));
        return size;
    }
}
