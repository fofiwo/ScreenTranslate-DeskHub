using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;

namespace OverTranslate.Services.Lan;

internal sealed class ClipboardLoopGuard
{
    private string? _last;
    private long _sequence;
    private long _connection;
    private void UseConnection(long connection)
    {
        if (_connection == connection) return;
        _connection = connection; Reset();
    }
    public bool ShouldSend(LanClipboardPayload payload, long connection = 0)
    {
        UseConnection(connection);
        var fingerprint = payload.Kind + LanProtocol.Hash(payload.Bytes);
        if (fingerprint == _last && (payload.Sequence == 0 || payload.Sequence == _sequence)) return false;
        _last = fingerprint; _sequence = payload.Sequence;
        return true;
    }
    public void Received(LanClipboardPayload payload, long connection = 0)
    { UseConnection(connection); _last = payload.Kind + LanProtocol.Hash(payload.Bytes); _sequence = payload.Sequence; }
    public void Reset() => _last = null;
}

internal sealed class LanClipboardSync : IDisposable
{
    internal const string OriginFormat = "ScreenTranslate.LanOrigin.v1";
    internal static string DescribeOrigin(object? value)
    {
        // 原生发布的自定义格式由 WPF 读作流；继续兼容旧版的托管字符串标记。
        var bytes = value switch { MemoryStream stream when stream.Length <= 320 => stream.ToArray(), byte[] data when data.Length <= 320 => data, _ => null };
        if (bytes is not null)
        {
            try { value = new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\0'); }
            catch (DecoderFallbackException) { return "局域网"; }
        }
        return value is string { Length: > 0 and <= 80 } device && device != "received"
            && !string.IsNullOrWhiteSpace(device) && !device.Any(char.IsControl) ? "来自 " + device : "局域网";
    }
    private readonly Dispatcher _dispatcher;
    private readonly LanNode _node;
    private readonly Func<Task<LanClipboardPayload?>> _capture;
    private readonly Func<uint> _sequence;
    private readonly ClipboardLoopGuard _loop = new();
    private readonly DispatcherTimer _timer;
    private HwndSource? _source;
    private bool _sending;
    private bool _dirty;
    private volatile bool _disposed;
    private volatile bool _enabled = true;
    private int _receiveVersion;
    private uint _pendingSequence;
    private string _pendingPeer = "";
    private long _retryUntil;
    private CancellationTokenSource? _publishRequest;
    private readonly HashSet<CancellationTokenSource> _fileRequests = [];

    private void CancelFileRequests()
    {
        foreach (var request in _fileRequests.ToArray()) request.Cancel();
    }
    private CancellationTokenSource? _filePreparation;
    private volatile LanClipboardFileTypes _fileTypes;
    private int _fileVersion;
    public LanClipboardFileTypes FileTypes
    {
        get => _fileTypes;
        set
        {
            if (_fileTypes == value) return;
            Interlocked.Increment(ref _fileVersion);
            _fileTypes = value;
            CancelFileRequests();
        }
    }
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled != value) Interlocked.Increment(ref _receiveVersion);
            _enabled = value;
            if (!value) { _dirty = false; _timer.Stop(); _publishRequest?.Cancel(); CancelFileRequests(); }
            else _loop.Reset();
        }
    }
    public event EventHandler<string>? Notice;

    public LanClipboardSync(Dispatcher dispatcher, LanNode node, Func<Task<LanClipboardPayload?>>? capture = null,
        Func<uint>? sequence = null, bool listen = true)
    {
        _dispatcher = dispatcher;
        _node = node;
        _capture = capture ?? (() => CaptureAsync(Clipboard.GetDataObject(), FileTypes));
        _sequence = sequence ?? GetClipboardSequenceNumber;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background,
            async (_, _) => { _timer!.Stop(); await PublishAsync(); }, dispatcher);
        _timer.Stop();
        _source = new HwndSource(new HwndSourceParameters("ScreenTranslate LAN clipboard")
        { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 });
        _source.AddHook(WndProc);
        if (listen && !AddClipboardFormatListener(_source.Handle))
        {
            _source.Dispose(); _source = null;
            throw new InvalidOperationException("无法监听系统剪贴板，请重新打开局域网功能。");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x031D) NotifyClipboardChanged();
        return IntPtr.Zero;
    }

    internal void NotifyClipboardChanged()
    {
        if (!_disposed && Enabled && _node.IsConnected)
        {
            var sequence = _sequence();
            if (_pendingPeer.Length > 0 && sequence == _pendingSequence) return;
            _pendingSequence = sequence; _pendingPeer = _node.ClipboardPeerKey;
            Interlocked.Exchange(ref _filePreparation, null)?.Cancel();
            _retryUntil = Environment.TickCount64 + 20_000;
            _dirty = true; _timer.Stop(); _timer.Start();
        }
    }

    private async Task PublishAsync()
    {
        if (_sending || _disposed) return;
        _sending = true;
        using var request = new CancellationTokenSource();
        _publishRequest = request;
        try
        {
            while (_dirty && !_disposed && Enabled && !request.IsCancellationRequested)
            {
                _dirty = false;
                await PublishCurrentAsync(_pendingSequence, _pendingPeer, _retryUntil, request.Token);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _loop.Reset(); }
        catch (Exception ex)
        {
            _loop.Reset();
            if (!_disposed) _node.ReportPreparationFailure(SyncKind.Clipboard, ex);
            if (!_disposed) Notice?.Invoke(this, "剪贴板同步失败，请检查连接；本机复制不受影响。");
        }
        finally
        {
            _sending = false; _publishRequest = null;
            if (_dirty && !_disposed && Enabled) { _timer.Stop(); _timer.Start(); }
        }
    }

    private async Task PublishCurrentAsync(uint sequence, string peer, long retryUntil, CancellationToken token)
    {
        bool Latest() => !_disposed && Enabled && !token.IsCancellationRequested
            && sequence == _sequence() && sequence == _pendingSequence && peer == _pendingPeer;
        bool Current() => Latest() && Environment.TickCount64 < retryUntil;
        Exception? failure = null;
        var attempt = 0;
        while (Current())
        {
            try
            {
                if (!_node.IsConnected) throw new IOException("等待原设备恢复连接。");
                if (_node.ClipboardPeerKey != peer)
                {
                    Notice?.Invoke(this, "接收设备已变化，已取消上一次复制的同步。");
                    return;
                }
                LanClipboardPayload? payload;
                var connection = _node.ConnectionVersion;
                try { payload = await _capture(); }
                finally
                {
                    // 延迟渲染可能改变序号却没有新通知；沿用本次预算重读，避免无限续期。
                    var renderedSequence = _sequence();
                    if (!_disposed && Enabled && renderedSequence != sequence && _pendingSequence == sequence
                        && _node.IsConnected && _node.ConnectionVersion == connection && _node.ClipboardPeerKey == peer)
                    { _pendingSequence = renderedSequence; _dirty = true; }
                }
                if (!Current() || _node.ClipboardPeerKey != peer) continue;
                if (payload is null) return;
                if (payload.Files is { } files)
                {
                    _ = PublishFilesAsync(files, Latest, peer, _node.ConnectionVersion);
                    return;
                }
                payload = payload with { Sequence = sequence };
                if (!_loop.ShouldSend(payload, _node.ConnectionVersion)) return;
                Notice?.Invoke(this, payload.Kind == "text" ? "正在同步新复制的文本…" : "正在同步新复制的图片…");
                if (await _node.SendClipboardAsync(payload, token, () => Current() && _node.ClipboardPeerKey == peer))
                {
                    Notice?.Invoke(this, payload.Kind == "text" ? "新复制的文本已同步。" : "新复制的图片已同步。");
                    return;
                }
                throw new IOException("对方尚未接收剪贴板内容。");
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException)
            {
                if (!Latest() || _node.ClipboardPeerKey != peer) return;
                _loop.Reset(); _node.ReportPreparationFailure(SyncKind.Clipboard, ex);
                Notice?.Invoke(this, "剪贴板内容格式或大小不符合要求，未同步。");
                return;
            }
            catch (Exception ex) when (ex is ExternalException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                _loop.Reset(); failure = ex;
                if (!Latest()) return;
                if (!Current()) break;
                Notice?.Invoke(this, "本次复制暂未同步，正在自动重试…");
            }
            await Task.Delay(Math.Min(1000, 100 * (1 << Math.Min(attempt++, 4))), token);
        }
        if (Latest())
        {
            _node.ReportPreparationFailure(SyncKind.Clipboard, failure ?? new TimeoutException());
            Notice?.Invoke(this, "本次复制未同步，自动重试已结束；请检查连接或重新复制。");
        }
    }

    private async Task PublishFilesAsync(string[] paths, Func<bool> latest, string peer, long connection)
    {
        // 新复制仅替换准备中的批次，不能中止已进入文件通道的大文件或暂停任务。
        using var request = new CancellationTokenSource();
        _fileRequests.Add(request);
        Volatile.Write(ref _filePreparation, request);
        bool SameConnection() => !request.IsCancellationRequested && Enabled && !_disposed
            && _node.ConnectionVersion == connection && _node.ClipboardPeerKey == peer;
        // 取得文件发送门后，传输沿用现有的分块确认与取消规则。
        bool BeginSending() => latest() && SameConnection()
            && ReferenceEquals(Interlocked.CompareExchange(ref _filePreparation, null, request), request);
        try
        {
            if (!_node.SupportsClipboardFiles)
            {
                Notice?.Invoke(this, "对方版本不支持复制文件同步。");
                return;
            }
            var types = FileTypes;
            var folders = types.HasFlag(LanClipboardFileTypes.Folders);
            var files = await Task.Run(() => paths.Where(path =>
            {
                request.Token.ThrowIfCancellationRequested();
                return folders && Directory.Exists(path)
                    || LanClipboardFiles.Allows(types, path) && File.Exists(path);
            }).ToArray(), request.Token);
            if (files.Length == 0 || !latest() || !SameConnection()) return;
            Notice?.Invoke(this, "正在同步复制的文件…");
            var accepted = await Task.Run(() => _node.SendClipboardFilesAsync(files, request.Token, BeginSending, folders), request.Token);
            if (SameConnection() && latest())
                Notice?.Invoke(this, accepted ? "对方已同步其启用的文件类型。" : "对方未将文件写入剪贴板，请检查对方设置或同步记录。");
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!SameConnection() || !latest()) return;
            Notice?.Invoke(this, "复制的文件同步失败，请查看同步记录。");
        }
        finally
        {
            Interlocked.CompareExchange(ref _filePreparation, null, request);
            _fileRequests.Remove(request);
        }
    }

    internal LanClipboardFileReception? PrepareFileReception()
    {
        var version = Volatile.Read(ref _receiveVersion);
        var fileVersion = Volatile.Read(ref _fileVersion);
        var types = FileTypes;
        if (types == LanClipboardFileTypes.None || !Enabled || _disposed) return null;
        var connection = _node.ConnectionVersion;
        var sequence = _sequence();
        bool Current() => Enabled && !_disposed && Volatile.Read(ref _receiveVersion) == version
            && Volatile.Read(ref _fileVersion) == fileVersion && FileTypes == types
            && _node.ConnectionVersion == connection;
        return new(types, Current, (paths, origin, token) => LanClipboardWriter.ApplyAsync(
            new("files", [], Origin: origin, Files: paths), null, token, Current, () => _sequence() == sequence));
    }

    internal static async Task<LanClipboardPayload?> CaptureAsync(System.Windows.IDataObject? data, LanClipboardFileTypes fileTypes = LanClipboardFileTypes.None)
    {
        if (data is null) throw new ExternalException("剪贴板尚未就绪。");
        if (data.GetDataPresent(OriginFormat) || data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return null;
        if (data.GetFormats(false).Length == 0) throw new ExternalException("剪贴板尚未就绪。");
        foreach (var format in new[] { "PNG", "image/png" })
        {
            if (!data.GetDataPresent(format, false)) continue;
            var value = data.GetData(format, false);
            byte[] bytes = value switch
            {
                MemoryStream stream when stream.Length <= LanProtocol.MaxClipboard => stream.ToArray(),
                byte[] buffer when buffer.Length <= LanProtocol.MaxClipboard => buffer,
                null => throw new ExternalException("图片尚未就绪。"),
                _ => throw new InvalidDataException("图片格式或大小不符合要求。")
            };
            if (bytes.Length == 0) throw new ExternalException("图片尚未就绪。");
            await Task.Run(() => DecodeImage(bytes));
            return new("image", bytes);
        }
        if (data.GetDataPresent(DataFormats.Bitmap))
        {
            var image = data.GetData(DataFormats.Bitmap) as BitmapSource;
            if (image is null) throw new ExternalException("图片尚未就绪。");
            if ((long)image.PixelWidth * image.PixelHeight > 32 * 1024 * 1024) throw new InvalidDataException("图片过大。");
            var frozen = (BitmapSource)image.GetAsFrozen();
            var bytes = await Task.Run(() => ClipboardHistory.ClipboardContent.EncodeImage(frozen));
            if (bytes.Length > LanProtocol.MaxClipboard) throw new InvalidDataException("图片超过同步大小上限。");
            return new("image", bytes);
        }
        if (fileTypes != LanClipboardFileTypes.None && data.GetDataPresent(DataFormats.FileDrop, false))
        {
            var paths = LanClipboardFiles.ReadPaths(data, fileTypes);
            return paths.Length == 0 ? null : new("files", [], Files: paths);
        }
        if (data.GetDataPresent(DataFormats.FileDrop) || !data.GetDataPresent(DataFormats.UnicodeText)) return null;
        var text = data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrEmpty(text)) return null;
        if (Encoding.UTF8.GetByteCount(text) > LanProtocol.MaxClipboard) throw new InvalidDataException("文本过大。");
        return new("text", Encoding.UTF8.GetBytes(text));
    }

    public async Task ApplyAsync(LanClipboardPayload payload, CancellationToken token)
    {
        if (_disposed || !Enabled) throw new InvalidOperationException("自动同步已暂停。");
        var version = Volatile.Read(ref _receiveVersion);
        var connection = _node.ConnectionVersion;
        payload = payload with { Origin = payload.Origin.Length == 0 ? _node.PeerName : payload.Origin };
        var image = payload.Kind == "image" ? await Task.Run(() => DecodeImage(payload.Bytes), token).ConfigureAwait(false) : null;
        await LanClipboardWriter.ApplyAsync(payload, image, token,
            () => !_disposed && Enabled && version == Volatile.Read(ref _receiveVersion) && connection == _node.ConnectionVersion).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() => _loop.Received(payload, connection), DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
    }

    internal static BitmapSource DecodeImage(byte[] bytes)
    {
        if (bytes.Length > LanProtocol.MaxClipboard) throw new InvalidDataException("对方图片过大。");
        using var stream = new MemoryStream(bytes, false);
        // 协议只发送单帧 PNG。不能用通用解码器只检查首帧后加载所有 TIFF/GIF 帧。
        var metadata = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (metadata.Frames.Count != 1
            || (long)metadata.Frames[0].PixelWidth * metadata.Frames[0].PixelHeight > 32 * 1024 * 1024)
            throw new InvalidDataException("对方图片过大或格式无效。");
        stream.Position = 0;
        var image = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        image.Freeze();
        return image;
    }

    public void Dispose()
    {
        _disposed = true; _dirty = false; _timer.Stop(); _publishRequest?.Cancel(); CancelFileRequests();
        if (_source is null) return;
        RemoveClipboardFormatListener(_source.Handle);
        _source.RemoveHook(WndProc); _source.Dispose(); _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}
