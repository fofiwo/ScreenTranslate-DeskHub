using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Mouse = System.Windows.Input.Mouse;
using Point = System.Windows.Point;

namespace OverTranslate.Services;

public static class PointerWheelRouting
{
    private const int WheelMessage = 0x020A;
    private const int LowLevelMouseHook = 14;

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PointerWheelRouting), new PropertyMetadata(false, OnEnabledChanged));
    private static readonly DependencyProperty RegistrationProperty = DependencyProperty.RegisterAttached(
        "Registration", typeof(Registration), typeof(PointerWheelRouting));

    [ThreadStatic] private static WheelHook? _threadHook;

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not FrameworkElement element) return;
        if ((bool)args.NewValue)
            element.SetValue(RegistrationProperty, new Registration(element));
        else if (element.GetValue(RegistrationProperty) is Registration registration)
        {
            registration.Detach();
            element.ClearValue(RegistrationProperty);
        }
    }

    private sealed class Registration
    {
        private readonly FrameworkElement _root;
        private HwndSource? _source;
        private IntPtr _hwnd;
        private int _version;

        public Registration(FrameworkElement root)
        {
            _root = root;
            root.IsVisibleChanged += VisibilityChanged;
            PresentationSource.AddSourceChangedHandler(root, SourceChanged);
            Update();
        }

        public void Detach()
        {
            _root.IsVisibleChanged -= VisibilityChanged;
            PresentationSource.RemoveSourceChangedHandler(_root, SourceChanged);
            Unregister();
        }

        private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Update();
        private void SourceChanged(object sender, SourceChangedEventArgs args) => Update();

        private void Update()
        {
            var source = _root.IsVisible ? PresentationSource.FromVisual(_root) as HwndSource : null;
            if (ReferenceEquals(source, _source)) return;
            Unregister();
            if (source is null || source.IsDisposed) return;
            _source = source;
            _hwnd = source.Handle;
            source.AddHook(WindowMessage);
            (_threadHook ??= new WheelHook()).Add(_hwnd, this);
        }

        private void Unregister()
        {
            if (_source is not { } source) return;
            ++_version;
            _source = null;
            _threadHook!.Remove(_hwnd);
            if (!source.IsDisposed) source.RemoveHook(WindowMessage);
        }

        private ScrollViewer? HitScrollViewer(WheelPoint point)
        {
            if (!_root.IsVisible || !_root.IsEnabled || Mouse.Captured is not null) return null;
            var hit = _root.InputHitTest(_root.PointFromScreen(new Point(point.X, point.Y))) as DependencyObject;
            for (var visual = hit; visual is not null; visual = visual switch
                 {
                     Visual => VisualTreeHelper.GetParent(visual),
                     FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
                     _ => null
                 })
            {
                if (visual is ScrollViewer { IsVisible: true, IsEnabled: true, ScrollableHeight: > 0 } scroll)
                    return scroll;
                if (ReferenceEquals(visual, _root)) break;
            }
            return null;
        }

        public bool QueueWheel(WheelPoint point, int delta)
        {
            if (HitScrollViewer(point) is not { } scroll) return false;
            var version = _version;
            _root.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (version == _version && scroll.IsVisible && scroll.IsEnabled
                    && Mouse.Captured is null && PresentationSource.FromVisual(scroll) == _source)
                    RaiseWheel(scroll, delta);
            });
            return true;
        }

        private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
        {
            if (message != WheelMessage) return IntPtr.Zero;
            var coordinates = lparam.ToInt64();
            var point = new WheelPoint(unchecked((short)coordinates), unchecked((short)(coordinates >> 16)));
            // HWND 已收到消息时，只补偿 WPF 尚未更新的鼠标命中状态。
            if (WindowFromPoint(point) == hwnd && HitScrollViewer(point) is { IsMouseOver: false } scroll)
                handled = RaiseWheel(scroll, unchecked((short)(wparam.ToInt64() >> 16)));
            return IntPtr.Zero;
        }
    }

    private static bool RaiseWheel(ScrollViewer scroll, int delta)
    {
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = Mouse.MouseWheelEvent };
        scroll.RaiseEvent(wheel);
        return wheel.Handled;
    }

    private sealed class WheelHook
    {
        private readonly Dictionary<IntPtr, Registration> _windows = new();
        private readonly WheelHookProc _callback;
        private IntPtr _handle;

        public WheelHook() => _callback = OnWheel;

        public void Add(IntPtr hwnd, Registration registration)
        {
            _windows.Add(hwnd, registration);
            if (_handle == IntPtr.Zero)
                _handle = SetWindowsHookEx(LowLevelMouseHook, _callback, IntPtr.Zero, 0);
        }

        public void Remove(IntPtr hwnd)
        {
            _windows.Remove(hwnd);
            if (_windows.Count != 0 || _handle == IntPtr.Zero) return;
            UnhookWindowsHookEx(_handle);
            _handle = IntPtr.Zero;
        }

        private IntPtr OnWheel(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && message.ToInt64() == WheelMessage)
            {
                var point = Marshal.PtrToStructure<WheelPoint>(data);
                if (_windows.TryGetValue(WindowFromPoint(point), out var window)
                    && window.QueueWheel(point, unchecked((short)(Marshal.ReadInt32(data, 8) >> 16))))
                    return new IntPtr(1);
            }
            return CallNextHookEx(_handle, code, message, data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WheelPoint(int X, int Y);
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
