using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.ClipboardHistory;
using OverTranslate.Services.Library;
using OverTranslate.Views.ClipboardHistory;
using OverTranslate.Views.Library;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public sealed partial class ScreenTranslateShellTests
{
    private static void VerifyClipboardImageHoverPlacement()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-image-hover-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        var bitmap = BitmapSource.Create(640, 320, 96, 96, PixelFormats.Bgr32, null, new byte[640 * 320 * 4], 640 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        store.Add(new(), png.ToArray());

        var window = new ClipboardHistoryWindow(store, settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")));
        InputMethod.SetIsInputMethodEnabled((TextBox)window.FindName("SearchBox"), false);
        Assert.True(HoverGetCursorPos(out var cursor));
        var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        try
        {
            Assert.True(HoverSetCursorPos(area.Left + 5, area.Top + 5));
            window.SetWindowPinned(true);
            window.ShowPanel();
            NativePasteShowWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle, 5);
            ScreenGeometry.MoveToPhysical(window, area.Left + area.Width / 3, area.Top + 20);
            var list = (ListBox)window.FindName("HistoryList");
            PumpUntil(() => !window.IsRefreshing && list.Items.Count == 1);
            window.UpdateLayout();
            var card = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var thumbnail = Assert.Single(Visuals<Image>(card));
            PumpUntil(() => thumbnail.Source is not null && thumbnail.ActualWidth > 0);
            var point = thumbnail.PointToScreen(new Point(thumbnail.ActualWidth / 2, thumbnail.ActualHeight / 2));
            Assert.True(HoverSetCursorPos((int)point.X, (int)point.Y));
            var tip = Assert.IsType<ToolTip>(thumbnail.ToolTip);
            var preview = Assert.IsType<Image>(tip.Content);
            try { PumpUntil(() => tip.IsOpen && preview.Source is not null && preview.ActualHeight > 0); }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Hover={thumbnail.IsMouseOver}, open={tip.IsOpen}, source={preview.Source is not null}, height={preview.ActualHeight}, viewport={area}, card={card.PointToScreen(new Point(0, card.ActualHeight))}, bounds={ScreenGeometry.PhysicalBounds(window)}, max={preview.MaxWidth}x{preview.MaxHeight}, target={tip.PlacementTarget?.GetType().Name}", ex);
            }

            var previewBottomRight = preview.PointToScreen(new Point(preview.ActualWidth, preview.ActualHeight));
            var cardBottom = card.PointToScreen(new Point(0, card.ActualHeight)).Y;
            var bounds = ScreenGeometry.PhysicalBounds(window);
            Assert.True(tip.PointToScreen(new Point(tip.ActualWidth, 0)).X < bounds.Left);
            Assert.InRange(previewBottomRight.Y - cardBottom, -1, 1);
            Assert.InRange(preview.ActualWidth / preview.ActualHeight, 1.98, 2.02);
            Assert.True(tip.PointToScreen(new Point()).X >= area.Left);

            Assert.True(HoverSetCursorPos(area.Left + 5, area.Top + 5));
            PumpUntil(() => !tip.IsOpen && preview.Source is null);

            ScreenGeometry.MoveToPhysical(window, area.Left, area.Top + 20);
            bool? openingHandled = null;
            thumbnail.AddHandler(ToolTipService.ToolTipOpeningEvent,
                new ToolTipEventHandler((_, args) => openingHandled = args.Handled), handledEventsToo: true);
            point = thumbnail.PointToScreen(new Point(thumbnail.ActualWidth / 2, thumbnail.ActualHeight / 2));
            Assert.True(HoverSetCursorPos((int)point.X, (int)point.Y));
            PumpUntil(() => openingHandled.HasValue);
            Assert.True(openingHandled);
            Assert.False(tip.IsOpen);
        }
        finally
        {
            window.Close();
            HoverSetCursorPos(cursor.X, cursor.Y);
            Directory.Delete(folder, true);
        }
    }

    private static void VerifyLibraryWheelWithoutClick()
    {
        var state = new LibraryState
        {
            Prompts = Enumerable.Range(1, 45).Select(i => new LibraryPrompt
                { Title = $"滚轮测试 {i:00}", Content = "测试正文" }).ToList()
        };
        var store = new LibraryStore(Path.Combine(Path.GetTempPath(), $"library-wheel-{Guid.NewGuid():N}", "library.json"));
        var window = new LibraryWindow(store, initialState: state)
        {
            ShowActivated = false, Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 180, Top = 40
        };
        var other = new Window { Width = 160, Height = 80, Left = 10, Top = 10, ShowInTaskbar = false };
        Assert.True(HoverGetCursorPos(out var cursor));
        try
        {
            window.Show();
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            NativePasteShowWindow(handle, 4); // SW_SHOWNOACTIVATE
            other.Show();
            var otherHandle = new System.Windows.Interop.WindowInteropHelper(other).Handle;
            NativePasteShowWindow(otherHandle, 5);
            KeyboardForeground.Activate(other);
            PumpUntil(() => other.IsActive && !window.IsActive);
            window.UpdateLayout();
            var list = (ListBox)window.FindName("PromptList");
            var scroll = Visuals<ScrollViewer>(list).First();
            Assert.True(scroll.ScrollableHeight > 0);
            var selection = list.SelectedItem;
            var inside = list.PointToScreen(new Point(list.ActualWidth / 2, 100));
            var point = new System.Drawing.Point((int)inside.X, (int)inside.Y);

            // 原生消息的屏幕坐标命中列表，即使 WPF 鼠标状态仍指向前台窗口。
            var outside = other.PointToScreen(new Point(30, 30));
            Assert.True(HoverSetCursorPos((int)outside.X, (int)outside.Y));
            PumpUntil(() => !list.IsMouseOver);
            Assert.Equal(handle, HoverWindowFromPoint(point));
            var coordinates = (point.X & 0xffff) | ((point.Y & 0xffff) << 16);
            SendMessage(handle, 0x020A, new IntPtr(-120 << 16), new IntPtr(coordinates));
            PumpUntil(() => scroll.VerticalOffset > 0);
            var oneNotch = scroll.VerticalOffset;
            scroll.ScrollToTop();
            PumpUntil(() => scroll.VerticalOffset == 0);

            Assert.True(HoverSetCursorPos(point.X, point.Y));
            Assert.Equal(handle, HoverWindowFromPoint(point));
            Assert.Equal(1u, HoverSendInput(1, new HoverInput { Data = -120, Flags = 0x0800 }, Marshal.SizeOf<HoverInput>()));
            PumpUntil(() => scroll.VerticalOffset > 0);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Equal(oneNotch, scroll.VerticalOffset);
            Assert.Equal(otherHandle, NativePasteGetForeground());
            Assert.Same(selection, list.SelectedItem);
        }
        finally
        {
            window.CloseForTests();
            other.Close();
            HoverSetCursorPos(cursor.X, cursor.Y);
        }
    }

    private static void VerifyRealtimeLanguageWheelWithoutClick()
    {
        var other = new Window { Width = 160, Height = 80, Left = 10, Top = 10, ShowInTaskbar = false };
        var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var anchor = new System.Drawing.Rectangle(screen.Left + 260, screen.Top + 120, 100, 30);
        var menu = new RealtimeLanguageMenu(RealtimeLanguageMenuKind.Target, "en", anchor, anchor, screen);
        Assert.True(HoverGetCursorPos(out var cursor));
        try
        {
            other.Show();
            var foreground = new System.Windows.Interop.WindowInteropHelper(other).Handle;
            NativePasteShowWindow(foreground, 5);
            KeyboardForeground.Activate(other);
            PumpUntil(() => other.IsActive);
            menu.Show();
            var handle = new System.Windows.Interop.WindowInteropHelper(menu).Handle;
            NativePasteShowWindow(handle, 4);
            var scroll = (ScrollViewer)menu.FindName("ItemsScroll");
            PumpUntil(() => menu.Opacity == 1 && scroll.ScrollableHeight > 0);
            var inside = scroll.PointToScreen(new Point(scroll.ActualWidth / 2, scroll.ActualHeight / 2));
            var point = new System.Drawing.Point((int)inside.X, (int)inside.Y);
            Assert.True(HoverSetCursorPos(point.X, point.Y));
            Assert.Equal(handle, HoverWindowFromPoint(point));
            var offset = scroll.VerticalOffset;
            var delta = offset == 0 ? -120 : 120;
            Assert.Equal(1u, HoverSendInput(1, new HoverInput { Data = delta, Flags = 0x0800 }, Marshal.SizeOf<HoverInput>()));
            PumpUntil(() => scroll.VerticalOffset != offset);
            Assert.Equal(foreground, NativePasteGetForeground());
        }
        finally
        {
            menu.Dismiss(giveBackForeground: false, "wheel test finished");
            other.Close();
            HoverSetCursorPos(cursor.X, cursor.Y);
        }
    }

    private static void VerifyClipboardPointerActivation()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-hover-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        for (var i = 0; i < 45; i++) store.Add(new() { Text = "滚轮激活测试 " + i });
        var copies = 0;
        var window = new ClipboardHistoryWindow(store, _ => { copies++; return Task.CompletedTask; },
            settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")))
        { Left = 80, Top = 80, ShowActivated = false };
        InputMethod.SetIsInputMethodEnabled((TextBox)window.FindName("SearchBox"), false);
        var other = new Window { Width = 160, Height = 80, Left = 700, Top = 80,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
        Assert.True(HoverGetCursorPos(out var cursor));
        try
        {
            Assert.True(HoverSetCursorPos(10, 10));
            // 测试中保持窗口可见，以独立建立“已显示但未激活”的前提。
            window.SetWindowPinned(true);
            window.ShowPanel();
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            // 测试宿主以隐藏窗口启动，显式显示本测试创建的窗口。
            NativePasteShowWindow(handle, 5);
            Assert.True(NativePasteIsWindowVisible(handle));
            PumpUntil(() => !window.IsRefreshing);
            Assert.NotNull(window.SelectedRecord);
            window.UpdateLayout();
            other.Show(); other.Activate();
            var otherHandle = new System.Windows.Interop.WindowInteropHelper(other).Handle;
            NativePasteShowWindow(otherHandle, 5);
            KeyboardForeground.Activate(other);
            Assert.Equal(otherHandle, NativePasteGetForeground());
            PumpUntil(() => other.IsActive && !window.IsActive);
            var list = (ListBox)window.FindName("HistoryList");
            var scroll = Visuals<ScrollViewer>(list).First();
            var selection = window.SelectedRecord!.Id;
            var targetField = typeof(ClipboardHistoryWindow).GetField("_pasteTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var target = new OriginalApplicationPaste.Target(new IntPtr(1234), new IntPtr(5678), 123);
            targetField.SetValue(window, target);
            var inside = list.PointToScreen(new Point(list.ActualWidth / 2, 100));
            Assert.True(HoverSetCursorPos((int)inside.X, (int)inside.Y));
            PumpUntil(() => window.IsActive && NativePasteGetForeground() == handle);
            Assert.Equal(target, (OriginalApplicationPaste.Target)targetField.GetValue(window)!);

            // 确认真实前台后投递原生滚轮消息，不发送鼠标点击或向用户应用注入输入。
            var wheelEvents = 0;
            string? wheelSource = null;
            window.PreviewMouseWheel += (_, e) => { wheelEvents++; wheelSource = e.OriginalSource?.GetType().Name; };
            Assert.Equal(handle, NativePasteGetForeground());
            var coordinates = ((int)inside.X & 0xffff) | (((int)inside.Y & 0xffff) << 16);
            Assert.True(HoverPostMessage(handle, 0x020A, new IntPtr(-120 << 16), new IntPtr(coordinates)));
            try { PumpUntil(() => scroll.VerticalOffset > 0); }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Wheel events={wheelEvents}, source={wheelSource}, focused={Keyboard.FocusedElement?.GetType().Name}, active={window.IsActive}, mouseOver={list.IsMouseOver}, scrollable={scroll.ScrollableHeight}", ex);
            }
            Assert.Equal(selection, window.SelectedRecord!.Id);
            Assert.Equal(0, copies);

            Keyboard.Focus(list);
            var focus = Keyboard.FocusedElement;
            var offset = scroll.VerticalOffset;
            Assert.True(HoverSetCursorPos(10, 10));
            PumpUntil(() => !window.IsMouseOver);
            Assert.True(HoverSetCursorPos((int)inside.X, (int)inside.Y));
            PumpUntil(() => window.IsMouseOver);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Same(focus, Keyboard.FocusedElement);
            Assert.Equal(offset, scroll.VerticalOffset);
            Assert.Equal(0, copies);

            scroll.ScrollToTop();
            PumpUntil(() => scroll.VerticalOffset == 0);
            window.Dismiss();
            var outside = other.PointToScreen(new Point(30, 30));
            Assert.True(HoverSetCursorPos((int)outside.X, (int)outside.Y));
            KeyboardForeground.Activate(other);
            PumpUntil(() => other.IsActive && !window.IsMouseOver);
            window.ToggleVisibility();
            Assert.Equal(handle, NativePasteGetForeground());
            PumpUntil(() => !window.IsRefreshing && list.IsEnabled);
            Assert.False(list.IsMouseOver);
            // 移入后立即通过系统输入队列滚动一格，全程不点击。
            var listPoint = new System.Drawing.Point((int)inside.X, (int)inside.Y);
            Assert.True(HoverSetCursorPos(listPoint.X, listPoint.Y));
            Assert.Equal(handle, HoverWindowFromPoint(listPoint));
            Assert.Equal(1u, HoverSendInput(1, new HoverInput { Data = -120, Flags = 0x0800 }, Marshal.SizeOf<HoverInput>()));
            PumpUntil(() => scroll.VerticalOffset > 0);
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Equal(offset, scroll.VerticalOffset);
            Assert.Equal(0, copies);

            scroll.ScrollToTop();
            PumpUntil(() => scroll.VerticalOffset == 0);
            window.Dismiss();
            PumpUntil(() => !window.IsMouseOver);
            window.ToggleVisibility();
            Assert.Equal(handle, NativePasteGetForeground());
            // 鼠标一直停在列表区域。直接投递第一格滚轮，避免先处理移动消息。
            // 标题栏处的滚轮消息不应被错误投递到列表。
            var header = window.PointToScreen(new Point(20, 24));
            var headerCoordinates = ((int)header.X & 0xffff) | (((int)header.Y & 0xffff) << 16);
            SendMessage(handle, 0x020A, new IntPtr(-120 << 16), new IntPtr(headerCoordinates));
            SendMessage(handle, 0x020A, new IntPtr(-120 << 16), new IntPtr(coordinates));
            PumpUntil(() => scroll.VerticalOffset > 0);
            Assert.Equal(offset, scroll.VerticalOffset);
            Assert.Equal(selection, window.SelectedRecord!.Id);
            Assert.Equal(0, copies);

            window.Dismiss();
            window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.False(window.IsVisible);
        }
        finally
        {
            window.Close(); other.Close();
            HoverSetCursorPos(cursor.X, cursor.Y);
            Directory.Delete(folder, true);
        }
    }

    private static void VerifyClipboardSearchPreview()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-search-preview-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        var text = string.Concat(Enumerable.Repeat("第一段正文\n", 120)) + "关键词 carry-over KEYWORD\n全文结束";
        store.Add(new() { Text = text });
        store.Add(new() { Text = "富文本示例", Html = "<a href='https://example.test/keyword'>富文本示例</a>" });
        var window = new ClipboardHistoryWindow(store, _ => throw new InvalidOperationException("悬停不应复制"),
            settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")))
        { Left = 80, Top = 80, ShowActivated = false };
        var search = (TextBox)window.FindName("SearchBox");
        InputMethod.SetIsInputMethodEnabled(search, false);
        var list = (ListBox)window.FindName("HistoryList");
        var popup = (System.Windows.Controls.Primitives.Popup)window.FindName("HoverPreview");
        var preview = (TextBlock)window.FindName("HoverPreviewText");
        var scroll = (ScrollViewer)window.FindName("HoverPreviewScroll");
        Assert.True(HoverGetCursorPos(out var cursor));
        try
        {
            Assert.True(HoverSetCursorPos(10, 10));
            window.SetWindowPinned(true);
            window.ShowPanel();
            NativePasteShowWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle, 5);
            search.Text = "keyword";
            PumpUntil(() => !window.IsRefreshing && list.Items.Count == 2);
            window.UpdateLayout();

            static string InlineText(TextBlock block) =>
                string.Concat(block.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text));

            var html = Visuals<TextBlock>(list).Single(block => InlineText(block).Contains("example.test/keyword"));
            var htmlHit = Assert.Single(html.Inlines.OfType<System.Windows.Documents.Run>().Where(run => run.Background is not null));
            Assert.Equal("keyword", htmlHit.Text);

            var card = Visuals<TextBlock>(list).Single(block => InlineText(block).Contains("carry-over"));
            var hit = Assert.Single(card.Inlines.OfType<System.Windows.Documents.Run>().Where(run => run.Background is not null));
            Assert.Equal("KEYWORD", hit.Text);
            if (!SystemParameters.HighContrast)
                Assert.Equal(System.Windows.Media.Color.FromRgb(139, 248, 155),
                    Assert.IsType<System.Windows.Media.SolidColorBrush>(hit.Background).Color);

            var point = card.PointToScreen(new Point(card.ActualWidth / 2, card.ActualHeight / 2));
            Assert.True(HoverSetCursorPos((int)point.X, (int)point.Y));
            PumpUntil(() => popup.IsOpen && scroll.ScrollableHeight > 0);
            Assert.Equal(text, InlineText(preview));
            Assert.Contains(preview.Inlines.OfType<System.Windows.Documents.Run>(), run => run.Text == "KEYWORD" && run.Background is not null);

            point = scroll.PointToScreen(new Point(20, 20));
            Assert.True(HoverSetCursorPos((int)point.X, (int)point.Y));
            PumpUntil(() => scroll.IsMouseOver);
            var handle = Assert.IsType<System.Windows.Interop.HwndSource>(PresentationSource.FromVisual(scroll)).Handle;
            var coordinates = ((int)point.X & 0xffff) | (((int)point.Y & 0xffff) << 16);
            Assert.True(HoverPostMessage(handle, 0x020A, new IntPtr(-120 << 16), new IntPtr(coordinates)));
            PumpUntil(() => scroll.VerticalOffset > 0);
            scroll.ScrollToEnd();
            PumpUntil(() => scroll.VerticalOffset == scroll.ScrollableHeight);
            Assert.True(popup.IsOpen);

            Assert.True(HoverSetCursorPos(10, 10));
            PumpUntil(() => !popup.IsOpen);
            search.Clear();
            PumpUntil(() => !window.IsRefreshing);
            window.UpdateLayout();
            Assert.DoesNotContain(Visuals<TextBlock>(list).SelectMany(block => block.Inlines.OfType<System.Windows.Documents.Run>()),
                run => run.Background is not null);
        }
        finally
        {
            window.Close();
            HoverSetCursorPos(cursor.X, cursor.Y);
            Directory.Delete(folder, true);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SetCursorPos")]
    private static extern bool HoverSetCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
    private static extern bool HoverGetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool HoverPostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern IntPtr HoverWindowFromPoint(System.Drawing.Point point);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct HoverInput
    {
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "SendInput")]
    private static extern uint HoverSendInput(uint count, in HoverInput input, int size);
}
