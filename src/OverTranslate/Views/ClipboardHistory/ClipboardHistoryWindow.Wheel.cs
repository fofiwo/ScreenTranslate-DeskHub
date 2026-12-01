using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Mouse = System.Windows.Input.Mouse;
using Point = System.Windows.Point;

namespace OverTranslate.Views.ClipboardHistory;

public partial class ClipboardHistoryWindow
{
    private const int WheelMessage = 0x020A;
    private const int LowLevelMouseHook = 14;
    private WheelHookProc? _wheelHookProc;
    private IntPtr _wheelHook;
    private int _wheelHookVersion;

    private void UpdateWheelHook()
    {
        if (!_closed && IsVisible)
        {
            if (_wheelHook != IntPtr.Zero) return;
            _wheelHookProc ??= OnNativeWheel;
            _wheelHook = SetWindowsHookEx(LowLevelMouseHook, _wheelHookProc, IntPtr.Zero, 0);
        }
        else if (_wheelHook != IntPtr.Zero)
        {
            ++_wheelHookVersion;
            UnhookWindowsHookEx(_wheelHook);
            _wheelHook = IntPtr.Zero;
        }
    }

    private IntPtr OnNativeWheel(int code, IntPtr message, IntPtr data)
    {
        // Windows 可能把滚轮交给原来有焦点的窗口。只接管实际落在本面板历史列表上的滚轮。
        if (code >= 0 && message.ToInt64() == WheelMessage && _windowSource is { } source)
        {
            var point = Marshal.PtrToStructure<WheelPoint>(data);
            if (WindowFromPoint(point) == source.Handle && ScrollUnderPointer(point.X, point.Y) is { } scroll)
            {
                var delta = unchecked((short)(Marshal.ReadInt32(data, 8) >> 16));
                var version = _wheelHookVersion;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (version == _wheelHookVersion && IsVisible && scroll.IsVisible && scroll.IsEnabled)
                        ScrollWithWheel(scroll, delta);
                });
                return new IntPtr(1);
            }
        }
        return CallNextHookEx(_wheelHook, code, message, data);
    }

    private ScrollViewer? ScrollUnderPointer(int x, int y)
    {
        if (_closed || !IsVisible || !HistoryList.IsVisible || !HistoryList.IsEnabled || Mouse.Captured is not null)
            return null;
        var point = PointFromScreen(new Point(x, y));
        return VisualTreeHelper.HitTest(this, point)?.VisualHit is Visual hit
            && (hit == HistoryList || hit.IsDescendantOf(HistoryList)) ? FindScrollViewer(HistoryList) : null;
    }

    private static bool ScrollWithWheel(ScrollViewer scroll, int delta)
    {
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = Mouse.MouseWheelEvent };
        scroll.RaiseEvent(wheel);
        return wheel.Handled;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WheelPoint { public int X, Y; }
    private delegate IntPtr WheelHookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, WheelHookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(WheelPoint point);
}
