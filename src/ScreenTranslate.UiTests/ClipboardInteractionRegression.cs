using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using OverTranslate.Services.ClipboardHistory;
using OverTranslate.Services;
using OverTranslate.Models;
using OverTranslate.Views.ClipboardHistory;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

public sealed partial class ScreenTranslateShellTests
{
    private static void VerifyClipboardRichClickResponsiveness()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-rich-click-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        var record = store.Add(new() { Text = "富文本点击回归", Html = "<b>富文本点击回归</b>", Rtf = @"{\rtf1\b clipboard}" });
        var dispatcher = Dispatcher.CurrentDispatcher;
        var inputProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCompleted = false;
        var responsiveDuringWrite = false;
        var apartment = ApartmentState.Unknown;
        object? text = null, html = null, rtf = null, historyOrigin = null;
        byte[]? publication = null;
        var pasteAfterWrite = false;
        var savedCopies = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref savedCopies);
        var window = new ClipboardHistoryWindow(store,
            item => ClipboardContent.CopyAsync(item, store, IntPtr.Zero, CancellationToken.None, data =>
            {
                apartment = Thread.CurrentThread.GetApartmentState();
                text = data.GetData(DataFormats.UnicodeText);
                html = data.GetData(DataFormats.Html);
                rtf = data.GetData(DataFormats.Rtf);
                historyOrigin = data.GetData(ClipboardContent.HistoryOrigin);
                publication = (data.GetData(ClipboardContent.HistoryPublication) as MemoryStream)?.ToArray();
                _ = dispatcher.InvokeAsync(inputProcessed.SetResult, DispatcherPriority.Input);
                responsiveDuringWrite = inputProcessed.Task.Wait(TimeSpan.FromSeconds(1));
                writeCompleted = true;
            }),
            () => Task.FromResult(pasteAfterWrite = writeCompleted), settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")))
        { Left = -10000, Top = -10000, ShowActivated = false };
        window.SetWindowPinned(true);
        try
        {
            window.ShowPanel();
            var list = (ListBox)window.FindName("HistoryList");
            PumpUntil(() =>
            {
                window.UpdateLayout();
                return !window.IsRefreshing && list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem;
            });
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var body = Visuals<TextBlock>(row).First(block => block.Text == record.Text);
            body.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseUpEvent });
            PumpUntil(() => !window.IsBusy && Volatile.Read(ref savedCopies) == 1);

            Assert.True(responsiveDuringWrite, "The UI dispatcher must process input before a slow rich clipboard write completes.");
            Assert.Equal(ApartmentState.STA, apartment);
            Assert.Equal(record.Text, text);
            Assert.Equal(record.Html, html);
            Assert.Equal(record.Rtf, rtf);
            Assert.Equal(record.Id, historyOrigin);
            Assert.Equal(16, Assert.IsType<byte[]>(publication).Length);
            Assert.True(pasteAfterWrite);
            Assert.False(window.IsVisible);
        }
        finally { window.Close(); Directory.Delete(folder, true); }
    }

    private static void VerifyClipboardClickPaste()
    {
        VerifyClipboardImeDocumentFeed();
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-interaction-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        store.Add(new() { Text = "自动回填回归测试", Source = "fixture.exe" });
        var savedCopies = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref savedCopies);
        var copies = 0;
        var pastes = 0;
        var pasteResult = true;
        var saveResult = true;
        TaskCompletionSource? pendingCopy = null;
        var settings = SettingsService.Instance.Current;
        var previousAutoPaste = settings.ClipboardAutoPaste;
        var previousRecording = settings.ClipboardHistoryEnabled;
        var settingsPath = Path.Combine(folder, "fixture-settings.json");
        var window = new ClipboardHistoryWindow(store, _ => { copies++; return pendingCopy?.Task ?? Task.CompletedTask; },
            () => { pastes++; return Task.FromResult(pasteResult); }, settings: settings,
            saveSettings: SaveFixtureSettings)
        { Left = -10000, Top = -10000, ShowActivated = false };
        window.SetWindowPinned(true);
        try
        {
            settings.ClipboardAutoPaste = true;
            settings.ClipboardHistoryEnabled = true;
            var settingsPage = new SettingsPage(_ => { }, SaveFixtureSettings);
            settingsPage.ShowQuickTools(false);
            var autoPaste = Assert.IsType<CheckBox>(settingsPage.FindName("AutoPasteCheckBox"));
            var settingsStatus = Assert.IsType<TextBlock>(settingsPage.FindName("ClipboardSettingsStatus"));
            Assert.True(autoPaste.IsChecked);
            Assert.Null(window.FindName("AutoPasteSwitch"));

            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing); window.UpdateLayout();
            var query = (System.Windows.Controls.TextBox)window.FindName("SearchBox");
            Assert.True(InputMethod.GetIsInputMethodEnabled(query));
            // 完整回归中前序窗口可能改变焦点；发送 Enter 前建立真实键盘操作的前提。
            Keyboard.Focus(query);
            Assert.True(query.IsKeyboardFocusWithin);
            query.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => !window.IsBusy);
            Assert.Equal(1, copies);
            Assert.Equal(1, pastes);
            Assert.False(window.IsVisible);
            PumpUntil(() => Volatile.Read(ref savedCopies) == 1);

            // 鼠标点击正文与 Enter 使用同一动作，不需要先右键选择“粘贴”。
            window.ShowPanel();
            var list = (ListBox)window.FindName("HistoryList");
            ClickRecord();
            PumpUntil(() => !window.IsBusy);
            Assert.Equal(2, pastes); Assert.False(window.IsVisible);
            PumpUntil(() => Volatile.Read(ref savedCopies) == 2);

            autoPaste.IsChecked = false;
            Assert.False(SettingsService.Parse(File.ReadAllText(settingsPath)).ClipboardAutoPaste);
            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing);
            ClickRecord();
            PumpUntil(() => !window.IsBusy && Volatile.Read(ref savedCopies) == 3);
            Assert.Equal(3, copies); Assert.Equal(2, pastes); Assert.False(window.IsVisible);

            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing);
            Keyboard.Focus(query);
            Assert.True(query.IsKeyboardFocusWithin);
            query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => !window.IsBusy && Volatile.Read(ref savedCopies) == 4);
            Assert.Equal(4, copies); Assert.Equal(2, pastes); Assert.False(window.IsVisible);

            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing);
            saveResult = false;
            autoPaste.IsChecked = true;
            Assert.False(settings.ClipboardAutoPaste);
            Assert.False(autoPaste.IsChecked);
            Assert.Equal(Visibility.Visible, settingsStatus.Visibility);
            Assert.Contains("保存失败", settingsStatus.Text);
            Assert.False(SettingsService.Parse(File.ReadAllText(settingsPath)).ClipboardAutoPaste);
            saveResult = true;
            autoPaste.IsChecked = true;
            Assert.True(autoPaste.IsChecked);
            Assert.Equal(Visibility.Collapsed, settingsStatus.Visibility);
            Assert.True(SettingsService.Parse(File.ReadAllText(settingsPath)).ClipboardAutoPaste);

            var slowCopy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingCopy = slowCopy;
            ClickRecord();
            Assert.True(window.IsBusy);
            Assert.Equal(5, copies);
            autoPaste.IsChecked = false;
            pendingCopy = null;
            slowCopy.SetResult();
            PumpUntil(() => !window.IsBusy && Volatile.Read(ref savedCopies) == 5);
            Assert.Equal(2, pastes);
            Assert.False(window.IsVisible);

            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing);
            var pasteMenu = list.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "粘贴到原应用"));
            pasteMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            PumpUntil(() => !window.IsBusy && Volatile.Read(ref savedCopies) == 6);
            Assert.Equal(6, copies);
            Assert.Equal(3, pastes);
            Assert.False(window.IsVisible);

            autoPaste.IsChecked = true;
            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing);
            var recording = (MenuItem)window.FindName("RecordHistoryMenuItem");
            recording.IsChecked = false; recording.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.False(SettingsService.Parse(File.ReadAllText(settingsPath)).ClipboardHistoryEnabled);
            Assert.NotEmpty(store.Read());
            VerifyPausedClipboardCapture(store, settings);
            PumpUntil(() => !window.IsRefreshing && list.Items.Count == 2);

            pasteResult = false;
            var action = window.ActivateSelectedAsync(); PumpUntil(() => action.IsCompleted); action.GetAwaiter().GetResult();
            Assert.True(window.IsVisible); Assert.Equal(4, pastes);
            Assert.Contains("无法自动粘贴", ((TextBlock)window.FindName("StatusText")).Text);
            window.Width = 560; window.Height = 700; window.UpdateLayout();
            Render(window, "clipboard-interaction-light", 560, 700);
            window.Width = 460; window.Height = 400; window.UpdateLayout();
            Render(window, "clipboard-interaction-minimum", 460, 400);
            VerifyClipboardMenus(window, "light");
            ApplyTheme(System.Windows.Application.Current, "Dark");
            Render(window, "clipboard-interaction-dark", 460, 400);
            VerifyClipboardMenus(window, "dark");
            ApplyTheme(System.Windows.Application.Current, "Light");

            void ClickRecord()
            {
                PumpUntil(() =>
                {
                    window.UpdateLayout();
                    return !window.IsRefreshing && list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem;
                });
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                var body = Visuals<TextBlock>(item).First(t => t.Text == "自动回填回归测试");
                body.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseUpEvent });
            }
        }
        finally
        {
            settings.ClipboardAutoPaste = previousAutoPaste;
            settings.ClipboardHistoryEnabled = previousRecording;
            window.Close();
            Directory.Delete(folder, true);
        }

        bool SaveFixtureSettings() => saveResult && SettingsService.TrySave(settingsPath, new AppSettings
        {
            ClipboardAutoPaste = settings.ClipboardAutoPaste,
            ClipboardHistoryEnabled = settings.ClipboardHistoryEnabled
        });

        VerifyClipboardFirstWake(click: false);
        VerifyClipboardFirstWake(click: true);
        VerifyClipboardFirstWake(click: false, slow: true);
        VerifyClipboardFirstWake(click: false, cancel: true);
        VerifyClipboardPointerActivation();
        VerifyClipboardStorageDirectory();
        VerifyClipboardDragOut();
    }

    private static void VerifyClipboardImeDocumentFeed()
    {
        const int wmImeRequest = 0x0288;
        const int imrReconvertString = 0x0004;
        const int imrDocumentFeed = 0x0007;
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-ime-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        var record = store.Add(new() { Text = "合成中文搜索" });
        store.Add(new() { Text = "other fixture" });
        var window = new ClipboardHistoryWindow(store, settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")))
        { Left = -10000, Top = -10000 };
        var query = (TextBox)window.FindName("SearchBox");
        HwndSourceHook nextHook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            // 让断言不依赖 CI 是否安装中文输入法。覆盖的两项都是合法的缓冲区大小查询。
            if (message != wmImeRequest || lParam != IntPtr.Zero
                || (long)wParam is not (imrReconvertString or imrDocumentFeed)) return IntPtr.Zero;
            handled = true;
            return new IntPtr(1);
        };
        window.SourceInitialized += (_, _) => ((HwndSource)PresentationSource.FromVisual(window)).AddHook(nextHook);
        try
        {
            window.SetWindowPinned(true);
            window.ShowPanel();
            PumpUntil(() => !window.IsRefreshing && query.IsKeyboardFocusWithin);
            var hwnd = new WindowInteropHelper(window).Handle;
            Assert.Equal(IntPtr.Zero, SendMessage(hwnd, wmImeRequest, new IntPtr(imrDocumentFeed), IntPtr.Zero));
            Assert.Equal(new IntPtr(1), SendMessage(hwnd, wmImeRequest, new IntPtr(imrReconvertString), IntPtr.Zero));
            Assert.True(InputMethod.GetIsInputMethodEnabled(query));
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, query, "中文", TextCompositionAutoComplete.On));
            Assert.Equal("中文", query.Text);
            PumpUntil(() => !window.IsRefreshing);
            Assert.Single(((ListBox)window.FindName("HistoryList")).Items);
            Assert.Equal(record.Id, window.SelectedRecord?.Id);
        }
        finally
        {
            window.Close();
            GC.KeepAlive(nextHook);
            Directory.Delete(folder, true);
        }
    }

    private static void VerifyClipboardFirstWake(bool click, bool cancel = false, bool slow = false)
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-first-wake-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        store.Add(new() { Text = "首次唤醒测试" });
        var copies = 0;
        var pastes = 0;
        var saved = 0;
        store.Changed += (_, _) => Interlocked.Exchange(ref saved, 1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gate = typeof(ClipboardHistoryStore).GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(store)!;
        var holding = slow ? Task.Run(() => { lock (gate) { entered.Set(); release.Wait(TimeSpan.FromSeconds(15)); } }) : Task.CompletedTask;
        if (slow) Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var window = new ClipboardHistoryWindow(store, _ => { copies++; return Task.CompletedTask; },
            () => { pastes++; return Task.FromResult(true); }, settings: new AppSettings(), saveSettings: () => true,
            syncActivities: new OverTranslate.Services.Lan.SyncActivityStore(Path.Combine(folder, "activity.json")))
        { Left = -10000, Top = -10000 };
        // 为真实 Open 路径注入临时存储，避免读取个人剪贴板历史。
        var current = typeof(ClipboardHistoryWindow).GetField("_current", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var loader = typeof(ClipboardHistoryRuntime).GetField("StoreLoader", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var pending = typeof(ClipboardHistoryStoreLoader).GetField("_pending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var previousStore = pending.GetValue(loader);
        Assert.Null(current.GetValue(null));
        current.SetValue(null, window);
        pending.SetValue(loader, Task.FromResult(store));
        var query = (TextBox)window.FindName("SearchBox");
        Assert.True(InputMethod.GetIsInputMethodEnabled(query));
        var list = (ListBox)window.FindName("HistoryList");
        var shown = false;
        window.ContentRendered += (_, _) => shown = true;
        Window? competingWindow = null;
        try
        {
            ClipboardHistoryWindow.Open();
            if (slow)
            {
                PumpUntil(() => shown);
                Assert.True(window.IsVisible);
                Assert.True(window.IsRefreshing);
                Assert.Null(window.SelectedRecord);
                Assert.Contains("加载", ((TextBlock)window.FindName("EmptyTitle")).Text);
                query.Text = "首次";
                Assert.Equal("首次", query.Text);
                window.SetWindowPinned(true);
                competingWindow = new Window { Width = 140, Height = 75, ShowInTaskbar = false };
                competingWindow.Show();
                KeyboardForeground.Activate(competingWindow);
                PumpUntil(() => competingWindow.IsActive && !query.IsKeyboardFocusWithin);
                release.Set(); holding.GetAwaiter().GetResult();
            }
            if (cancel)
            {
                ClipboardHistoryWindow.Toggle();
                PumpUntil(() => !window.IsRefreshing);
                Assert.False(window.IsVisible);
                Assert.Equal(0, copies);
                ClipboardHistoryWindow.Open();
            }
            PumpUntil(() => shown && !window.IsRefreshing && !window.IsBusy);
            if (competingWindow is not null)
            {
                // 模拟用户切回面板继续刚才的搜索，再在真正属于搜索框的焦点上发送 Enter。
                KeyboardForeground.Activate(window);
                PumpUntil(() => window.IsActive);
                Keyboard.Focus(query);
                Assert.True(query.IsKeyboardFocusWithin);
            }
            window.UpdateLayout();
            if (click)
            {
                var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                var body = Visuals<TextBlock>(item).First(t => t.Text == "首次唤醒测试");
                body.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseUpEvent });
            }
            else query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            PumpUntil(() => !window.IsBusy);
            Assert.Equal(1, copies);
            Assert.Equal(1, pastes);
            Assert.False(window.IsVisible);
            PumpUntil(() => Volatile.Read(ref saved) == 1);
        }
        finally
        {
            release.Set(); holding.GetAwaiter().GetResult();
            competingWindow?.Close();
            ClipboardHistoryWindow.Shutdown();
            pending.SetValue(loader, previousStore); Directory.Delete(folder, true);
        }
    }

    private static void VerifyPausedClipboardCapture(ClipboardHistoryStore store, AppSettings settings)
    {
        var reads = 0;
        using var runtime = new ClipboardHistoryRuntime(System.Windows.Threading.Dispatcher.CurrentDispatcher,
            Task.FromResult(store), capture: () => { reads++; return new(new ClipboardRecord { Text = "录制测试" }, null); },
            sequence: () => 1, listen: false, recordingEnabled: () => settings.ClipboardHistoryEnabled);
        runtime.TrackCapture(); Assert.Equal(0, reads);
        settings.ClipboardHistoryEnabled = true;
        runtime.TrackCapture(); Assert.Equal(1, reads);
        var stop = runtime.StopAndDrainAsync(); PumpUntil(() => stop.IsCompleted); stop.GetAwaiter().GetResult();
        Assert.Contains(store.Read(), r => r.Text == "录制测试");
    }

    private static void VerifyClipboardMenus(ClipboardHistoryWindow window, string theme)
    {
        var button = (Button)window.FindName("MenuButton");
        var settingsItem = Assert.Single(button.ContextMenu.Items.OfType<MenuItem>().Where(item => Equals(item.Header, "剪贴板设置")));
        Assert.False(settingsItem.IsCheckable);
        Assert.DoesNotContain(button.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "自动填入原输入框"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        VerifyClipboardMenuVisual(window, button.ContextMenu, $"clipboard-settings-{theme}", expectedRows: 9, expectedSwitches: 1);

        var history = (ListBox)window.FindName("HistoryList");
        var recordMenu = history.ContextMenu;
        recordMenu.PlacementTarget = history;
        recordMenu.IsOpen = true;
        VerifyClipboardMenuVisual(window, recordMenu, $"clipboard-record-menu-{theme}", expectedRows: 6, expectedSwitches: 0);
    }

    private static void VerifyClipboardMenuVisual(ClipboardHistoryWindow window, ContextMenu menu, string name, int expectedRows, int expectedSwitches)
    {
        menu.UpdateLayout();
        var settle = System.Diagnostics.Stopwatch.StartNew();
        PumpUntil(() => settle.ElapsedMilliseconds >= 250);
        Assert.True(menu.IsOpen, $"{name} should stay open.");
        Assert.True(window.IsVisible, $"{name} should not dismiss its owner.");
        Assert.True(menu.ActualWidth >= 292 && menu.ActualWidth < 440);
        var rows = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(expectedRows, rows.Length);
        Assert.Equal(expectedSwitches, rows.Count(row => row.IsCheckable));
        Assert.All(menu.Items.OfType<Separator>(), separator =>
            Assert.Equal(2, Assert.Single(Visuals<Border>(separator)).ActualHeight));
        foreach (var row in rows)
        {
            var glyph = Assert.IsType<TextBlock>(row.Template.FindName("MenuGlyph", row));
            Assert.False(string.IsNullOrWhiteSpace(glyph.Text));
            Assert.Equal(22, glyph.ActualWidth);
            var toggle = Assert.IsType<CheckBox>(row.Template.FindName("Switch", row));
            Assert.Equal(row.IsCheckable ? Visibility.Visible : Visibility.Collapsed, toggle.Visibility);
            if (row.IsCheckable) Assert.Equal(row.IsChecked, toggle.IsChecked);
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)menu.ActualWidth, (int)menu.ActualHeight,
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(menu);
        var directory = Path.Combine(AppContext.BaseDirectory, "ui-evidence"); Directory.CreateDirectory(directory);
        using var output = File.Create(Path.Combine(directory, name + ".png"));
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap)); png.Save(output);
        var closed = false;
        RoutedEventHandler onClosed = (_, _) => closed = true;
        menu.Closed += onClosed;
        try
        {
            menu.IsOpen = false;
            PumpUntil(() => closed);
        }
        finally { menu.Closed -= onClosed; }
    }
}
