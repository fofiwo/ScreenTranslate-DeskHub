using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace OverTranslate.Services;

internal static class OriginalApplicationPaste
{
    private static readonly WinEventDelegate Callback = OnForeground;
    private static IntPtr _hook;
    private static IntPtr _focusHook;
    private static IntPtr _target;
    private static IntPtr _focus;
    private static uint _process;
    internal readonly record struct Target(IntPtr Window, IntPtr Focus, uint Process);

    public static void Start()
    {
        if (_hook != IntPtr.Zero) return;
        Remember(GetForegroundWindow());
        _hook = SetWinEventHook(3, 3, IntPtr.Zero, Callback, 0, 0, 0);
        _focusHook = SetWinEventHook(0x8005, 0x8005, IntPtr.Zero, Callback, 0, 0, 0);
    }

    private static void OnForeground(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
        => Remember(window);

    private static void Remember(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        window = GetAncestor(window, 2);
        if (window != GetForegroundWindow()) return;
        var thread = GetWindowThreadProcessId(window, out var process);
        if (process == 0 || process == Environment.ProcessId) return;
        var windowClass = new StringBuilder(256);
        if (GetClassName(window, windowClass, windowClass.Capacity) == 0 || !CanTargetWindowClass(windowClass.ToString())) return;
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        var focus = GetGUIThreadInfo(thread, ref info) ? info.Focus : IntPtr.Zero;
        if (_target != window) _focus = IntPtr.Zero;
        if (focus != IntPtr.Zero && GetAncestor(focus, 2) == window) _focus = focus;
        _process = process; _target = window;
    }

    internal static Target CaptureTarget()
    {
        Remember(GetForegroundWindow());
        return new(_target, _focus, _process);
    }

    // 打开托盘菜单时任务栏可能先成为前台，不能覆盖此前真正使用的应用。
    internal static bool CanTargetWindowClass(string name) => !string.IsNullOrEmpty(name)
        && name is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland");

    public static Task<bool> PasteAsync(Window owner) => PasteAsync(owner, CaptureTarget());

    internal static async Task<bool> PasteAsync(Window owner, Target destination, Func<bool>? isCurrent = null,
        Func<bool>? isClipboardCurrent = null, Func<Task<bool>>? sendPaste = null)
    {
        // 每次打开浮窗固定目标，异步复制期间的前台变化不能把内容发给另一个应用。
        var target = destination.Window; var process = destination.Process;
        bool IsCurrent() => isCurrent?.Invoke() ?? true;
        bool CanPaste() => IsCurrent() && (isClipboardCurrent?.Invoke() ?? true);
        if (!CanPaste() || target == IntPtr.Zero || !IsWindow(target)) return false;
        GetWindowThreadProcessId(target, out var currentProcess);
        if (process != currentProcess) return false;
        owner.Hide();
        if (IsIconic(target)) ShowWindowAsync(target, 9);
        SetForegroundWindow(target);
        await WaitForTargetAsync(() => !CanPaste() || (IsForegroundTarget(destination)
            && (destination.Focus == IntPtr.Zero || HasFocus(GetFocusThread(destination), destination.Focus))));
        if (CanPaste() && IsForegroundTarget(destination) && RestoreFocus(destination)
            && IsForegroundTarget(destination) && CanPaste() && await (sendPaste ?? KeyboardInput.SendPasteCheckedAsync)()) return true;
        if (IsCurrent()) { owner.Show(); owner.Activate(); }
        return false;
    }

    // 目标尚在切换时才让出 UI 线程，给 Windows 恢复前台和输入焦点的时间。
    internal static async Task WaitForTargetAsync(Func<bool> isReady)
    {
        var started = Stopwatch.GetTimestamp();
        while (!isReady() && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(120))
            await Task.Delay(15);
    }

    private static bool IsForegroundTarget(Target target) => GetForegroundWindow() == target.Window && !IsIconic(target.Window)
        && GetWindowThreadProcessId(target.Window, out var process) != 0 && process == target.Process;

    private static uint GetFocusThread(Target target)
    {
        if (GetAncestor(target.Focus, 2) != target.Window) return 0;
        var thread = GetWindowThreadProcessId(target.Focus, out var process);
        return process == target.Process ? thread : 0;
    }

    private static bool HasFocus(uint thread, IntPtr focus)
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) && info.Focus == focus;
    }

    private static bool RestoreFocus(Target target)
    {
        if (target.Focus == IntPtr.Zero) return true;
        var thread = GetFocusThread(target);
        if (thread == 0) return false;
        if (HasFocus(thread, target.Focus)) return true;
        var current = GetCurrentThreadId();
        var needsAttach = thread != current;
        if (needsAttach && !AttachThreadInput(current, thread, true)) return false;
        try
        {
            SetFocus(target.Focus);
            return HasFocus(thread, target.Focus);
        }
        finally { if (needsAttach) AttachThreadInput(current, thread, false); }
    }

    public static void Stop()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        if (_focusHook != IntPtr.Zero) UnhookWinEvent(_focusHook);
        _hook = _focusHook = _target = _focus = IntPtr.Zero; _process = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventDelegate callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint first, uint second, bool attach);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
