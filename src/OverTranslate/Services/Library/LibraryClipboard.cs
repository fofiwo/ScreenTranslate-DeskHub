using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OverTranslate.Services.Library;

internal static class LibraryClipboard
{
    internal const int ClipboardBusy = unchecked((int)0x800401D0);

    // 直接提交 Unicode 文本，避免 OLE 延迟渲染及 Flush 的同步等待。
    public static void SetText(string text, IntPtr owner, Action? writeAdditionalFormats = null)
    {
        var memory = AllocateBytes(System.Text.Encoding.Unicode.GetBytes(text + '\0'));
        try
        {
            if (!OpenClipboard(owner)) throw new COMException("Clipboard busy", ClipboardBusy);
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
                writeAdditionalFormats?.Invoke();
                if (SetClipboardData(13, memory) == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                memory = IntPtr.Zero; // 成功后由系统持有内存，不能再次释放。
            }
            finally { CloseClipboard(); }
        }
        finally { if (memory != IntPtr.Zero) GlobalFree(memory); }
    }

    internal static void SetBytes(uint format, byte[] bytes)
    {
        var memory = AllocateBytes(bytes);
        if (SetClipboardData(format, memory) != IntPtr.Zero) return;
        var error = Marshal.GetLastWin32Error();
        GlobalFree(memory);
        throw new Win32Exception(error);
    }

    private static IntPtr AllocateBytes(byte[] bytes)
    {
        var memory = GlobalAlloc(0x42, (nuint)Math.Max(1, bytes.Length));
        if (memory == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            return memory;
        }
        catch { GlobalFree(memory); throw; }
    }

    public static async Task WriteAsync(string text, Action<string> write, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { write(text); return; }
            catch (ExternalException ex) when (ex.ErrorCode == ClipboardBusy && attempt < 7)
            { await Task.Delay(Math.Min(100, 25 * (attempt + 1)), token); }
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
