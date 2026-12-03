using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views.Shell;
using UserControl = System.Windows.Controls.UserControl;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace OverTranslate.Views.Settings;

public partial class SettingsPage : UserControl
{
    private bool _loading = true;
    private readonly Dictionary<HotkeyAction, TextBox> _boxes = new();
    private readonly Dictionary<HotkeyAction, CheckBox> _enabled = new();
    private HotkeyAction? _recording;
    private ShortcutRecorder? _recorder;
    private readonly Action<bool> _setHotkeyRecording;
    private readonly Func<bool> _saveSettings;
    internal event EventHandler? OptionsChanged;

    public SettingsPage() : this(recording =>
    {
        if (System.Windows.Application.Current?.MainWindow is MainWindow main)
            main.SetHotkeyRecording(recording);
    }) { }

    internal SettingsPage(Action<bool> setHotkeyRecording, Func<bool>? saveSettings = null)
    {
        _setHotkeyRecording = setHotkeyRecording;
        _saveSettings = saveSettings ?? (() => SettingsService.Instance.TrySave());
        InitializeComponent();
        foreach (var (action, title) in new[] {
            (HotkeyAction.Capture, "截图翻译"), (HotkeyAction.RealtimePause, "持续翻译 / 暂停 / 恢复"),
            (HotkeyAction.TranslationWindow, "打开主窗口"), (HotkeyAction.OcrExtract, "OCR 提取文字并复制"),
            (HotkeyAction.LibraryWindow, "提示词与模型资料"), (HotkeyAction.ClipboardHistory, "剪贴板历史"),
            (HotkeyAction.Screenshot, "截图与标注"), (HotkeyAction.PinImage, "剪贴板图片贴图") })
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            var toggle = new CheckBox { Style = (Style)FindResource("ModernCheckBox"), Content = title, VerticalAlignment = VerticalAlignment.Center, Tag = action,
                IsEnabled = action != HotkeyAction.Capture };
            toggle.Checked += Enabled_Changed; toggle.Unchecked += Enabled_Changed;
            var box = new TextBox { Style = (Style)FindResource("ModernTextBox"), IsReadOnly = true, Tag = action, Height = 38, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "点击或按 Enter 开始录入，Esc 取消，Tab 离开" };
            System.Windows.Automation.AutomationProperties.SetName(box, title + "快捷键");
            box.PreviewMouseLeftButtonDown += (_, e) =>
            {
                box.Focus(); BeginRecording(action); e.Handled = true;
            };
            box.PreviewKeyDown += Record_KeyDown;
            box.LostKeyboardFocus += (_, _) => { if (_recording == action) EndRecording(); };
            Grid.SetColumn(box, 1); row.Children.Add(toggle); row.Children.Add(box); HotkeyRows.Children.Add(row);
            _boxes[action] = box; _enabled[action] = toggle;
        }
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => EndRecording(reload: false);
        ShowSection("快捷键");
        Reload();
    }

    internal void ShowQuickTools(bool quickTools) => ShowSection(quickTools ? "快捷键" : "通用与诊断");
    internal void ScrollToTop() => SettingsScroll.ScrollToTop();

    internal void ShowSection(string section)
    {
        PageHeading.Text = section;
        PageHeading.Visibility = section is "截图选项" or "备用策略" or "识别选项" ? Visibility.Collapsed : Visibility.Visible;
        HotkeySection.Visibility = section == "快捷键" ? Visibility.Visible : Visibility.Collapsed;
        OcrOptions.Visibility = section == "识别选项" ? Visibility.Visible : Visibility.Collapsed;
        CaptureOptions.Visibility = section == "截图选项" ? Visibility.Visible : Visibility.Collapsed;
        ServiceOptions.Visibility = section == "备用策略" ? Visibility.Visible : Visibility.Collapsed;
        AdvancedOptions.Visibility = section == "通用与诊断" ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Reload()
    {
        _loading = true;
        try
        {
            var s = SettingsService.Instance.Current;
            PreserveFormattingCheckBox.IsChecked = s.OcrPreserveFormatting;
            AllowFallbackCheckBox.IsChecked = s.AllowFallbackServices;
            AutoTranslateCheckBox.IsChecked = s.AutoTranslateAfterSelection;
            LiveOverlayCheckBox.IsChecked = s.LiveCaptureOverlay;
            VerticalCheckBox.IsChecked = s.Capture.VerticalText;
            MangaCheckBox.IsChecked = s.UseMangaModels;
            VerboseCheckBox.IsChecked = s.VerboseLogging;
            AutoPasteCheckBox.IsChecked = s.ClipboardAutoPaste;
            StartupCheckBox.IsChecked = StartupService.IsEnabled;
            foreach (var binding in HotkeyBindings.Resolve(s))
            {
                if (!_boxes.TryGetValue(binding.Action, out var box)) continue;
                var display = binding.Action switch {
                    HotkeyAction.Capture => s.HotkeyDisplay, HotkeyAction.RealtimePause => s.RealtimePauseHotkeyDisplay,
                    HotkeyAction.TranslationWindow => s.TranslationWindowHotkeyDisplay,
                    HotkeyAction.LibraryWindow => s.LibraryHotkeyDisplay,
                    HotkeyAction.ClipboardHistory => s.ClipboardHotkeyDisplay,
                    HotkeyAction.Screenshot => s.ScreenshotHotkeyDisplay, HotkeyAction.PinImage => s.PinImageHotkeyDisplay,
                    _ => s.OcrHotkeyDisplay };
                box.Text = display; box.IsEnabled = binding.Enabled;
                _enabled[binding.Action].IsChecked = binding.Enabled;
            }
            RefreshHotkeyStatus();
        }
        finally { _loading = false; }
    }

    private void RefreshHotkeyStatus()
    {
        var errors = HotkeyBindings.Resolve(SettingsService.Instance.Current)
            .Where(b => b.Enabled && (b.ShadowedBy is not null || !HotkeyBindings.IsBindable(b.Trigger)))
            .Select(b => $"{_enabled[b.Action].Content}：组合冲突或不可注册，请重新设置。").ToList();
        if (System.Windows.Application.Current?.MainWindow is MainWindow main)
        {
            errors.AddRange(main.HotkeyRegistrationFailures.Select(a => $"{_enabled[a].Content}：注册失败，组合可能被其他程序占用。"));
            errors.AddRange(main.HotkeyFallbacks.Select(a => $"{_enabled[a].Content}：已启用，本软件优先响应此组合。"));
        }
        HotkeyStatus.Text = errors.Count > 0 ? string.Join("\n", errors) : "键盘组合无冲突；全局注册状态以当前运行程序为准。";
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = SettingsService.Instance.Current;
        // 两个设置页及截图工具栏共享当前设置，不能回写其他控件保留的旧值。
        if (ReferenceEquals(sender, PreserveFormattingCheckBox)) s.OcrPreserveFormatting = PreserveFormattingCheckBox.IsChecked == true;
        else if (ReferenceEquals(sender, AllowFallbackCheckBox)) s.AllowFallbackServices = AllowFallbackCheckBox.IsChecked == true;
        else if (ReferenceEquals(sender, LiveOverlayCheckBox)) s.LiveCaptureOverlay = LiveOverlayCheckBox.IsChecked == true;
        else if (ReferenceEquals(sender, VerticalCheckBox)) s.Capture.VerticalText = VerticalCheckBox.IsChecked == true;
        else if (ReferenceEquals(sender, VerboseCheckBox))
        {
            s.VerboseLogging = VerboseCheckBox.IsChecked == true;
            LogLevelService.Apply(s.VerboseLogging);
        }
        else if (ReferenceEquals(sender, AutoTranslateCheckBox))
            SettingsService.Instance.UpdateCaptureOptions(autoTranslate: AutoTranslateCheckBox.IsChecked == true);
        else if (ReferenceEquals(sender, MangaCheckBox))
            SettingsService.Instance.UpdateMangaModelOptions(useModels: MangaCheckBox.IsChecked == true);
        else return;
        ShowSaveStatus(_saveSettings());
        OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AutoPaste_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var settings = SettingsService.Instance.Current;
        var previous = settings.ClipboardAutoPaste;
        var enabled = AutoPasteCheckBox.IsChecked == true;
        if (enabled == previous) return;
        settings.ClipboardAutoPaste = enabled;
        if (_saveSettings())
        {
            ClipboardSettingsStatus.Visibility = Visibility.Collapsed;
            return;
        }

        settings.ClipboardAutoPaste = previous;
        AutoPasteCheckBox.IsChecked = previous;
        ClipboardSettingsStatus.Text = "设置保存失败，已恢复原值。请检查目录权限后重试。";
        ClipboardSettingsStatus.Visibility = Visibility.Visible;
    }

    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try { StartupService.Set(StartupCheckBox.IsChecked == true); }
        catch (Exception) { DiagnosticsResult.Text = "开机启动设置失败，请检查系统权限。"; }
        _loading = true; StartupCheckBox.IsChecked = StartupService.IsEnabled; _loading = false;
    }

    private void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: HotkeyAction action } box) return;
        var s = SettingsService.Instance.Current;
        bool on = box.IsChecked == true;
        switch (action) {
            case HotkeyAction.RealtimePause: s.RealtimePauseHotkeyEnabled = on; break;
            case HotkeyAction.TranslationWindow: s.TranslationWindowHotkeyEnabled = on; break;
            case HotkeyAction.OcrExtract: s.OcrHotkeyEnabled = on; break;
            case HotkeyAction.LibraryWindow: s.LibraryHotkeyEnabled = on; break;
            case HotkeyAction.ClipboardHistory: s.ClipboardHotkeyEnabled = on; break;
            case HotkeyAction.Screenshot: s.ScreenshotHotkeyEnabled = on; break;
            case HotkeyAction.PinImage: s.PinImageHotkeyEnabled = on; break;
        }
        SaveShortcut();
    }

    private void Record_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (_recording is null && e.Key is Key.Enter or Key.Space && box.Tag is HotkeyAction selected)
        {
            BeginRecording(selected);
            e.Handled = true;
            return;
        }
        if (_recording is not { } action) return;
        if (e.Key == Key.Tab) { EndRecording(); return; }
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { EndRecording(); return; }
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var modifiers = Keyboard.Modifiers;
        uint mods = (modifiers.HasFlag(ModifierKeys.Control) ? 2u : 0) |
            (modifiers.HasFlag(ModifierKeys.Alt) ? 1u : 0) | (modifiers.HasFlag(ModifierKeys.Shift) ? 4u : 0) |
            (modifiers.HasFlag(ModifierKeys.Windows) ? 8u : 0);
        RecordShortcut((uint)KeyInterop.VirtualKeyFromKey(key), mods);
    }

    private void BeginRecording(HotkeyAction action)
    {
        EndRecording(reload: false);
        _setHotkeyRecording(true);
        _recording = action;
        _boxes[action].Text = "请按键盘组合…";
        if (PresentationSource.FromVisual(this) is not System.Windows.Interop.HwndSource source) return;
        ShortcutRecorder? recorder = null;
        recorder = new ShortcutRecorder(source.Handle, (key, modifiers) => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_recorder, recorder) && _recording == action) RecordShortcut(key, modifiers);
        }));
        _recorder = recorder;
        if (!recorder.Install())
        {
            recorder.Dispose(); _recorder = null;
            HotkeyStatus.Text = "全局组合录入未启动；当前仍可录入窗口收到的按键。";
        }
    }

    private void RecordShortcut(uint vk, uint mods)
    {
        if (_recording is not { } action) return;
        var key = KeyInterop.KeyFromVirtualKey((int)vk);
        if (key is Key.Escape or Key.Tab) { EndRecording(); return; }
        var trigger = ShortcutTrigger.Keyboard(mods, vk);
        var s = SettingsService.Instance.Current;
        if (vk == 0 || (mods & 8) != 0 || !HotkeyBindings.IsBindable(trigger))
        { HotkeyStatus.Text = "请使用 Ctrl、Alt 或 Shift 组合，或 F1–F24 等功能键。"; return; }
        var conflict = HotkeyBindings.Resolve(s).FirstOrDefault(b => b.Action != action && b.Enabled && b.Trigger == trigger);
        if (conflict.Enabled) { HotkeyStatus.Text = $"与“{_enabled[conflict.Action].Content}”冲突，请选择其他组合。"; return; }
        var prefix = GlobalHotkey.ModifiersToString(mods);
        var display = prefix.Length == 0 ? key.ToString() : $"{prefix}+{key}";
        switch (action) {
            case HotkeyAction.Capture: s.HotkeyModifiers = mods; s.HotkeyVirtualKey = vk; s.HotkeyDisplay = display; s.HotkeyInputKind = ShortcutInputKind.Keyboard; break;
            case HotkeyAction.RealtimePause: s.RealtimePauseHotkeyModifiers = mods; s.RealtimePauseHotkeyVirtualKey = vk; s.RealtimePauseHotkeyDisplay = display; s.RealtimePauseHotkeyInputKind = ShortcutInputKind.Keyboard; break;
            case HotkeyAction.TranslationWindow: s.TranslationWindowHotkeyModifiers = mods; s.TranslationWindowHotkeyVirtualKey = vk; s.TranslationWindowHotkeyDisplay = display; s.TranslationWindowHotkeyInputKind = ShortcutInputKind.Keyboard; break;
            case HotkeyAction.OcrExtract: s.OcrHotkeyModifiers = mods; s.OcrHotkeyVirtualKey = vk; s.OcrHotkeyDisplay = display; break;
            case HotkeyAction.LibraryWindow: s.LibraryHotkeyModifiers = mods; s.LibraryHotkeyVirtualKey = vk; s.LibraryHotkeyDisplay = display; break;
            case HotkeyAction.ClipboardHistory: s.ClipboardHotkeyModifiers = mods; s.ClipboardHotkeyVirtualKey = vk; s.ClipboardHotkeyDisplay = display; break;
            case HotkeyAction.Screenshot: s.ScreenshotHotkeyModifiers = mods; s.ScreenshotHotkeyVirtualKey = vk; s.ScreenshotHotkeyDisplay = display; break;
            case HotkeyAction.PinImage: s.PinImageHotkeyModifiers = mods; s.PinImageHotkeyVirtualKey = vk; s.PinImageHotkeyDisplay = display; break;
        }
        SaveShortcut();
    }

    private void EndRecording(bool reload = true)
    {
        if (_recording is null) return;
        _recording = null;
        _recorder?.Dispose();
        _recorder = null;
        _setHotkeyRecording(false);
        if (reload) Reload();
    }

    private void SaveShortcut()
    {
        var saved = _saveSettings();
        if (_recording is not null) EndRecording(reload: false);
        else if (System.Windows.Application.Current?.MainWindow is MainWindow main) main.ReRegisterHotkey();
        ShellWindow.Current?.RefreshHotkeyHints();
        Reload();
        ShowSaveStatus(saved);
    }

    private void ShowSaveStatus(bool saved)
    {
        SaveStatus.Text = saved ? "" : "设置保存失败，本次选择仅在当前会话生效。请检查目录权限后重试保存。";
        SaveRetryBtn.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RetrySave_Click(object sender, RoutedEventArgs e) => ShowSaveStatus(_saveSettings());

    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        ExportDiagnosticsBtn.IsEnabled = false;
        try { var path = await Task.Run(() => DiagnosticBundleService.Export()); DiagnosticsResult.Text = $"已导出：{path}"; }
        catch (Exception) { DiagnosticsResult.Text = "诊断包导出失败，请检查日志与目录权限。"; }
        finally { ExportDiagnosticsBtn.IsEnabled = true; }
    }

}
