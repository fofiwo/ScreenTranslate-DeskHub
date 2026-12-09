using System.Runtime.InteropServices;

namespace OverTranslate.Views.ClipboardHistory;

public partial class ClipboardHistoryWindow
{
    private static readonly SubclassProc ImeSubclass = FilterImeDocumentFeed;

    private static void InstallImeDocumentFeedGuard(IntPtr hwnd)
    {
        // WPF 会在聚焦时注册自己的 HwndSource hook。使用窗口子类才能在该 hook 前处理消息。
        if (!SetWindowSubclass(hwnd, ImeSubclass, 0, 0))
            NLog.LogManager.GetCurrentClassLogger().Warn("Could not install the clipboard IME document feed guard.");
    }

    private static IntPtr FilterImeDocumentFeed(IntPtr hwnd, uint message, nuint wParam, IntPtr lParam, nuint id, nuint data)
    {
        const uint wmImeRequest = 0x0288;
        const uint imrDocumentFeed = 0x0007;
        const uint wmNcDestroy = 0x0082;

        // 浮窗切换时 WPF 曾在读取这项可选请求的缓冲区时崩溃。返回 0 表示无法提供上下文。
        if (message == wmImeRequest && wParam == imrDocumentFeed) return IntPtr.Zero;
        if (message == wmNcDestroy) RemoveWindowSubclass(hwnd, ImeSubclass, id);
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, nuint wParam, IntPtr lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, nuint wParam, IntPtr lParam);
}
