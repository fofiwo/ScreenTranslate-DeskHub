using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OverTranslate.Services.Lan;

internal sealed partial class LanNode
{
    private const int BlockSize = 1024 * 1024;
    private sealed record Item(string Source, string Relative, long Size, long Stamp);
    private sealed class Transfer(string id, bool clipboard)
    {
        public string Id => id;
        public bool Manual => !clipboard;
        public volatile bool Paused;
        public volatile bool Committing;
    }

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new();
    private volatile Transfer? _sending;
    internal bool ManualCommitting => _sending is { Manual: true, Committing: true };
    internal bool CanCancel(string id) => _requests.ContainsKey(id);
    internal bool FilePaused => _sending?.Paused == true;
    internal bool ManualStreaming => _sending is { Manual: true, Committing: false };
    internal bool CanControl(string id) => _sending is { Committing: false } active && active.Id == id;
    internal bool ToggleFilePause(string? id = null)
    {
        var active = _sending;
        if (active is null || active.Committing || (id == null ? !active.Manual : active.Id != id)) return false;
        return active.Paused = !active.Paused;
    }
    internal void CancelStream(string id)
    {
        if (!_requests.TryGetValue(id, out var request)) return;
        try { request.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static IEnumerable<string> Children(string source, CancellationToken token)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            yield return child;
        }
    }

    private static (List<Item> Items, long Total, string Fingerprint) Plan(string[] paths, bool allowFolders, CancellationToken token)
    {
        if (paths.Length == 0) throw new InvalidDataException("请选择文件或文件夹。");
        var pending = new Stack<(string Source, string Relative)>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            pending.Push((full, Path.GetFileName(full)));
        }
        var items = new List<Item>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            var (source, relative) = current;
            LanFiles.ValidateName(Path.GetFileName(source));
            if (!names.Add(relative)) throw new InvalidDataException("存在重复路径。");
            var attributes = File.GetAttributes(source);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("不支持链接或目录联接。");
            var dir = attributes.HasFlag(FileAttributes.Directory);
            if (dir && string.IsNullOrEmpty(relative)) throw new InvalidDataException("不支持发送整个磁盘。");
            if (dir && !allowFolders) throw new InvalidDataException("未开启文件夹同步。");
            var size = dir ? -1 : new FileInfo(source).Length;
            var stamp = File.GetLastWriteTimeUtc(source).Ticks;
            items.Add(new(source, relative, size, stamp));
            hash.AppendData(Encoding.UTF8.GetBytes($"{source}\0{size}\0{stamp}\0"));
            if (!dir) total = checked(total + size);
            else foreach (var child in Children(source, token).OrderDescending(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                pending.Push((child, relative + "/" + Path.GetFileName(child)));
            }
        }
        return (items, total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private sealed class Meter(LanNode node, SyncActivity activity)
    {
        private long _last, _start = Environment.TickCount64, _pausedAt, _pausedTime;
        public long PayloadBytes { get; private set; }
        public long ReusedBytes { get; private set; }

        public void Update(long done, long count, long entries, bool paused = false, bool resumed = false, int bytes = 0)
        {
            if (resumed) ReusedBytes += bytes;
            else PayloadBytes += bytes;
            var now = Environment.TickCount64;
            var changed = paused != (_pausedAt != 0);
            if (changed && paused) _pausedAt = now;
            if (changed && !paused) { _pausedTime += now - _pausedAt; _pausedAt = 0; }
            if (!changed && now - _last < 180 && (done != activity.Total || count != entries)) return;
            _last = now;
            var rate = PayloadBytes * 1000d / Math.Max(1, now - _start - _pausedTime);
            var detail = $"{count:N0}/{entries:N0} 项 · 已传 {PayloadBytes:N0} 字节" +
                (ReusedBytes == 0 ? "" : $" · 复用 {ReusedBytes:N0} 字节") +
                (paused ? " · 已暂停" : resumed ? " · 校验断点" :
                $" · {rate / 1048576:N2} MiB/s" + (rate > 0 ? $" · 剩余约 {Math.Ceiling((activity.Total - done) / rate):N0} 秒" : ""));
            node.RecordActivity(activity with { State = SyncState.Running, Completed = done, Detail = detail });
            node.Progress?.Invoke(node, new(activity.Name + " · " + detail, done, activity.Total,
                activity.Incoming ? "接收中" : "发送中", PayloadBytes, ReusedBytes));
        }
    }

    private async Task<bool> SendTreeAsync(Session session, string[] paths, SyncActivity activity, bool clipboard,
        bool folders, Func<bool>? canSend, CancellationToken token)
    {
        var (items, total, fingerprint) = await Task.Run(() => Plan(paths, !clipboard || folders, token), token).ConfigureAwait(false);
        await session.FileSendGate.WaitAsync(token).ConfigureAwait(false);

        var active = new Transfer(activity.Id, clipboard);
        var opened = false;
        activity = activity with { Name = Path.GetFileNameWithoutExtension(activity.Name), Total = total, ClipboardKind = clipboard ? "files" : "" };
        Meter meter;
        long done = 0, count = 0;
        async Task<long> Exchange(string kind, byte[]? data = null, int length = 0, string hash = "", string size = "")
        {
            var reply = new TaskCompletionSource<LanHeader>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.TreeReply = reply;
            var id = Guid.NewGuid().ToString("N");
            try
            {
                session.TreeRequest = id;
                using var body = data == null ? null : new MemoryStream(data, 0, length, false, true);
                var write = session.WriteAsync(new(kind, id, Length: length, Hash: hash, Origin: size), body, null, session.Closed, 1);
                await WaitForProgressAsync(write, () => session.LastFileWrite, TimeSpan.FromMinutes(1), session.Closed).ConfigureAwait(false);
                Interlocked.Exchange(ref session.TreeTick, Environment.TickCount64);
                var result = await WaitForReceiptAsync(reply.Task, () => Interlocked.Read(ref session.TreeTick),
                    TimeSpan.FromMinutes(1), session.Closed).ConfigureAwait(false);
                if (result.Id != id) throw new InvalidDataException("传输确认不匹配。");
                if (!result.Accepted) { opened = false; return -2; }
                return result.Length;
            }
            catch { session.Dispose(); throw; }
            finally { session.TreeReply = null; session.TreeRequest = null; }
        }
        async Task Check()
        {
            token.ThrowIfCancellationRequested();
            var tick = 0;
            while (active.Paused)
            {
                if (tick++ % 50 == 0)
                {
                    meter.Update(done, count, items.Count, true);
                    if (await Exchange("tree-pause").ConfigureAwait(false) < 0) throw new IOException("接收方已停止。");
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        try
        {
            if (canSend != null && !canSend()) { RecordActivity(activity with { State = SyncState.Cancelled }); return false; }
            _sending = active;
            RecordActivity(activity with { State = SyncState.Waiting });
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Pending[activity.Id] = answer;
            try
            {
                await session.WriteAsync(new("file-offer", activity.Id, activity.Name, total, fingerprint,
                    Origin: items.Count.ToString(CultureInfo.InvariantCulture), ClipboardFiles: clipboard, Streaming: true),
                    null, null, session.Closed, 1).ConfigureAwait(false);
                try { opened = await answer.Task.WaitAsync(TimeSpan.FromMinutes(6), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!session.Closed.IsCancellationRequested)
                {
                    await session.WriteAsync(new("file-cancel", activity.Id), null, null, session.Closed).ConfigureAwait(false);
                    opened = await answer.Task.WaitAsync(TimeSpan.FromSeconds(30), session.Closed).ConfigureAwait(false);
                }
            }
            catch { session.Dispose(); throw; }
            finally { session.Pending.TryRemove(activity.Id, out _); }
            token.ThrowIfCancellationRequested();
            if (!opened) { RecordActivity(activity with { State = SyncState.Rejected }); return false; }
            meter = new Meter(this, activity);
            RecordActivity(activity with { State = SyncState.Running });
            var buffer = new byte[BlockSize];
            foreach (var item in items)
            {
                await Check().ConfigureAwait(false);
                var path = Encoding.UTF8.GetBytes(item.Relative);
                if (path.Length > BlockSize) throw new PathTooLongException();
                var saved = await Exchange("tree-item", path, path.Length, size: item.Size.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                if (saved < -1 || saved > Math.Max(0, item.Size)) throw new IOException("接收方无法保存文件。");
                if (saved >= 0 && item.Size >= 0)
                {
                    // 扫描与打开之间目录可能被替换为联接，重新检查选中根以内的每一级。
                    var current = item.Source;
                    foreach (var _ in item.Relative.Split('/'))
                    {
                        if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("源路径已变化。");
                        current = Path.GetDirectoryName(current)!;
                    }
                    await using var file = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                    if (file.Length != item.Size || File.GetLastWriteTimeUtc(item.Source).Ticks != item.Stamp) throw new IOException("源文件已变化。");
                    while (file.Position < file.Length)
                    {
                        await Check().ConfigureAwait(false);
                        var verify = file.Position < saved;
                        var length = (int)Math.Min(BlockSize, (verify ? saved : file.Length) - file.Position);
                        await file.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                        var digest = LanProtocol.Hash(buffer.AsSpan(0, length));
                        if (verify && await Exchange("tree-check", length: length, hash: digest).ConfigureAwait(false) != length)
                        {
                            if (!opened) throw new IOException("断点校验失败。");
                            saved = 0;
                            verify = false;
                        }
                        if (!verify && await Exchange("tree-data", buffer, length, digest).ConfigureAwait(false) != length)
                            throw new IOException("接收方写入或校验失败。");
                        done += length;
                        meter.Update(done, count, items.Count, resumed: verify, bytes: length);
                    }
                }
                else if (item.Size > 0) done += item.Size;
                count++;
                meter.Update(done, count, items.Count);
            }
            await Check().ConfigureAwait(false);
            active.Committing = true;
            _requests.TryRemove(activity.Id, out _);
            token.ThrowIfCancellationRequested();
            RecordActivity(activity with { State = SyncState.Confirming, Completed = total });
            Progress?.Invoke(this, new(activity.Name, total, total, "等待保存"));
            var ok = await Exchange("tree-end").ConfigureAwait(false) >= 0;
            opened = false;
            RecordActivity(activity with { State = ok ? SyncState.Completed : SyncState.Rejected, Completed = total });
            if (ok) Progress?.Invoke(this, new(activity.Name, total, total, "已送达", meter.PayloadBytes, meter.ReusedBytes));
            return ok;
        }
        finally
        {
            try { if (opened && !session.Closed.IsCancellationRequested) await Exchange("tree-stop").ConfigureAwait(false); }
            finally
            {
                Interlocked.CompareExchange(ref _sending, null, active);
                session.FileSendGate.Release();
            }
        }
    }
}
