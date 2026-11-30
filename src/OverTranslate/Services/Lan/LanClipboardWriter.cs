using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using OverTranslate.Services.Library;
using OverTranslate.Views.Capture;

namespace OverTranslate.Services.Lan;

internal static class LanClipboardWriter
{
    private const int Busy = unchecked((int)0x800401D0);
    private const int Changed = unchecked((int)0x800401D3);
    private static readonly SemaphoreSlim Writer = new(1, 1);

    internal static async Task ApplyAsync(LanClipboardPayload payload, BitmapSource? image,
        CancellationToken token, Func<bool> canApply, Func<bool>? canReplace = null)
    {
        var text = payload.Kind == "text" ? new UTF8Encoding(false, true).GetString(payload.Bytes) : null;
        if (text?.Contains('\0') == true || payload.Kind is not ("text" or "image" or "files"))
            throw new InvalidDataException("不支持的剪贴板内容。");
        var files = payload.Kind == "files";
        var content = files ? EncodeFileDrop(payload.Files!) : text is null ? payload.Bytes : Encoding.Unicode.GetBytes(text + '\0');
        var origin = Encoding.UTF8.GetBytes(payload.Origin);
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SnipClipboard.RunStaAsync(async () =>
            {
                using var owner = new HwndSource(new HwndSourceParameters("LAN clipboard writer")
                    { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
                var markerFormat = RegisterClipboardFormat(LanClipboardSync.OriginFormat);
                var contentFormat = files ? 15u : text is null ? RegisterClipboardFormat("PNG") : 13u;
                var copyEffectFormat = files ? RegisterClipboardFormat("Preferred DropEffect") : 0;
                var copyEffect = files ? new byte[] { 1, 0, 0, 0 } : null;
                if (markerFormat == 0 || contentFormat == 0 || files && copyEffectFormat == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                void CheckCurrent()
                {
                    token.ThrowIfCancellationRequested();
                    if (!canApply()) throw new OperationCanceledException("自动同步已暂停或关闭。", token);
                }
                void Metadata()
                {
                    SetBytes(markerFormat, origin);
                    if (copyEffect is not null) SetBytes(copyEffectFormat, copyEffect);
                    if (text is null) SetBytes(contentFormat, content);
                }
                await WriteVerifiedAsync(() =>
                {
                    CheckCurrent();
                    // 来源与正文在同一次 Open/Close 中提交，监听者不会先收到没有防回环标记的正文。
                    if (files)
                    {
                        if (!OpenClipboard(owner.Handle)) throw new COMException("Clipboard busy", Busy);
                        try
                        {
                            CheckCurrent();
                            if (canReplace?.Invoke() == false)
                                throw new InvalidOperationException("本机剪贴板已有新内容，接收文件已保存。");
                            if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
                            Metadata();
                        }
                        finally { CloseClipboard(); }
                    }
                    else if (text is null) ScreenshotClipboardImage.SetImage(image!, owner.Handle, Metadata);
                    else LibraryClipboard.SetText(text, owner.Handle, Metadata);
                }, () =>
                {
                    CheckCurrent();
                    var sequence = GetClipboardSequenceNumber();
                    if (!OpenClipboard(IntPtr.Zero)) throw new COMException("Clipboard busy", Busy);
                    try
                    {
                        if (!Matches(markerFormat, origin) || !Matches(contentFormat, content)
                            || copyEffect is not null && !Matches(copyEffectFormat, copyEffect))
                            throw new COMException("剪贴板内容已被替换或无法读回。", Changed);
                    }
                    finally { CloseClipboard(); }
                    if (image is not null && !SnipClipboard.SameImage(image, ScreenshotClipboardImage.ReadImage())
                        || sequence != GetClipboardSequenceNumber())
                        throw new COMException("剪贴板图片已被替换或无法读回。", Changed);
                }, token);
            }).ConfigureAwait(false);
        }
        finally { Writer.Release(); }
    }

    private static byte[] EncodeFileDrop(string[] paths)
    {
        // CF_HDROP 的 DROPFILES 头后跟双空字符结尾的 UTF-16 路径列表。
        const int headerSize = 20;
        var list = Encoding.Unicode.GetBytes(string.Join('\0', paths) + "\0\0");
        var bytes = new byte[headerSize + list.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 1);
        list.CopyTo(bytes, headerSize);
        return bytes;
    }

    internal static async Task WriteVerifiedAsync(Action write, Action verify, CancellationToken token)
    {
        async Task RetryBusy(Action action)
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try { action(); return; }
                catch (ExternalException ex) when (ex.ErrorCode == Busy && attempt < 5)
                { await Task.Delay(60, token); }
            }
        }
        await RetryBusy(write);
        // 读回被占用只重读；不能重发旧内容覆盖用户的新复制或制造监听风暴。
        await RetryBusy(verify);
    }

    private static void SetBytes(uint format, byte[] bytes)
    {
        var memory = GlobalAlloc(0x42, (nuint)Math.Max(1, bytes.Length));
        if (memory == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (SetClipboardData(format, memory) == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            memory = IntPtr.Zero;
        }
        finally { if (memory != IntPtr.Zero) GlobalFree(memory); }
    }

    private static bool Matches(uint format, byte[] expected)
    {
        var memory = GetClipboardData(format);
        if (memory == IntPtr.Zero || GlobalSize(memory) < (nuint)expected.Length) return false;
        var pointer = GlobalLock(memory);
        if (pointer == IntPtr.Zero) return false;
        try
        {
            var actual = new byte[expected.Length];
            Marshal.Copy(pointer, actual, 0, actual.Length);
            return actual.AsSpan().SequenceEqual(expected);
        }
        finally { GlobalUnlock(memory); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
}
