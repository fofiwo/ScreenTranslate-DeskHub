using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Services.Library;
using OverTranslate.Views.Library;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;

namespace OverTranslate.Tests;

public sealed partial class ScreenTranslateShellTests
{
    private sealed class CategoryHandler : System.Net.Http.HttpMessageHandler
    {
        public bool Fail { get; set; }
        public string CategoryName { get; set; } = "视觉还原";
        public int Requests { get; private set; }
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (Fail) return new(System.Net.HttpStatusCode.ServiceUnavailable);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            using var data = JsonDocument.Parse(payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var assignments = data.RootElement.GetProperty("prompts").EnumerateArray().Select(p => new
            {
                id = p.GetProperty("id").GetString(), category = CategoryName, reason = "有指定参考图，目标是还原视觉效果",
                tags = new[] { "截图对比" }, title = "对照参考图检查界面差异", description = "截图对照指定参考图，检查并修正界面差异。"
            }).ToArray();
            var answer = JsonSerializer.Serialize(new { categories = new[] { new { name = CategoryName, description = "对照指定参考图还原界面；开放式设计归界面设计。" } }, assignments });
            return new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } })) };
        }
    }

    private static void VerifyPromptCategories(string directory)
    {
        VerifyPromptPinning(directory);
        var store = new LibraryStore(System.IO.Path.Combine(directory, "categories", "library.json"));
        store.Update(s => { s.Ai.Model = "fixture"; s.Ai.Endpoint = "http://localhost/v1"; });
        var review = store.SavePrompt(new() { Title = "代码回归审查", Description = "检查实现正确性", Content = "审查代码", Category = "代码审查", CategoryDescription = "检查实现正确性与回归", Tags = ["回归验证"] });
        store.SavePrompt(new() { Title = "截图迭代对比", Description = "对照参考图检查界面差异", Content = "对照参考图", Category = "视觉还原", CategoryDescription = "对照参考图还原视觉效果", Tags = ["截图对比"] });
        for (var i = 0; i < 16; i++) store.SavePrompt(new() { Title = "示例分类 " + i, Content = "fixture", Category = "领域任务" + i, CategoryDescription = "独立任务示例" });
        var copies = 0;
        var handler = new CategoryHandler();
        var window = new LibraryWindow(store, new LibraryHttp(handler), _ => copies++)
        { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        T Control<T>(string name) => (T)window.FindName(name);
        void Invoke(string method) => typeof(LibraryWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [window, new RoutedEventArgs()]);
        try
        {
            window.Show(); window.UpdateLayout();
            var categoryFilter = Control<ComboBox>("CategoryFilter");
            Assert.Equal(20, categoryFilter.Items.Count);
            Assert.Equal("全部分类 · 18", ((LibraryWindow.CategoryChoice)categoryFilter.SelectedItem).Label);
            categoryFilter.IsDropDownOpen = true;
            var popup = (Popup)categoryFilter.Template.FindName("PART_Popup", categoryFilter);
            PumpUntil(() => popup.IsOpen && Visuals<ScrollViewer>(popup.Child).Single().ScrollableHeight > 0);
            var options = Visuals<ScrollViewer>(popup.Child).Single();
            Assert.InRange(options.ActualHeight, 32, categoryFilter.MaxDropDownHeight);
            options.ScrollToEnd();
            options.UpdateLayout();
            Assert.Equal(options.ScrollableHeight, options.VerticalOffset);
            categoryFilter.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(categoryFilter)!, Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            categoryFilter.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(categoryFilter)!, Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.False(categoryFilter.IsDropDownOpen);
            Assert.True(window.IsVisible);
            categoryFilter.SelectedItem = categoryFilter.Items.Cast<LibraryWindow.CategoryChoice>().Single(c => c.Value == "视觉还原");
            Assert.Equal("对照参考图还原视觉效果", categoryFilter.ToolTip);
            Assert.Single(Control<ListBox>("PromptList").Items);
            Render(window, "prompt-categories-desktop", 1120, 760);
            categoryFilter.IsDropDownOpen = true;
            PumpUntil(() => popup.IsOpen && options.ActualHeight >= 32);
            var popupBitmap = new RenderTargetBitmap((int)Math.Ceiling(((FrameworkElement)popup.Child).ActualWidth),
                (int)Math.Ceiling(((FrameworkElement)popup.Child).ActualHeight), 96, 96, PixelFormats.Pbgra32);
            popupBitmap.Render(popup.Child);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(popupBitmap));
            using (var output = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, "ui-evidence", "prompt-category-dropdown.png")))
                encoder.Save(output);
            categoryFilter.IsDropDownOpen = false;
            var tags = Control<ListBox>("TagFilters");
            var screenshotTag = Assert.IsType<LibraryWindow.TagChoice>(Assert.Single(tags.Items.Cast<object>()));
            Assert.Equal(new LibraryWindow.TagChoice("截图对比", 1), screenshotTag);
            tags.SelectedItems.Add(screenshotTag);
            Assert.Equal("细分标签 · 1（已选 1）", Control<TextBlock>("TagFilterLabel").Text);
            var tagToggle = Control<ToggleButton>("TagFilterToggle");
            tagToggle.IsChecked = true;
            Render(window, "prompt-categories-tags-minimum", 880, 580);
            Assert.True(Control<Border>("TagPanel").IsVisible);
            Assert.False(Control<FrameworkElement>("PromptDetail").IsVisible);
            AssertInside(Control<Border>("TagPanel"), Control<Button>("CompleteTagFilters"));
            Control<TextBox>("TagSearch").Text = "不存在的标签";
            Assert.Empty(tags.Items);
            Assert.Equal("细分标签 · 1（已选 1）", Control<TextBlock>("TagFilterLabel").Text);
            Assert.Equal("没有匹配的标签", Control<TextBlock>("TagEmpty").Text);
            Control<TextBox>("TagSearch").Clear();
            Assert.Equal(screenshotTag, Assert.Single(tags.SelectedItems.Cast<object>()));
            tagToggle.IsChecked = false;
            Control<TextBox>("PromptSearch").Text = "代码";
            Assert.Empty(Control<ListBox>("PromptList").Items);
            Assert.Equal(Visibility.Visible, Control<Button>("SearchAllPrompts").Visibility);
            Control<Button>("SearchAllPrompts").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(((LibraryWindow.CategoryChoice)categoryFilter.SelectedItem).Value);
            Assert.Equal("细分标签 · 2", Control<TextBlock>("TagFilterLabel").Text);
            Assert.Single(Control<ListBox>("PromptList").Items);
            Control<TextBox>("PromptSearch").Clear();
            var list = Control<ListBox>("PromptList");
            list.SelectedItem = list.Items.Cast<LibraryPrompt>().Single(p => p.Id == review.Id);
            list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.Equal(0, copies);
            list.ScrollIntoView(list.SelectedItem);
            Render(window, "prompt-categories-minimum", 880, 580);

            Invoke("NewPrompt_Click");
            Control<TextBox>("PromptBody").Text = "保存后对照参考截图检查差异";
            Control<Button>("SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => store.Read().Prompts.Any(p => p.Title == "对照参考图检查界面差异"));
            PumpUntil(() => Control<TextBlock>("SaveNoticeText").Text.Contains("整理完成"));
            Assert.Equal(1, handler.Requests);
            var created = store.Read().Prompts.Single(p => p.Title == "对照参考图检查界面差异");
            Assert.Equal("视觉还原", created.Category);
            Assert.Equal("保存后对照参考截图检查差异", created.Content);
            Assert.Equal(created.Id, ((LibraryPrompt)list.SelectedItem).Id);

            handler.Fail = true;
            Invoke("NewPrompt_Click");
            Control<TextBox>("PromptTitle").Text = "服务失败也要保存";
            Control<TextBox>("PromptBody").Text = "失败正文";
            Control<Button>("SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<TextBlock>("SaveNoticeText").Text.Contains("AI 整理失败"));
            Assert.Equal("失败正文", store.Read().Prompts.Single(p => p.Title == "服务失败也要保存").Content);
            Assert.Contains("分类未完成", Control<TextBlock>("PromptCategoryStatus").Text);
            handler.Fail = false;

            handler.CategoryName = "图像检查";
            store.Update(s => s.Ai.AutoSummarize = false);
            Invoke("NewPrompt_Click");
            Control<TextBox>("PromptTitle").Text = "保留人工标题";
            Control<TextBox>("PromptBody").Text = "检查参考图";
            Control<Button>("SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<TextBlock>("SaveNoticeText").Text.Contains("新分类待确认"));
            var suggested = store.Read().Prompts.Single(p => p.Title == "保留人工标题");
            Assert.Empty(suggested.Category);
            Assert.Equal("图像检查", suggested.SuggestedCategory);
            var suggestionButton = Control<Button>("SuggestedCategoryButton");
            Assert.Equal(Visibility.Visible, suggestionButton.Visibility);
            window.UpdateLayout();
            AssertInside(Control<FrameworkElement>("PromptDetail"), suggestionButton);
            AssertInside(Control<ScrollViewer>("PromptHeader"), suggestionButton);
            Assert.True(Control<TextBox>("PromptPreview").ActualHeight >= 68, "最小窗口正文必须保留两行及内边距。");
            suggestionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, Control<FrameworkElement>("SuggestedCategoryLayer").Visibility);
            Render(window, "prompt-categories-suggestion", 880, 580);
            AssertInside(Control<FrameworkElement>("SuggestedCategoryLayer"), Control<Button>("ApproveCategoryButton"));
            Control<TextBox>("SuggestedCategoryName").Text = "";
            Control<Button>("ApproveCategoryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<TextBlock>("SuggestedCategoryStatus").Text.Contains("具体任务名称"));
            Assert.Equal("图像检查", store.Read().Prompts.Single(p => p.Id == suggested.Id).SuggestedCategory);
            Control<TextBox>("SuggestedCategoryName").Text = "图像检查";
            Control<Button>("ApproveCategoryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => store.Read().Prompts.Single(p => p.Id == suggested.Id).Category == "图像检查");
            Assert.True(store.Read().Prompts.Single(p => p.Id == suggested.Id).CategoryManual);
            handler.CategoryName = "视觉还原";

            Invoke("ClassifyAll_Click");
            PumpUntil(() => Control<Button>("ApplyCategoryPlanButton").IsEnabled);
            Assert.Equal(Visibility.Visible, Control<FrameworkElement>("CategoryPlanLayer").Visibility);
            Assert.NotEmpty(Control<ListBox>("CategoryPlanList").Items);
            Render(window, "prompt-categories-plan", 880, 580);
            Control<Button>("ApplyCategoryPlanButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => Control<FrameworkElement>("CategoryPlanLayer").Visibility == Visibility.Collapsed);
            Assert.All(store.Read().Prompts.Where(p => p.Id != suggested.Id), p => Assert.Equal("视觉还原", p.Category));
            Assert.Equal("图像检查", store.Read().Prompts.Single(p => p.Id == suggested.Id).Category);
            ApplyTheme(System.Windows.Application.Current, "Dark");
            try { Render(window, "prompt-categories-dark", 880, 580); }
            finally { ApplyTheme(System.Windows.Application.Current, "Light"); }
            Assert.Equal(0, copies);
        }
        finally { window.CloseForTests(); }
        VerifyPromptTagLayoutAndHover(directory);
        VerifyPromptHoverPlacement(directory);
    }

    private static void VerifyPromptPinning(string directory)
    {
        var path = System.IO.Path.Combine(directory, "pinned-prompts", "library.json");
        var store = new LibraryStore(path);
        var popular = store.SavePrompt(new() { Title = "common popular", Content = "first", Tags = ["selected"] });
        var pinned = store.SavePrompt(new() { Title = "common pinned", Content = "second", Tags = ["selected"] });
        var other = store.SavePrompt(new() { Title = "other", Content = "third" });
        store.Update(s => s.Prompts.InsertRange(0, Enumerable.Range(0, 35).Select(i =>
            new LibraryPrompt { Title = $"extra {i}", Content = "extra" })));
        store.RememberCopiedPrompt(popular.Id);
        var syncedRevision = store.ExportSync().Items.Single(i => i.Id == $"p:{pinned.Id}").Version.Revision;
        var copies = 0;
        var window = CreateWindow(store);
        try
        {
            window.Show();
            var list = (ListBox)window.FindName("PromptList");
            var search = (System.Windows.Controls.TextBox)window.FindName("PromptSearch");
            Assert.Equal(popular.Id, FirstPrompt(list).Id);
            Assert.DoesNotContain(list.Items.Cast<LibraryPrompt>(), p => p.Id == other.Id);

            search.Text = "other";
            ClickPin(window, list, other.Id, "置顶提示词");
            search.Text = "common";
            ClickPin(window, list, pinned.Id, "置顶提示词");
            Assert.Equal([pinned.Id, popular.Id], list.Items.Cast<LibraryPrompt>().Select(p => p.Id));
            Assert.Equal([pinned.Id, popular.Id], LibraryStore.FilterPrompts(store.Read(), "", ["selected"]).Select(p => p.Id));
            search.Clear();
            Assert.Equal([other.Id, pinned.Id, popular.Id], list.Items.Cast<LibraryPrompt>().Take(3).Select(p => p.Id));
            search.Text = "common";
            window.Hide();
            window.Show();
            Assert.Equal(pinned.Id, FirstPrompt(list).Id);
            Assert.Equal(syncedRevision, store.ExportSync().Items.Single(i => i.Id == $"p:{pinned.Id}").Version.Revision);
        }
        finally { window.CloseForTests(); }

        window = CreateWindow(new LibraryStore(path));
        try
        {
            window.Show();
            var list = (ListBox)window.FindName("PromptList");
            var search = (System.Windows.Controls.TextBox)window.FindName("PromptSearch");
            search.Text = "common";
            Assert.Equal(pinned.Id, FirstPrompt(list).Id);
            ClickPin(window, list, pinned.Id, "取消置顶");
            Assert.Equal(popular.Id, FirstPrompt(list).Id);
            Assert.DoesNotContain(pinned.Id, new LibraryStore(path).Read().PinnedPromptIds);

            var peer = new LibraryStore(System.IO.Path.Combine(directory, "pin-peer", "library.json"));
            peer.MergeSync(store.ExportSync());
            peer.SetPromptPinned(pinned.Id, true);
            Assert.True(store.MergeSync(peer.ExportSync()));
            LibrarySyncNotifications.NotifyChanged();
            PumpUntil(() => FirstPrompt(list).Id == pinned.Id && FirstPrompt(list).IsPinned);
            Assert.Equal(0, copies);
        }
        finally { window.CloseForTests(); }

        LibraryWindow CreateWindow(LibraryStore source) => new(source, copy: _ => copies++)
            { Left = -10000, Top = -10000, ShowActivated = false };
        static LibraryPrompt FirstPrompt(ListBox list) => (LibraryPrompt)list.Items[0];
        static void ClickPin(LibraryWindow window, ListBox list, string id, string action)
        {
            var prompt = list.Items.Cast<LibraryPrompt>().Single(p => p.Id == id);
            list.ScrollIntoView(prompt);
            window.UpdateLayout();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(prompt);
            var button = Assert.Single(Visuals<Button>(row), b =>
                System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "PromptPin");
            Assert.StartsWith(action, System.Windows.Automation.AutomationProperties.GetName(button));
            list.RaiseEvent(new MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent, Source = button });
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => !(bool)Field(window, "_changingData")!);
            Assert.True(window.IsVisible);
        }
    }

    private static void VerifyPromptHoverPlacement(string directory)
    {
        var store = new LibraryStore(System.IO.Path.Combine(directory, "hover-placement", "library.json"));
        var body = string.Join("\n", Enumerable.Repeat("用于验证悬停预览定位的长正文。", 80));
        var state = new LibraryState
        {
            Prompts = Enumerable.Range(1, 12).Select(i => new LibraryPrompt { Title = $"提示词 {i:00}", Content = body }).ToList()
        };
        var window = new LibraryWindow(store, initialState: state)
        { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            window.Height = window.MinHeight;
            window.Show();
            var list = (ListBox)window.FindName("PromptList");
            var host = (Canvas)window.FindName("PromptHoverHost");
            var card = (Border)window.FindName("PromptHoverCard");
            var showHover = typeof(LibraryWindow).GetMethod("ShowPromptHover", BindingFlags.Instance | BindingFlags.NonPublic)!;

            (double RowTop, Rect CardBounds) OpenHover(int index)
            {
                var item = list.Items[index];
                list.ScrollIntoView(item);
                window.UpdateLayout();
                var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(item));
                showHover.Invoke(window, [row]);
                window.UpdateLayout();
                return (row.TranslatePoint(new System.Windows.Point(), host).Y,
                    card.TransformToAncestor(host).TransformBounds(new Rect(card.RenderSize)));
            }

            var bottom = OpenHover(list.Items.Count - 1);
            Assert.True(bottom.RowTop + bottom.CardBounds.Height > host.ActualHeight, "The bottom row must need an upward adjustment.");
            Assert.True(bottom.CardBounds.Top < bottom.RowTop, "The card must move above the bottom row's top edge.");
            Assert.InRange(host.ActualHeight - bottom.CardBounds.Bottom, 2, 6);

            window.Height = 760;
            var top = OpenHover(0);
            Assert.True(top.RowTop + top.CardBounds.Height < host.ActualHeight, "The top row must have room for the full card.");
            Assert.InRange(top.CardBounds.Top - top.RowTop, -1, 1);
        }
        finally { window.CloseForTests(); }
    }

    private static void VerifyPromptTagLayoutAndHover(string directory)
    {
        var store = new LibraryStore(System.IO.Path.Combine(directory, "tag-layout", "library.json"));
        var body = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"第 {i} 行：按指定步骤检查界面，在不同窗口宽度下记录实际结果。"));
        var tagNames = Enumerable.Range(1, 20).Select(i => $"界面验证 {i:00}").ToArray();
        store.SavePrompt(new() { Title = "验证搜索与标签", Content = "另一条提示词", Tags = [tagNames[10], .. tagNames.Skip(11)] });
        var expected = store.SavePrompt(new()
        {
            Title = "检查提示词列表布局",
            Description = "摘要仅用于列表快速扫读",
            Content = body,
            Tags = [.. tagNames.Take(11)]
        });
        var window = new LibraryWindow(store, copy: _ => throw new InvalidOperationException("悬停不能复制"))
        { Left = -10000, Top = -10000, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        T Control<T>(string name) => (T)window.FindName(name);
        void HoverEvent(UIElement target, RoutedEvent routedEvent) => target.RaiseEvent(
            new System.Windows.Input.MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = routedEvent });
        try
        {
            window.Show();
            var tags = Control<ListBox>("TagFilters");
            var list = Control<ListBox>("PromptList");
            var detail = Control<FrameworkElement>("PromptDetail");
            var tagPanel = Control<Border>("TagPanel");
            var tagToggle = Control<ToggleButton>("TagFilterToggle");
            var workspace = Control<Border>("PromptWorkspace");
            var bodyFrame = Control<Border>("PromptBodyFrame");
            var preview = Control<TextBox>("PromptPreview");
            Assert.Equal(880, window.ActualWidth);
            Assert.Equal(760, window.ActualHeight);
            Render(window, "prompt-detail-framed-default", 880, 760);
            var defaultWindowWidth = window.ActualWidth;
            var defaultWindowHeight = window.ActualHeight;
            var defaultWorkspaceHeight = workspace.ActualHeight;
            var defaultBodyHeight = preview.ActualHeight;
            Assert.True(defaultBodyHeight >= 200);
            tagToggle.IsChecked = true;
            window.UpdateLayout();
            Assert.Equal(defaultWindowWidth, window.ActualWidth);
            Assert.Equal(defaultWindowHeight, window.ActualHeight);
            Assert.Equal(defaultWorkspaceHeight, workspace.ActualHeight);
            Render(window, "prompt-tags-drawer-default", 880, 760);
            tagToggle.IsChecked = false;
            window.UpdateLayout();
            Assert.Equal(defaultWindowWidth, window.ActualWidth);
            Assert.Equal(defaultWindowHeight, window.ActualHeight);
            Assert.Equal(defaultWorkspaceHeight, workspace.ActualHeight);
            Assert.Equal(defaultBodyHeight, preview.ActualHeight);

            Render(window, "prompt-detail-framed-minimum", 880, 580);
            var listOrigin = list.TranslatePoint(new System.Windows.Point(), workspace);
            var listSize = list.RenderSize;
            Assert.True(detail.IsVisible);
            Assert.Equal(new Thickness(2), bodyFrame.BorderThickness);
            Assert.True(preview.ActualHeight >= 94);
            var bodyHeight = preview.ActualHeight;
            tagToggle.IsChecked = true;
            Render(window, "prompt-tags-drawer-minimum", 880, 580);
            Assert.True(tagPanel.IsVisible);
            Assert.False(detail.IsVisible);
            Assert.False(Control<Canvas>("PromptHoverHost").IsVisible);
            Assert.Equal(listOrigin, list.TranslatePoint(new System.Windows.Point(), workspace));
            Assert.Equal(listSize, list.RenderSize);
            Assert.True(tagPanel.TranslatePoint(new System.Windows.Point(), workspace).X >= listOrigin.X + list.ActualWidth);
            var tagScroll = Visuals<ScrollViewer>(tags).Single();
            Assert.Equal("细分标签 · 20", Control<TextBlock>("TagFilterLabel").Text);
            Assert.Equal(new LibraryWindow.TagChoice(tagNames[10], 2), tags.Items[0]);
            Assert.Contains(Visuals<TextBlock>(tags), text => text.Text == "2" && text.IsVisible);
            Assert.True(tagScroll.ViewportHeight >= 160);
            Assert.True(tagScroll.ScrollableHeight > 0);
            var lastTag = (ListBoxItem)tags.ItemContainerGenerator.ContainerFromIndex(tags.Items.Count - 1);
            tagScroll.ScrollToEnd();
            PumpUntil(() => tagScroll.VerticalOffset == tagScroll.ScrollableHeight);
            AssertInside(tags, lastTag);
            AssertInside(workspace, tagPanel);

            tags.SelectedItems.Add(tags.Items.Cast<LibraryWindow.TagChoice>().Single(t => t.Name == tagNames[19]));
            Assert.Equal("显示 1 / 2 条提示词", Control<TextBlock>("PromptCount").Text);
            var result = Assert.Single(list.Items.Cast<LibraryPrompt>());
            Control<TextBox>("TagSearch").Text = tagNames[10];
            Assert.Same(result, Assert.Single(list.Items.Cast<LibraryPrompt>()));
            Assert.Equal("细分标签 · 20（已选 1）", Control<TextBlock>("TagFilterLabel").Text);
            Assert.Equal("找到 1 / 20 个标签", Control<TextBlock>("TagMatchCount").Text);
            Control<Button>("CompleteTagFilters").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Assert.False(tagPanel.IsVisible);
            Assert.True(detail.IsVisible);
            Assert.False(Control<FrameworkElement>("TagFilterTools").IsVisible);
            Assert.Same(result, list.SelectedItem);
            Assert.Equal(result.Content, preview.Text);
            Assert.Equal(bodyHeight, preview.ActualHeight);
            Assert.Equal(listOrigin, list.TranslatePoint(new System.Windows.Point(), workspace));
            Assert.Equal(listSize, list.RenderSize);
            tagToggle.IsChecked = true;
            Control<Button>("ClearTagSelection").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("显示 2 / 2 条提示词", Control<TextBlock>("PromptCount").Text);
            Assert.Single(tags.Items.Cast<LibraryWindow.TagChoice>());
            Assert.Empty(tags.SelectedItems);
            Control<TextBox>("TagSearch").Clear();
            window.RaiseEvent(new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Assert.False(tagToggle.IsChecked == true);
            Assert.True(window.IsVisible);

            list.SelectedIndex = 1;
            var selected = list.SelectedItem;
            window.UpdateLayout();
            var prompt = list.Items.Cast<LibraryPrompt>().Single(p => p.Id == expected.Id);
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(prompt);
            var card = Control<Border>("PromptHoverCard");
            var scroll = Control<ScrollViewer>("PromptHoverScroll");
            typeof(LibraryWindow).GetMethod("ShowPromptHover", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [row]);
            Render(window, "prompt-hover-full-text-minimum", 880, 580);
            AssertInside(Control<FrameworkElement>("PromptHoverHost"), card);
            Assert.InRange(card.ActualWidth, 300, 440);
            Assert.InRange(card.ActualHeight, 200, 300);
            Assert.Equal(body, Control<TextBlock>("PromptHoverText").Text);
            Assert.Same(selected, list.SelectedItem);
            Assert.True(scroll.ScrollableHeight > 0);
            tagToggle.IsChecked = true;
            window.UpdateLayout();
            Assert.False(card.IsVisible);
            Assert.Null(card.DataContext);
            tagToggle.IsChecked = false;
            window.UpdateLayout();
            typeof(LibraryWindow).GetMethod("ShowPromptHover", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [row]);
            window.UpdateLayout();
            Assert.True(card.IsVisible);
            HoverEvent(row, UIElement.MouseLeaveEvent);
            HoverEvent(card, UIElement.MouseEnterEvent);
            scroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.MouseWheelEvent });
            PumpUntil(() => scroll.VerticalOffset > 0);
            scroll.ScrollToEnd();
            PumpUntil(() => scroll.VerticalOffset == scroll.ScrollableHeight);
            Assert.True(card.IsVisible);
            HoverEvent(card, UIElement.MouseLeaveEvent);
            PumpUntil(() => !card.IsVisible);
            Assert.Null(card.DataContext);
        }
        finally { window.CloseForTests(); }
    }
}
