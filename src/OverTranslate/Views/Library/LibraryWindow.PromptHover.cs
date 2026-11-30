using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OverTranslate.Services.Library;
using Size = System.Windows.Size;

namespace OverTranslate.Views.Library;

public partial class LibraryWindow
{
    private const double PromptHoverInset = 4;
    private readonly DispatcherTimer _promptHoverOpenTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private readonly DispatcherTimer _promptHoverCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private ListBoxItem? _pendingHoverRow;
    private ListBoxItem? _hoverRow;

    private void PromptRow_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!PromptHoverHost.IsVisible) return;
        var row = (ListBoxItem)sender;
        if (ReferenceEquals(row, _hoverRow))
        {
            _promptHoverCloseTimer.Stop();
            return;
        }
        _pendingHoverRow = row;
        _promptHoverOpenTimer.Start();
    }

    private void PromptRow_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _pendingHoverRow)) CancelPendingPromptHover();
        if (ReferenceEquals(sender, _hoverRow)) _promptHoverCloseTimer.Start();
    }

    private void PromptRow_Unloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _pendingHoverRow)) CancelPendingPromptHover();
        if (ReferenceEquals(sender, _hoverRow)) ClosePromptHoverCard();
    }

    private void OpenPendingPromptHover()
    {
        var row = _pendingHoverRow;
        CancelPendingPromptHover();
        if (row is { IsLoaded: true, IsMouseOver: true }) ShowPromptHover(row);
    }

    private void ShowPromptHover(ListBoxItem row)
    {
        if (!PromptHoverHost.IsVisible || row.DataContext is not LibraryPrompt prompt) return;
        ClosePromptHoverCard();
        _hoverRow = row;
        row.DataContextChanged += PromptHoverRow_DataContextChanged;
        PromptHoverCard.DataContext = prompt;
        PromptHoverCard.Visibility = Visibility.Visible;
        PromptHoverScroll.ScrollToTop();
        PositionPromptHover();
    }

    private void PromptHoverRow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => ClosePromptHoverCard();

    private void PositionPromptHover()
    {
        if (_hoverRow is null) return;
        PromptHoverCard.Width = Math.Clamp(PromptHoverHost.ActualWidth - 2 * PromptHoverInset, 0, 440);
        PromptHoverCard.MaxHeight = Math.Clamp(PromptHoverHost.ActualHeight - 2 * PromptHoverInset, 0, 300);
        PromptHoverCard.Measure(new Size(PromptHoverCard.Width, PromptHoverCard.MaxHeight));
        var rowTop = _hoverRow.TranslatePoint(new System.Windows.Point(0, 0), PromptHoverHost).Y;
        var limit = Math.Max(PromptHoverInset, PromptHoverHost.ActualHeight - PromptHoverCard.DesiredSize.Height - PromptHoverInset);
        Canvas.SetLeft(PromptHoverCard, PromptHoverInset);
        Canvas.SetTop(PromptHoverCard, Math.Clamp(rowTop, PromptHoverInset, limit));
    }

    private void PromptHoverCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CancelPendingPromptHover();
        _promptHoverCloseTimer.Stop();
    }

    private void PromptHoverCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_hoverRow is not null) _promptHoverCloseTimer.Start();
    }
    private void PromptHoverHost_SizeChanged(object sender, SizeChangedEventArgs e) => PositionPromptHover();
    private void PromptHoverHost_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (PromptHoverHost is { IsVisible: false }) HidePromptHover();
    }

    private void CancelPendingPromptHover()
    {
        _promptHoverOpenTimer.Stop();
        _pendingHoverRow = null;
    }

    private void ClosePromptHoverCard()
    {
        _promptHoverCloseTimer.Stop();
        if (_hoverRow is not null) _hoverRow.DataContextChanged -= PromptHoverRow_DataContextChanged;
        _hoverRow = null;
        PromptHoverCard.Visibility = Visibility.Collapsed;
        PromptHoverCard.DataContext = null;
    }

    private void HidePromptHover()
    {
        CancelPendingPromptHover();
        if (_hoverRow is not null) ClosePromptHoverCard();
    }
}
