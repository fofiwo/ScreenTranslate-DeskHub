using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Library;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using OverTranslate.Views.Controls;

namespace OverTranslate.Views.Library;

public partial class LibraryWindow : Window
{
    private static LibraryWindow? _current;
    private static bool _opening;
    private static int _openVersion;
    private static Task<(LibraryStore Store, LibraryState State)>? _openingStore;
    private readonly LibraryStore _store;
    private LibraryState _viewState;
    private Task _reloadTask = Task.CompletedTask;
    private int _reloadVersion;
    private bool _reloading;
    private Task _tabSaveTask = Task.CompletedTask;
    private int _tabSaveVersion;
    private bool _changingData;
    private Task _dataChangeTask = Task.CompletedTask;
    private Task _summaryWrites = Task.CompletedTask;
    private readonly LibraryHttp _http;
    private readonly Action<string> _copy;
    private readonly HashSet<string> _refreshing = [];
    private readonly HashSet<string> _summarizing = [];
    private readonly HashSet<string> _selectedTags = [];
    private IReadOnlyList<TagChoice> _tagChoices = [];
    private List<LibraryPrompt>? _promptMetadataSnapshot;
    private string? _tagCategory;
    private int _tagCategoryPromptCount;
    internal sealed record TagChoice(string Name, int Count)
    {
        public string Label => $"{Name} · {Count} 条提示词";
    }
    private bool _loading;
    private bool _ready;
    private bool _shutdown;
    private int _visiblePrompts = 30;
    private bool _appendPrompts;
    private readonly ObservableCollection<LibraryPrompt> _promptItems = [];
    private Dictionary<string, int> _promptOrder = [];
    private string _editorKind = "";
    private LibraryPrompt? _editingPrompt;
    private LibraryConnection? _editingConnection;
    private string _lastPlatform = "";
    private string _lastType = "chat";
    private string _lastEndpoint = "";
    private int _editorVersion;
    private List<string>? _editorIds;
    private CancellationTokenSource? _editorRequest;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly System.Windows.Threading.DispatcherTimer _copyFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _copyNoticeActive;
    private Button? _copySourceButton;
    private object? _copySourceContent;
    private CancellationTokenSource? _copyRequest;
    private string? _copyingPromptId;
    private int _promptCopyVersion;
    private Task _copyHistory = Task.CompletedTask;
    private int _pendingCopies;
    internal bool IsCopyPending => _pendingCopies > 0;
    private readonly System.Windows.Threading.DispatcherTimer _rankTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly System.Windows.Threading.DispatcherTimer _saveNoticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    // 提示关闭或被新任务替换后，旧请求不再更新它。
    private int _saveNoticeVersion;
    private bool _savingEditor;
    private Task _editorSaveTask = Task.CompletedTask;

    public LibraryWindow() : this(new LibraryStore(LibraryStore.DefaultPath)) { }

    internal LibraryWindow(LibraryStore store, LibraryHttp? http = null, Action<string>? copy = null, LibraryState? initialState = null)
    {
        _store = store;
        _viewState = initialState ?? store.Read();
        _http = http ?? new();
        _copy = copy ?? (text => LibraryClipboard.SetText(text, new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle()));
        InitializeComponent();
        _promptHoverOpenTimer.Tick += (_, _) => OpenPendingPromptHover();
        _promptHoverCloseTimer.Tick += (_, _) => ClosePromptHoverCard();
        _rankTimer.Tick += (_, _) => RankCopiedPrompts();
        _copyFeedbackTimer.Tick += (_, _) => ResetCopyFeedback();
        _saveNoticeTimer.Tick += (_, _) => DismissSaveNotice();
        LibrarySyncNotifications.Changed += SyncChanged;
        Activated += async (_, _) =>
        {
            RefreshShortcut();
            if (EditorLayer.Visibility == Visibility.Visible) return;
            try { await ReloadViewsAsync(); }
            catch (Exception ex) { if (!_shutdown) Notice(Error(ex), true); }
        };
        Deactivated += (_, _) => { Topmost = false; CancelPendingCopy(); ResetCopyFeedback(); HidePromptHover(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { CancelPendingCopy(); ResetCopyFeedback(); _rankTimer.Stop(); }
            else { _rankTimer.Start(); RankCopiedPrompts(); }
        };
        PromptList.ItemsSource = _promptItems;
        PlatformBox.ItemsSource = ModelPlatforms.Presets.Select(p => p.Name).ToList();
        TypeBox.ItemsSource = ModelPlatforms.Types;
        _ready = true;
        _loading = true;
        Tabs.SelectedIndex = Math.Clamp(_viewState.SelectedTab, 0, 1);
        _loading = false;
        RefreshViews();
        RefreshShortcut();
    }

    public static void Open() => Open(quickAccess: false);

    private static async void Open(bool quickAccess)
    {
        try
        {
            await OpenAsync(quickAccess, () => new LibraryStore(LibraryStore.DefaultPath));
        }
        catch (Exception ex) { AppMessageWindow.ShowMessage(Error(ex), "资料库暂时无法打开", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    internal static async Task PrepareForShortcutAsync(Func<LibraryStore> createStore)
    {
        if (_current is not null || _opening) return;
        var version = _openVersion;
        var pending = _openingStore ??= Task.Run(() => { var store = createStore(); return (Store: store, State: store.Read()); });
        try
        {
            var loaded = await pending;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (version != _openVersion || _opening || _current is not null
                || ShortcutUiWarmup.ShouldSkip) return;
            var window = new LibraryWindow(loaded.Store, initialState: loaded.State);
            try { ShortcutUiWarmup.PrepareLayout(window); _current = window; }
            catch { window._shutdown = true; window.Close(); throw; }
        }
        finally { if (ReferenceEquals(_openingStore, pending)) _openingStore = null; }
    }

    internal static async Task OpenAsync(bool quickAccess, Func<LibraryStore> createStore)
    {
        var version = ++_openVersion;
        _opening = true;
        try
        {
            if (_current is null)
            {
                _openingStore ??= Task.Run(() => { var store = createStore(); return (Store: store, State: store.Read()); });
                var loaded = await _openingStore;
                if (version != _openVersion) return;
                _current ??= new LibraryWindow(loaded.Store, initialState: loaded.State);
            }
            if (version != _openVersion) return;
            _current.SetQuickAccess(quickAccess);
            _current.RefreshShortcut();
            if (!_current.IsVisible) _current.Show();
            if (_current.WindowState == WindowState.Minimized) _current.WindowState = WindowState.Normal;
            if (_current.Topmost) AlwaysOnTop.Reassert(_current);
            KeyboardForeground.Activate(_current);
        }
        catch when (version != _openVersion) { }
        finally
        {
            if (_openingStore?.IsCompleted == true) _openingStore = null;
            if (version == _openVersion) _opening = false;
        }
    }

    public static void Toggle()
    {
        if (_current is { IsVisible: true, WindowState: not WindowState.Minimized }) _current.ToggleVisibility();
        else if (_opening) { ++_openVersion; _opening = false; }
        else Open(quickAccess: true);
    }

    internal void ToggleVisibility()
    {
        // 后台仍可见的窗口应先唤到前台，只有已在前台时才收起。
        if (IsVisible && WindowState != WindowState.Minimized && IsActive) { Hide(); }
        else
        {
            SetQuickAccess(true);
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (Topmost) AlwaysOnTop.Reassert(this);
            KeyboardForeground.Activate(this);
        }
    }

    private void SetQuickAccess(bool quickAccess)
    {
        Topmost = quickAccess;
        ManagementHeader.Visibility = quickAccess ? Visibility.Collapsed : Visibility.Visible;
        ManagementChrome.Visibility = quickAccess ? Visibility.Collapsed : Visibility.Visible;
        QuickWindowControls.Visibility = quickAccess ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Shell.WindowChrome.GetWindowChrome(this).CaptionHeight = quickAccess ? 0 : 40;
    }

    private void QuickClose_Click(object sender, RoutedEventArgs e) => Close();

    private void QuickDrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    public static void Shutdown()
    {
        ++_openVersion; _opening = false;
        if (_current is null) return;
        _current._shutdown = true;
        _current.Close();
        _current = null;
    }

    internal void CloseForTests() { _shutdown = true; Close(); }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_savingEditor && !_shutdown) { e.Cancel = true; return; }
        CancelPendingCopy();
        _rankTimer.Stop();
        ResetCopyFeedback();
        if (!_shutdown) { e.Cancel = true; Hide(); return; }
        DismissSaveNotice();
        LibrarySyncNotifications.Changed -= SyncChanged;
        // 只等待不依赖界面线程的写盘任务，避免退出中断已提交的保存。
        try { _editorSaveTask.GetAwaiter().GetResult(); }
        catch { /* 保存调用方处理错误，退出时不再次抛出。 */ }
        // 保存任务不依赖界面线程；正常退出前写完已成功复制的记录。
        try { _copyHistory.GetAwaiter().GetResult(); }
        catch { /* 复制调用方负责提示保存失败，退出时不再抛出。 */ }
        try { Task.WhenAll(_tabSaveTask, _dataChangeTask, _summaryWrites).GetAwaiter().GetResult(); }
        catch { /* 后台写入的调用方负责显示错误。 */ }
        _lifetime.Cancel(); _editorRequest?.Cancel(); _http.Dispose(); _lifetime.Dispose();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (EditorLayer.Visibility == Visibility.Visible && e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        { SaveEditor_Click(sender, e); e.Handled = true; return; }
        if (e.Key != Key.Escape) return;
        for (var source = e.OriginalSource as DependencyObject; source is not null;
             source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
        {
            if (source is ComboBox { IsDropDownOpen: true }
                || source is ComboBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true })
                return;
        }
        if (SuggestedCategoryLayer.Visibility == Visibility.Visible)
        { CloseSuggestedCategory_Click(sender, e); e.Handled = true; return; }
        if (CategoryPlanLayer.Visibility == Visibility.Visible)
        { CategoryPlanClose_Click(sender, e); e.Handled = true; return; }
        if (EditorLayer.Visibility == Visibility.Visible) CancelEditor_Click(sender, e);
        else if (TagFilterToggle.IsVisible && TagFilterToggle.IsChecked == true) CloseTagFilters();
        else if (PromptHoverCard.IsVisible) HidePromptHover();
        else Hide();
        e.Handled = true;
    }

    private static string Error(Exception ex) => ex is InvalidOperationException or InvalidDataException
        ? ex.Message : ex is OperationCanceledException ? "操作已取消或超时，原有资料已保留。" : "操作失败，请检查目录权限、资料格式或网络。原有资料未覆盖。";

    private void Notice(string text, bool error = false)
    {
        ResetCopyFeedback();
        Status.Text = text;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "AppError" : "AppTextSecondary");
        if (EditorLayer.Visibility == Visibility.Visible)
        {
            EditorStatus.Text = text;
            EditorStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "AppError" : "AppTextSecondary");
        }
    }
    private void CancelPendingCopy() => _copyRequest?.Cancel();

    private async Task<bool?> Copy(string value, string label, FrameworkElement? anchor = null)
    {
        CancelPendingCopy();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _copyRequest = request;
        try
        {
            if (string.IsNullOrEmpty(value)) { ShowCopyFeedback($"没有可复制的{label}。", false, anchor); return false; }
            ResetCopyFeedback();
            Status.Text = "正在复制…";
            _copyNoticeActive = true;
            try
            {
                await LibraryClipboard.WriteAsync(value, _copy, request.Token);
                if (request.IsCancellationRequested) return null;
                ShowCopyFeedback($"已复制{label}。", true, anchor);
                return true;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception) { ShowCopyFeedback($"复制{label}失败，请重试。", false, anchor); return false; }
        }
        finally { if (ReferenceEquals(_copyRequest, request)) _copyRequest = null; }
    }

    private Task<T> SaveCopyHistory<T>(Func<T> save)
    {
        var previous = _copyHistory;
        var next = Task.Run(async () => { try { await previous; } catch { /* 每次保存由对应调用方报告失败。 */ } return save(); });
        _copyHistory = next;
        return next;
    }

    private void RankCopiedPrompts()
    {
        if (_savingEditor || IsCopyPending || System.Windows.Input.Mouse.LeftButton == MouseButtonState.Pressed) return;
        _rankTimer.Stop();
        var ordered = _promptItems.OrderByDescending(p => p.IsPinned)
            .ThenByDescending(p => p.CopyCount)
            .ThenBy(p => _promptOrder.GetValueOrDefault(p.Id, int.MaxValue)).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var index = _promptItems.IndexOf(ordered[i]);
            if (index != i) _promptItems.Move(index, i);
        }
    }

    private void ResetCopyFeedback()
    {
        _copyFeedbackTimer.Stop();
        if (CopyToast is null) return;
        CopyToast.IsOpen = false;
        if (_copySourceButton is not null)
        {
            _copySourceButton.DataContextChanged -= CopySource_ContextChanged;
            _copySourceButton.Content = _copySourceContent;
            _copySourceButton = null;
            _copySourceContent = null;
        }
        PromptCopyButton.Content = "复制全文";
        PromptCopyFeedback.Text = "单击复制 · ↑↓ 查看详情 · Enter 复制";
        PromptCopyFeedback.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
        if (_copyNoticeActive)
        {
            Status.Text = Tabs.SelectedIndex == 0 ? "单击复制；↑↓ 查看详情，按钮或 Enter 复制。" : "选择连接查看详情，模型列表下拉选择即复制。";
            Status.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
            _copyNoticeActive = false;
        }
    }

    private void CopySource_ContextChanged(object sender, DependencyPropertyChangedEventArgs e) => ResetCopyFeedback();

    private void ShowCopyFeedback(string message, bool success, FrameworkElement? anchor)
    {
        _copyFeedbackTimer.Stop();
        Notice(message, !success);
        CopyToast.IsOpen = false;
        CopyToastText.Text = success ? "已复制" : "复制失败，请重试";
        CopyToastText.SetResourceReference(TextBlock.ForegroundProperty, success ? "AppAccent" : "AppError");
        CopyToastBorder.SetResourceReference(Border.BorderBrushProperty, success ? "AppAccent" : "AppError");
        CopyToast.PlacementTarget = anchor ?? (Tabs.SelectedIndex == 0 ? PromptCopyButton : ModelCatalog);
        CopyToast.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        if (IsVisible) CopyToast.IsOpen = true;
        _copyNoticeActive = true;
        _copyFeedbackTimer.Start();
    }

    private async void Tabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading || !ReferenceEquals(e.Source, Tabs)) return;
        CancelPendingCopy();
        ResetCopyFeedback();
        var selected = Tabs.SelectedIndex;
        _viewState.SelectedTab = selected;
        var version = ++_tabSaveVersion;
        var previous = _tabSaveTask;
        var save = Task.Run(async () =>
        {
            try { await previous; } catch { /* 上次失败由原调用方报告，仍允许后续重试。 */ }
            if (version == Volatile.Read(ref _tabSaveVersion)) _store.Update(s => s.SelectedTab = selected);
        });
        _tabSaveTask = save;
        try
        {
            await save;
        }
        catch (Exception ex) { if (!_shutdown) Notice(Error(ex), true); }
    }

    internal Task ReloadViewsAsync()
    {
        ++_reloadVersion;
        if (!_reloading) _reloadTask = ReloadLoopAsync();
        return _reloadTask;
    }

    private async Task ReloadLoopAsync()
    {
        _reloading = true;
        try
        {
            while (!_shutdown)
            {
                var version = _reloadVersion;
                var previous = _viewState;
                var pendingCopies = _copyHistory;
                var result = await Task.Run(async () =>
                {
                    try { await pendingCopies; } catch { /* 复制历史保存失败由原调用方报告。 */ }
                    var state = _store.Read();
                    return (State: state, Changed: !SameVisibleRows(state, previous));
                });
                if (_shutdown) return;
                if (version != _reloadVersion) continue;
                if (result.Changed) { _viewState = result.State; RefreshViews(); }
                return;
            }
        }
        finally { _reloading = false; }
    }

    // 只比较列表与详情消费的字段；不为检测变化再次序列化整份正文及同步元数据。
    private static bool SameVisibleRows(LibraryState a, LibraryState b) =>
        a.Prompts.Count == b.Prompts.Count && a.Connections.Count == b.Connections.Count
        && a.PinnedPromptIds.SetEquals(b.PinnedPromptIds)
        && a.Prompts.Zip(b.Prompts).All(p => p.First.Id == p.Second.Id && p.First.Title == p.Second.Title
            && p.First.Description == p.Second.Description && p.First.Content == p.Second.Content
            && p.First.CopyCount == p.Second.CopyCount && p.First.CreatedAt == p.Second.CreatedAt
            && p.First.UpdatedAt == p.Second.UpdatedAt && p.First.Tags.SequenceEqual(p.Second.Tags)
            && p.First.Category == p.Second.Category && p.First.CategoryDescription == p.Second.CategoryDescription
            && p.First.CategoryManual == p.Second.CategoryManual && p.First.SuggestedCategory == p.Second.SuggestedCategory
            && p.First.SuggestedCategoryDescription == p.Second.SuggestedCategoryDescription && p.First.CategoryNote == p.Second.CategoryNote)
        && a.Connections.Zip(b.Connections).All(p => p.First.Id == p.Second.Id && p.First.Platform == p.Second.Platform
            && p.First.ModelType == p.Second.ModelType && p.First.Endpoint == p.Second.Endpoint
            && p.First.AllowInsecureEndpoint == p.Second.AllowInsecureEndpoint && p.First.ApiKeyProtected == p.Second.ApiKeyProtected
            && p.First.Model == p.Second.Model && p.First.LastCopiedModelId == p.Second.LastCopiedModelId
            && p.First.RemainingBalance == p.Second.RemainingBalance && p.First.Note == p.Second.Note
            && p.First.ModelIds.SequenceEqual(p.Second.ModelIds) && p.First.ModelsUpdatedAt == p.Second.ModelsUpdatedAt
            && p.First.Revision == p.Second.Revision && p.First.CreatedAt == p.Second.CreatedAt && p.First.UpdatedAt == p.Second.UpdatedAt);

    private async Task<bool> ChangeDataAsync(Action change)
    {
        if (_changingData || _shutdown) return false;
        _changingData = true;
        Notice("正在保存资料…");
        var persisted = false;
        try
        {
            _dataChangeTask = Task.Run(change);
            await _dataChangeTask;
            persisted = true;
            await ReloadViewsAsync();
            return !_shutdown;
        }
        catch (Exception ex)
        {
            if (!_shutdown) Notice(persisted ? "资料已保存，但列表刷新失败，请重新打开资料库查看。" : Error(ex), true);
            return false;
        }
        finally { _changingData = false; }
    }

    private void RefreshViews()
    {
        RefreshPromptViews();
        RefreshModelViews();
    }

    private void RefreshPromptViews()
    {
        if (!_ready) return;
        _loading = true;
        try
        {
            // 搜索、筛选和追加列表只使用界面快照，写入完成及同步通知才重新读盘。
            var state = _viewState;
            RefreshCategoryFilter();
            var promptId = (PromptList.SelectedItem as LibraryPrompt)?.Id;
            RefreshPromptMetadata();
            RefreshTagSelectionLabel();
            var filtered = LibraryStore.FilterPrompts(state, PromptSearch.Text, _selectedTags, _activeCategory).ToList();
            if (!_appendPrompts) { HidePromptHover(); _promptItems.Clear(); }
            var known = _promptItems.Select(p => p.Id).ToHashSet();
            foreach (var p in filtered.Take(_visiblePrompts))
            {
                if (!known.Add(p.Id)) continue;
                p.IsPinned = state.PinnedPromptIds.Contains(p.Id);
                _promptItems.Add(p);
            }
            PromptList.SelectedItem = _promptItems.FirstOrDefault(p => p.Id == promptId) ?? _promptItems.FirstOrDefault();
            PromptCount.Text = $"显示 {filtered.Count} / {_tagCategoryPromptCount} 条提示词";
            SearchAllPrompts.Visibility = filtered.Count == 0 && _activeCategory is not null ? Visibility.Visible : Visibility.Collapsed;
            PromptEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PromptEmpty.Text = state.Prompts.Count == 0 ? "还没有提示词，点击右上角新建。" : "没有匹配的提示词，请调整搜索或标签。";
        }
        finally { _loading = false; _appendPrompts = false; RefreshCategoryDetail(); }
    }

    private void RefreshPromptMetadata()
    {
        var prompts = _viewState.Prompts;
        if (ReferenceEquals(prompts, _promptMetadataSnapshot) && _activeCategory == _tagCategory) return;
        if (!ReferenceEquals(prompts, _promptMetadataSnapshot))
        {
            _promptOrder = new(prompts.Count);
            for (var index = 0; index < prompts.Count; index++) _promptOrder.TryAdd(prompts[index].Id, index);
        }
        var categoryPrompts = _activeCategory is null ? prompts : prompts.Where(p => p.Category == _activeCategory).ToList();
        _tagChoices = categoryPrompts.SelectMany(p => p.Tags.Distinct()).GroupBy(tag => tag)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.CurrentCulture)
            .Select(group => new TagChoice(group.Key, group.Count())).ToList();
        _selectedTags.IntersectWith(_tagChoices.Select(tag => tag.Name));
        RefreshVisibleTagChoices();
        _promptMetadataSnapshot = prompts;
        _tagCategory = _activeCategory;
        _tagCategoryPromptCount = categoryPrompts.Count;
    }

    private void RefreshTagSelectionLabel()
    {
        TagFilterLabel.Text = _selectedTags.Count == 0
            ? $"细分标签 · {_tagChoices.Count}"
            : $"细分标签 · {_tagChoices.Count}（已选 {_selectedTags.Count}）";
        ClearTagSelection.IsEnabled = _selectedTags.Count > 0;
    }

    private void RefreshVisibleTagChoices()
    {
        var search = TagSearch.Text.Trim();
        var visible = _tagChoices.Where(t => t.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        if (TagFilters.ItemsSource is not IEnumerable<TagChoice> previous || !previous.SequenceEqual(visible))
            TagFilters.ItemsSource = visible;
        foreach (var tag in TagFilters.SelectedItems.Cast<TagChoice>().Where(t => !_selectedTags.Contains(t.Name)).ToArray())
            TagFilters.SelectedItems.Remove(tag);
        foreach (TagChoice tag in TagFilters.Items)
            if (_selectedTags.Contains(tag.Name) && !TagFilters.SelectedItems.Contains(tag)) TagFilters.SelectedItems.Add(tag);

        TagEmpty.Text = _tagChoices.Count == 0 ? "当前分类暂无细分标签" : "没有匹配的标签";
        TagEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TagMatchCount.Text = search.Length == 0
            ? $"{_tagChoices.Count} 个标签 · 匹配任一已选项"
            : $"找到 {visible.Count} / {_tagChoices.Count} 个标签";
    }

    private void RefreshModelViews()
    {
        if (!_ready) return;
        var state = _viewState;
        var connectionId = (ModelList.SelectedItem as LibraryConnection)?.Id;
        var query = ModelSearch.Text.Trim();
        var connections = state.Connections.Where(c => string.Join(' ', c.Platform, c.Endpoint, c.Model, c.ModelIdToCopy, c.Note)
            .Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        ModelList.ItemsSource = connections;
        ModelList.SelectedItem = connections.FirstOrDefault(c => c.Id == connectionId) ?? connections.FirstOrDefault();
        ModelEmpty.Visibility = connections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelEmpty.Text = state.Connections.Count == 0 ? "还没有连接资料，点击右上角新增。" : "没有匹配的连接，请调整搜索。";
        ModelCount.Text = $"{connections.Count} / {state.Connections.Count} 条连接资料";
    }

    private void PromptSearch_Changed(object sender, TextChangedEventArgs e) { _visiblePrompts = 30; RefreshPromptViews(); }
    private void ModelSearch_Changed(object sender, TextChangedEventArgs e) => RefreshModelViews();
    private void TagSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _loading) return;
        _loading = true;
        try { RefreshVisibleTagChoices(); }
        finally { _loading = false; }
    }
    private void TagFilters_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loading) return;
        foreach (TagChoice tag in e.RemovedItems) _selectedTags.Remove(tag.Name);
        foreach (TagChoice tag in e.AddedItems) _selectedTags.Add(tag.Name);
        _visiblePrompts = 30; RefreshPromptViews();
    }
    private void ClearTags_Click(object sender, RoutedEventArgs e)
    {
        _selectedTags.Clear();
        _loading = true;
        try { TagFilters.UnselectAll(); }
        finally { _loading = false; }
        _visiblePrompts = 30;
        RefreshPromptViews();
    }
    private void CompleteTagFilters_Click(object sender, RoutedEventArgs e) => CloseTagFilters();
    private void CloseTagFilters()
    {
        TagFilterToggle.IsChecked = false;
        TagFilterToggle.Focus();
    }
    private void Prompts_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) HidePromptHover();
        if (!_ready || _loading || e.VerticalChange <= 0
            || e.ExtentHeight - e.VerticalOffset - e.ViewportHeight > Math.Max(1, e.ViewportHeight / 2)) return;
        if (PromptList.Items.Count < _visiblePrompts) return;
        _visiblePrompts += 30; _appendPrompts = true; RefreshPromptViews();
    }

    private void CopyPrompt_Click(object sender, RoutedEventArgs e)
    { if (((Button)sender).Tag is LibraryPrompt p) CopyPrompt(p, (Button)sender); }

    private async void PinPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not LibraryPrompt prompt) return;
        var pinned = !prompt.IsPinned;
        if (!await ChangeDataAsync(() => _store.SetPromptPinned(prompt.Id, pinned))) return;
        Notice(pinned ? "提示词已置顶。" : "提示词已取消置顶。");
        if (pinned && IsVisible && Tabs.SelectedIndex == 0
            && _promptItems.FirstOrDefault(p => p.Id == prompt.Id) is { } current)
            PromptList.ScrollIntoView(current);
    }

    private void PromptList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        for (var source = e.OriginalSource as DependencyObject; source is not null && source != PromptList;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar) return;
            if (source is ListBoxItem { DataContext: LibraryPrompt item } row)
            {
                CopyPrompt(item, row);
                e.Handled = true;
                return;
            }
        }
    }

    private async void CopyPrompt(LibraryPrompt item, FrameworkElement anchor)
    {
        HidePromptHover();
        if (_copyingPromptId == item.Id) return;
        PromptList.SelectedItem = item;
        var version = ++_promptCopyVersion;
        _copyingPromptId = item.Id;
        _pendingCopies++;
        try
        {
            var copied = await Copy(item.Content, $"提示词《{item.Title}》", anchor);
            if (copied is null) return;
            if (version == _promptCopyVersion) _copyingPromptId = null;
            if (anchor is Button source && !ReferenceEquals(source, PromptCopyButton))
            {
                _copySourceButton = source;
                _copySourceContent = source.Content;
                source.DataContextChanged += CopySource_ContextChanged;
                source.Content = copied.Value ? "已复制" : "重试";
            }
            PromptCopyButton.Content = copied.Value ? "已复制" : "重试复制";
            PromptCopyFeedback.Text = copied.Value ? $"已复制《{item.Title}》" : $"《{item.Title}》复制失败，请重试";
            PromptCopyFeedback.SetResourceReference(TextBlock.ForegroundProperty, copied.Value ? "AppAccent" : "AppError");
            if (copied.Value)
            {
                try
                {
                    var history = SaveCopyHistory(() => _store.RememberCopiedPrompt(item.Id));
                    Hide();
                    var count = await history;
                    ++_reloadVersion;
                    item.CopyCount = Math.Max(item.CopyCount, count);
                    // 搜索或筛选可能已替换列表对象，按 ID 更新当前快照。
                    foreach (var current in _promptItems.Where(p => p.Id == item.Id))
                        current.CopyCount = Math.Max(current.CopyCount, count);
                    if (IsVisible && !_shutdown) { _rankTimer.Stop(); _rankTimer.Start(); }
                }
                catch (Exception)
                {
                    if (!_shutdown && version == _promptCopyVersion && (PromptList.SelectedItem as LibraryPrompt)?.Id == item.Id)
                        Notice("提示词已复制，但未能保存复制次数，请检查资料文件后重试。", true);
                }
            }
        }
        finally { if (version == _promptCopyVersion) _copyingPromptId = null; _pendingCopies--; }
    }

    private void PromptDetail_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PromptHeader is null || PromptActions is null || PromptBodyHeading is null || PromptBodyFrame is null) return;
        // 元数据使用有界视口，让正文高度不随提示词标题、摘要或标签数变化。
        const double metadataViewport = 148;
        const double minBodyViewport = 96;
        var frame = PromptBodyFrame.BorderThickness;
        var spacing = PromptHeader.Margin;
        var reservedHeight = PromptActions.DesiredSize.Height + PromptBodyHeading.ActualHeight
            + frame.Top + frame.Bottom + spacing.Top + spacing.Bottom + minBodyViewport;
        PromptHeader.Height = Math.Clamp(((Grid)PromptHeader.Parent).ActualHeight - reservedHeight, 0, metadataViewport);
    }

    private void PromptList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, PromptList)) return;
        CancelPendingCopy();
        ResetCopyFeedback();
        PromptHeader?.ScrollToHome();
        PromptPreview?.ScrollToHome();
        RefreshCategoryDetail();
    }

    private void ModelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    { if (ReferenceEquals(e.Source, ModelList)) { CancelPendingCopy(); ResetCopyFeedback(); ModelDetailScroll?.ScrollToHome(); } }

    private void PromptList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem or ListBox
            && PromptList.SelectedItem is LibraryPrompt item)
        { CopyPrompt(item, PromptCopyButton); e.Handled = true; }
    }

    private void BeginEditor(string kind, string title)
    {
        if (_savingEditor) return;
        DismissSaveNotice();
        CancelPendingCopy(); ResetCopyFeedback();
        _editorVersion++; _editorRequest?.Cancel(); _editorIds = null;
        EditorFetchButton.IsEnabled = true;
        _editorKind = kind; EditorTitle.Text = title; EditorStatus.Text = "";
        EditorStatus.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
        EditorScroll.ScrollToTop();
        PromptEditor.Visibility = kind == "prompt" ? Visibility.Visible : Visibility.Collapsed;
        ModelEditor.Visibility = kind == "model" ? Visibility.Visible : Visibility.Collapsed;
        EditorLayer.Visibility = Visibility.Visible;
    }

    private void CloseEditor()
    {
        _editorVersion++; _editorRequest?.Cancel(); _editorIds = null;
        _editorKind = ""; _editingPrompt = null; _editingConnection = null;
        ModelKey.Clear(); EditorLayer.Visibility = Visibility.Collapsed;
    }
    private async void CancelEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_savingEditor) return;
        CloseEditor();
        try { await ReloadViewsAsync(); if (!_shutdown) Notice("已取消编辑，原有资料未更改。"); }
        catch (Exception ex) { if (!_shutdown) Notice(Error(ex), true); }
    }
    private void NewPrompt_Click(object sender, RoutedEventArgs e) => BeginPromptEditor(new(), false);
    private bool _editingPromptWasSaved, _editingConnectionWasSaved;
    private void EditPrompt_Click(object sender, RoutedEventArgs e) { if (((Button)sender).Tag is LibraryPrompt p) EditPrompt(p); }
    private void EditPrompt(LibraryPrompt item) => BeginPromptEditor(item, true);
    private void BeginPromptEditor(LibraryPrompt item, bool saved)
    {
        _editingPromptWasSaved = saved;
        BeginEditor("prompt", _editingPromptWasSaved ? "编辑提示词" : "新建提示词");
        _editingPrompt = item;
        PromptTitle.Text = item.Title; PromptDescription.Text = item.Description;
        PromptBody.Text = item.Content; PromptTags.Text = string.Join("，", item.Tags); PromptBody.Focus();
    }
    private void PromptBody_Changed(object sender, TextChangedEventArgs e) { if (CharacterCount is not null) CharacterCount.Text = $"{PromptBody.Text.Length:N0} 字符"; }
    private async void DeletePrompt_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not LibraryPrompt p || AppMessageWindow.ShowMessage(this, "删除这条提示词？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (await ChangeDataAsync(() => _store.Update(s => s.RemovePrompt(p.Id)))) Notice("提示词已删除。");
    }

    private async void Summarize_Click(object sender, RoutedEventArgs e)
    { if (((Button)sender).Tag is LibraryPrompt p) await Summarize(p); }
    private Task Summarize(LibraryPrompt item, bool afterSave = false)
        => ClassifyPromptAsync(item, afterSave);

    public static void OpenAiSettings()
        => OverTranslate.Views.Shell.ShellWindow.ShowOrActivate(OverTranslate.Views.Shell.ShellPage.Settings).ShowAiSettings();

    private void NewModel_Click(object sender, RoutedEventArgs e) => BeginModelEditor(new(), false);
    private void EditModel_Click(object sender, RoutedEventArgs e) { if (((Button)sender).Tag is LibraryConnection c) EditModel(c); }
    private void EditModel(LibraryConnection item) => BeginModelEditor(item, true);
    private void BeginModelEditor(LibraryConnection item, bool saved)
    {
        _editingConnectionWasSaved = saved;
        BeginEditor("model", _editingConnectionWasSaved ? "编辑连接资料" : "新增连接资料");
        _editingConnection = item;
        _loading = true;
        try
        {
            PlatformBox.Text = item.Platform; TypeBox.SelectedValue = item.ModelType;
            EndpointBox.Text = item.Endpoint; ModelBox.Text = item.Model; ModelKey.Clear();
            ModelInsecure.IsChecked = item.AllowInsecureEndpoint;
            BalanceBox.Text = item.RemainingBalance; NoteBox.Text = item.Note;
            EditorModelIds.ItemsSource = item.ModelIds; EditorModelIds.SelectedIndex = -1;
            _lastPlatform = item.Platform; _lastType = item.ModelType; _lastEndpoint = item.Endpoint;
            KeyHint.Text = item.ApiKeyProtected.Length > 0 ? "API Key（已加密保存，留空保留同源地址原值）" : "API Key（本地接口可留空）";
            UpdateModelPlatformHint(item.Platform, item.ModelType);
        }
        finally { _loading = false; }
        PlatformBox.Focus();
    }

    private void Platform_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !_loading && PlatformBox.SelectedItem is string platform) ChangePlatform(platform, TypeBox.SelectedValue as string ?? "chat");
    }
    private void Platform_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    { if (_ready && !_loading) ChangePlatform(PlatformBox.Text, TypeBox.SelectedValue as string ?? "chat"); }
    private void Type_Changed(object sender, SelectionChangedEventArgs e)
    { if (_ready && !_loading) ChangePlatform(PlatformBox.Text, TypeBox.SelectedValue as string ?? "chat"); }

    private void ChangePlatform(string platform, string type)
    {
        if (_editorKind != "model") return;
        platform = platform.Trim();
        var platformChanged = !string.Equals(platform, _lastPlatform.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!platformChanged && type == _lastType) return;
        var current = EndpointBox.Text.Trim();
        var oldPreset = ModelPlatforms.Endpoint(_lastPlatform, _lastType, current);
        var usesDefault = current.Length == 0 || current.TrimEnd('/') == oldPreset.TrimEnd('/');
        var applyDefault = usesDefault || (platformChanged && ModelPlatforms.Find(platform) is not null);
        _loading = true;
        try
        {
            if (applyDefault) EndpointBox.Text = ModelPlatforms.Endpoint(platform, type, platformChanged ? "" : current);
            if (!ModelPlatforms.SameOrigin(_lastEndpoint, EndpointBox.Text)) { ModelKey.Clear(); ModelInsecure.IsChecked = false; }
            ModelBox.Text = "";
            _lastPlatform = platform; _lastType = type; _lastEndpoint = EndpointBox.Text;
            UpdateModelPlatformHint(platform, type);
            InvalidateEditorModels();
        }
        finally { _loading = false; }
    }
    private void UpdateModelPlatformHint(string platform, string type)
    {
        PlatformHint.Text = ModelPlatforms.Hint(platform, type);
        ModelDefaultEndpointButton.IsEnabled = ModelPlatforms.Endpoint(platform, type).Length > 0;
    }

    private void ModelDefaultEndpoint_Click(object sender, RoutedEventArgs e)
    {
        ChangePlatform(PlatformBox.Text, TypeBox.SelectedValue as string ?? "chat");
        var endpoint = ModelPlatforms.Endpoint(_lastPlatform, _lastType);
        if (endpoint.Length > 0) EndpointBox.Text = endpoint;
    }

    private void Endpoint_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _loading || _editorKind != "model") return;
        if (!ModelPlatforms.SameOrigin(_lastEndpoint, EndpointBox.Text)) { ModelKey.Clear(); ModelInsecure.IsChecked = false; }
        _lastEndpoint = EndpointBox.Text;
        InvalidateEditorModels();
    }
    private void InvalidateEditorModels()
    {
        _editorVersion++; _editorRequest?.Cancel(); _editorIds = null;
        EditorModelIds.ItemsSource = null; EditorFetchButton.IsEnabled = true;
        EditorStatus.Text = "";
    }

    private void ModelKey_Changed(object sender, RoutedEventArgs e)
    { if (_ready && !_loading && _editorKind == "model") InvalidateEditorModels(); }

    private void ModelInsecure_Changed(object sender, RoutedEventArgs e)
    { if (_ready && !_loading && _editorKind == "model") InvalidateEditorModels(); }

    private LibraryConnection ModelDraft() => new()
    {
        Id = _editingConnection!.Id, CreatedAt = _editingConnection.CreatedAt,
        Platform = PlatformBox.Text.Trim(), ModelType = TypeBox.SelectedValue as string ?? "chat", Endpoint = EndpointBox.Text.Trim(),
        Model = ModelBox.Text.Trim(), RemainingBalance = BalanceBox.Text.Trim(), Note = NoteBox.Text,
        AllowInsecureEndpoint = ModelInsecure.IsChecked == true,
        ApiKeyProtected = ModelPlatforms.SameOrigin(_editingConnection.Endpoint, EndpointBox.Text) ? _editingConnection.ApiKeyProtected : ""
    };

    private async void EditorFetch_Click(object sender, RoutedEventArgs e)
    {
        ChangePlatform(PlatformBox.Text, TypeBox.SelectedValue as string ?? "chat");
        var version = ++_editorVersion;
        _editorRequest?.Cancel(); _editorRequest?.Dispose();
        _editorRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        EditorFetchButton.IsEnabled = false; EditorStatus.Text = "正在获取模型目录…";
        EditorStatus.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
        try
        {
            var draft = ModelDraft();
            if (ModelKey.Password.Length > 0) draft.ApiKeyProtected = LocalSecretStore.Protect(ModelKey.Password);
            var ids = await _http.ListModelsAsync(draft, _editorRequest.Token);
            if (version != _editorVersion || _editorKind != "model") return;
            _editorIds = ids.ToList(); EditorModelIds.ItemsSource = _editorIds; EditorModelIds.SelectedIndex = -1;
            EditorStatus.Text = $"已获取 {_editorIds.Count} 个模型；保存连接时一并保存列表。";
        }
        catch (Exception ex) { if (version == _editorVersion) { EditorStatus.Text = Error(ex); EditorStatus.SetResourceReference(TextBlock.ForegroundProperty, "AppError"); } }
        finally { if (version == _editorVersion) EditorFetchButton.IsEnabled = true; }
    }

    private async void EditorModelId_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && EditorModelIds.SelectedItem is string id) { ModelBox.Text = id; await Copy(id, $"模型 ID《{id}》", EditorModelIds); }
    }
    private void ModelId_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || sender is not ComboBox box || box.SelectedItem is not string id || box.Tag is not LibraryConnection connection) return;
        CopyConnectionModel(connection, id, box);
        // 清除选择使再次点击同一ID也能触发复制；不写入连接的固定模型字段。
        box.SelectedIndex = -1;
    }
    private async void RefreshModels_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.Tag is not LibraryConnection connection || !_refreshing.Add(connection.Id)) return;
        var label = button.Content;
        button.Content = "正在获取…";
        button.IsEnabled = false; Notice("正在获取完整模型目录，成功后覆盖旧列表…");
        try
        {
            var token = _lifetime.Token;
            await Task.Run(() => _store.RefreshModelsAsync(connection.Id, _http.ListModelsAsync, token));
            await ReloadViewsAsync(); if (!_shutdown) Notice("模型列表已更新并保存。");
        }
        catch (Exception ex) { Notice(Error(ex), true); }
        finally { _refreshing.Remove(connection.Id); button.IsEnabled = true; button.Content = label; }
    }
    private async void CopyEndpoint_Click(object sender, RoutedEventArgs e) { if (((Button)sender).Tag is LibraryConnection c) await Copy(c.Endpoint, $"《{c.Platform}》的地址", (Button)sender); }
    private async void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not LibraryConnection c) return;
        try { await Copy(LibraryHttp.UnprotectKey(c.ApiKeyProtected), $"《{c.Platform}》的 API Key", (Button)sender); }
        catch (Exception ex) { Notice(Error(ex), true); }
    }
    private void CopyModel_Click(object sender, RoutedEventArgs e)
    { if (((Button)sender).Tag is LibraryConnection c) CopyConnectionModel(c, c.ModelIdToCopy, (Button)sender); }
    private async void CopyConnectionModel(LibraryConnection connection, string id, FrameworkElement anchor)
    {
        _pendingCopies++;
        try
        {
            if (await Copy(id, $"模型 ID《{id}》", anchor) != true) return;
            connection.LastCopiedModelId = id;
            try { await SaveCopyHistory(() => { _store.RememberCopiedModel(connection.Id, connection.Revision, id); return true; }); ++_reloadVersion; }
            catch (Exception) { Notice("模型 ID 已复制，但未能保存复制记录，请检查资料文件或重新打开连接后重试。", true); }
        }
        finally { _pendingCopies--; }
    }
    private async void CloneModel_Click(object sender, RoutedEventArgs e)
    { if (((Button)sender).Tag is LibraryConnection c && await ChangeDataAsync(() => _store.DuplicateConnection(c.Id))) Notice("已克隆一条连接资料。"); }
    private async void DeleteModel_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not LibraryConnection c || AppMessageWindow.ShowMessage(this, "删除这条连接资料及其已保存列表？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (await ChangeDataAsync(() => _store.Update(s => s.Connections.RemoveAll(x => x.Id == c.Id)))) Notice("连接资料已删除。");
    }

    private void SetEditorSaving(bool saving)
    {
        _savingEditor = saving;
        SaveButton.IsEnabled = CancelEditorButton.IsEnabled = EditorScroll.IsEnabled = !saving;
        SaveButton.Content = saving ? "保存中…" : "保存";
        if (!saving) EditorFetchButton.IsEnabled = true;
        EditorSaveProgress.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        if (saving)
        {
            _editorVersion++; _editorRequest?.Cancel();
            EditorStatus.Text = "正在保存，请稍候…";
            EditorStatus.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
        }
    }

    private void DismissSaveNotice()
    {
        _saveNoticeVersion++;
        _saveNoticeTimer.Stop();
        SaveNotice.Visibility = Visibility.Collapsed;
        SaveNoticeSpinner.Visibility = Visibility.Collapsed;
    }

    private void DismissSaveNotice_Click(object sender, RoutedEventArgs e) => DismissSaveNotice();

    private void ShowSaveSuccess(string text)
        => ShowSaveFeedback(text);

    private int ShowSaveFeedback(string text, bool busy = false, bool error = false)
    {
        var version = ++_saveNoticeVersion;
        _saveNoticeTimer.Stop();
        Notice(text, error);
        SaveNoticeText.Text = text;
        SaveNoticeSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SaveNoticeIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        SaveNoticeIcon.Text = error ? "!" : "✓";
        SaveNoticeIcon.SetResourceReference(TextBlock.ForegroundProperty, error ? "AppError" : "AppSuccess");
        SaveNotice.SetResourceReference(Border.BorderBrushProperty, error ? "AppError" : "AppSuccess");
        SaveNotice.Visibility = Visibility.Visible;
        if (!busy && !error) _saveNoticeTimer.Start();
        return version;
    }

    private static string FeedbackLabel(string value) => value.Length <= 48 ? value : value[..48] + "…";

    private void SyncChanged()
    {
        if (_shutdown || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (_shutdown) return;
            if (EditorLayer.Visibility == Visibility.Visible)
                Notice("已收到其他设备的资料变更；当前输入保留，保存时会检查是否与远端修改冲突。");
            else
            {
                try { await ReloadViewsAsync(); if (!_shutdown) Notice("已同步其他设备的资料。冲突版本会标记为同步冲突副本。"); }
                catch (Exception ex) { if (!_shutdown) Notice(Error(ex), true); }
            }
        });
    }

    private async void SaveEditor_Click(object sender, RoutedEventArgs e)
    {
        if (_savingEditor || EditorLayer.Visibility != Visibility.Visible) return;
        if (_editorKind == "model") ChangePlatform(PlatformBox.Text, TypeBox.SelectedValue as string ?? "chat");
        var persisted = false;
        LibraryPrompt? classify = null;
        var summarizeMetadata = false;
        SetEditorSaving(true);
        try
        {
            if (_editorKind == "prompt")
            {
                if (string.IsNullOrWhiteSpace(PromptBody.Text))
                {
                    SetEditorSaving(false); PromptBody.Focus();
                    throw new InvalidOperationException("请填写提示词正文后重试。");
                }
                var item = _editingPrompt!;
                var expected = _editingPromptWasSaved ? item : null;
                var draft = new LibraryPrompt { Id = item.Id, CreatedAt = item.CreatedAt, Title = PromptTitle.Text,
                    Description = PromptDescription.Text, Content = PromptBody.Text,
                    Tags = PromptTags.Text.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries).ToList(),
                    Category = item.Category, CategoryDescription = item.CategoryDescription, CategoryManual = item.CategoryManual,
                    SuggestedCategory = item.SuggestedCategory, SuggestedCategoryDescription = item.SuggestedCategoryDescription, CategoryNote = item.CategoryNote };
                var save = Task.Run(() =>
                {
                    var state = _store.Read();
                    var isNew = state.Prompts.All(p => p.Id != item.Id);
                    return (Saved: _store.SavePrompt(draft, expected), IsNew: isNew, AutoSummarize: state.Ai.AutoSummarize);
                });
                _editorSaveTask = save;
                var result = await save;
                persisted = true;
                if (_shutdown) return;
                _visiblePrompts = 30; await ReloadViewsAsync();
                if (_shutdown) return;
                CloseEditor();
                // 筛选或分页隐藏了刚保存的条目时，恢复完整列表并定位到它。
                if (_promptItems.All(p => p.Id != result.Saved.Id))
                {
                    _activeCategory = null; _selectedTags.Clear(); TagFilters.UnselectAll(); PromptSearch.Clear();
                    _visiblePrompts = Math.Max(30, LibraryStore.FilterPrompts(_viewState, "", []).ToList().FindIndex(p => p.Id == result.Saved.Id) + 1);
                    RefreshViews();
                }
                PromptList.SelectedItem = _promptItems.FirstOrDefault(p => p.Id == result.Saved.Id);
                if (PromptList.SelectedItem is not null) PromptList.ScrollIntoView(PromptList.SelectedItem);
                ShowSaveSuccess($"提示词已保存：《{FeedbackLabel(result.Saved.Title)}》。");
                if (result.IsNew) { classify = result.Saved; summarizeMetadata = result.AutoSummarize; }
            }
            else if (_editorKind == "model")
            {
                var draft = ModelDraft(); var key = ModelKey.Password; var ids = _editorIds?.ToList();
                var expectedRevision = _editingConnectionWasSaved ? _editingConnection!.Revision : null;
                var save = Task.Run(() => _store.SaveConnection(draft, key, ids, expectedRevision));
                _editorSaveTask = save;
                var saved = await save;
                persisted = true;
                if (_shutdown) return;
                await ReloadViewsAsync();
                if (_shutdown) return;
                CloseEditor();
                if (!ModelList.Items.OfType<LibraryConnection>().Any(c => c.Id == saved.Id))
                { ModelSearch.Clear(); RefreshViews(); }
                ModelList.SelectedItem = ModelList.Items.OfType<LibraryConnection>().FirstOrDefault(c => c.Id == saved.Id);
                if (ModelList.SelectedItem is not null) ModelList.ScrollIntoView(ModelList.SelectedItem);
                var modelLabel = saved.Model.Length > 0 ? $" · {FeedbackLabel(saved.Model)}" : "";
                ShowSaveSuccess($"连接资料已保存：{FeedbackLabel(saved.Platform)}{modelLabel}。");
            }
        }
        catch (Exception ex)
        {
            if (!_shutdown)
                Notice(persisted ? "资料已保存，但列表刷新失败，请重新打开资料库查看。"
                    : "保存失败：" + Error(ex) + " 输入内容已保留，可修改后重新保存。", true);
        }
        finally { SetEditorSaving(false); }
        if (classify is not null && !_shutdown) await ClassifyPromptAsync(classify, afterSave: true, summarizeMetadata);
    }

    private void AiSettings_Click(object sender, RoutedEventArgs e) => OpenAiSettings();

    private void Shortcut_Click(object sender, RoutedEventArgs e)
        => OverTranslate.Views.Shell.ShellWindow.ShowOrActivate(OverTranslate.Views.Shell.ShellPage.Settings).ShowQuickToolSettings();

    private void RefreshShortcut()
    {
        if (!_ready) return;
        var s = SettingsService.Instance.Current;
        ShortcutHint.Text = s.LibraryHotkeyEnabled ? s.LibraryHotkeyDisplay : "快捷键未启用";
    }

}
