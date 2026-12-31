using System.Windows;
using System.Windows.Media;

namespace DynamicIsland;

public partial class MainWindow
{
    int _pageDirection;
    readonly TranslateTransform _previousMove = new(), _nextMove = new();

    void PagePrevious_Click(object sender, RoutedEventArgs e) => NavigateOpenPage(-1);
    void PageNext_Click(object sender, RoutedEventArgs e) => NavigateOpenPage(1);

    void NavigateOpenPage(int direction)
    {
        CancelGrab();
        _collapseTimeout.Cancel();
        SelectPanel(Panel.Player);
        SwitchSource(direction);
        UpdateView();
    }

    void SyncNavigation()
    {
        bool visible = _media.SourceCount > 0 && _view is View.MediaBig or View.IdleBig;
        PagePrevious.Visibility = PageNext.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        PagePrevious.IsHitTestVisible = PageNext.IsHitTestVisible = visible;
        if (visible && !_clipRect.IsEmpty) PlaceNavigation(_clipRect);
    }

    void PlaceNavigation(Rect pill)
    {
        _previousMove.X = pill.Left + 1;
        _nextMove.X = pill.Right - PageNext.Width - 1;
        _previousMove.Y = Math.Max(0, (pill.Height - PagePrevious.Height) / 2);
        _nextMove.Y = Math.Max(0, (pill.Height - PageNext.Height) / 2);
    }
}
