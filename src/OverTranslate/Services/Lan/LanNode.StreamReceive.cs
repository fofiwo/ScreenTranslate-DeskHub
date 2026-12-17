using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;

namespace OverTranslate.Services.Lan;

internal sealed partial class LanNode
{
    // 只有本进程创建、同一配对设备和目录下的暂存区可恢复。磁盘上同名目录不能自行成为断点。
    private sealed record Checkpoint(LanReceiveStage Stage, Guid Lease);
    private static readonly ConcurrentDictionary<string, Checkpoint> Checkpoints = new();

    static LanNode()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var key in Checkpoints.Keys)
                if (Checkpoints.TryRemove(key, out var entry)) entry.Stage.Discard();
        };
    }

    private static async Task ExpireAsync(string key, Checkpoint entry)
    {
        await Task.Delay(TimeSpan.FromHours(24)).ConfigureAwait(false);
        if (((ICollection<KeyValuePair<string, Checkpoint>>)Checkpoints).Remove(new(key, entry))) entry.Stage.Discard();
    }

    private static void EnsureSpace(string folder, long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(folder)!);
        if (drive.AvailableFreeSpace - 16 * 1024 * 1024 < bytes) throw new IOException("接收磁盘空间不足。");
    }

    private async Task ReceiveTreeAsync(Session session, LanHeader offer, string folder, LanClipboardFileReception? clipboard,
        SyncActivity activity, string peer)
    {
        if (!long.TryParse(offer.Origin, NumberStyles.None, CultureInfo.InvariantCulture, out var entries) || entries <= 0)
            throw new InvalidDataException("文件清单无效。");
        var token = session.Closed;
        var key = $"{session.PeerKey}|{folder}|{clipboard?.Types}|{offer.Hash}";
        var retry = Checkpoints.TryRemove(key, out var previous) && Directory.Exists(previous.Stage.Root);
        var stage = retry ? previous!.Stage : new LanReceiveStage(Path.Combine(folder, ".screentranslate-" + Guid.NewGuid().ToString("N")));
        var root = stage.Root;
        var accepted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var meter = new Meter(this, activity);
        var buffer = new byte[BlockSize];
        var utf8 = new UTF8Encoding(false, true);
        FileStream? output = null;
        long count = 0, declared = 0, done = 0, remaining = 0, selected = 0;
        bool keep = false, published = false, cleaned = false;
        async Task CloseFile()
        {
            if (output == null) return;
            await output.DisposeAsync().ConfigureAwait(false);
            output = null;
        }
        async Task Reply(string id, bool ok, long value = 0)
        {
            await session.WriteAsync(new("tree-reply", id, Length: value, Accepted: ok), null, null, token)
                .WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        }
        try
        {
            while (true)
            {
                var frame = await LanProtocol.ReadHeaderAsync(session.FileStream, token)
                    .WaitAsync(TimeSpan.FromSeconds(90), token).ConfigureAwait(false);
                if (!Guid.TryParseExact(frame.Id, "N", out _) || frame.Length is < 0 or > BlockSize)
                    throw new InvalidDataException("分块头无效。");
                var length = (int)frame.Length;
                if (frame.Kind is "tree-item" or "tree-data")
                    await WaitForProgressAsync(session.FileStream.ReadExactlyAsync(buffer.AsMemory(0, length), token).AsTask(),
                        () => session.LastFileRead, TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
                session.Touch();
                long result = 0;
                try
                {
                    if (frame.Kind == "tree-stop")
                    {
                        await CloseFile().ConfigureAwait(false);
                        stage.Discard();
                        cleaned = true;
                        RecordActivity(activity with { State = SyncState.Cancelled, Completed = done });
                        await Reply(frame.Id, true).ConfigureAwait(false);
                        return;
                    }
                    if (clipboard != null && !clipboard.CanApply()) throw new OperationCanceledException("文件同步设置已变化。");
                    switch (frame.Kind)
                    {
                        case "tree-pause":
                            meter.Update(done, count, entries, true);
                            break;
                        case "tree-item":
                        {
                            if (remaining != 0 || ++count > entries ||
                                !long.TryParse(frame.Origin, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var size) || size < -1)
                                throw new InvalidDataException("文件清单不一致。");
                            await CloseFile().ConfigureAwait(false);
                            var relative = utf8.GetString(buffer, 0, length);
                            var parts = relative.Split('/');
                            foreach (var part in parts) LanFiles.ValidateName(part);
                            if (!names.Add(relative) || parts.Length > 1 && !directories.Contains(relative[..relative.LastIndexOf('/')]))
                                throw new InvalidDataException("路径重复或缺少父目录。");
                            if (size < 0) directories.Add(relative);
                            if (size > 0) declared = checked(declared + size);
                            if (declared > offer.Length) throw new InvalidDataException("超过声明大小。");
                            if (clipboard != null && !(parts.Length > 1 || size < 0
                                ? clipboard.Types.HasFlag(LanClipboardFileTypes.Folders)
                                : LanClipboardFiles.Allows(clipboard.Types, relative)))
                            {
                                result = -1;
                                done += Math.Max(size, 0);
                                break;
                            }
                            selected++;
                            if (selected == 1)
                            {
                                if (!retry && clipboard == null) EnsureSpace(folder, offer.Length);
                                stage.EnsureDirectory(root);
                            }
                            var path = root;
                            for (var i = 0; i < parts.Length; i++)
                            {
                                stage.Verify(path);
                                path = Path.Combine(path, parts[i]);
                            }
                            accepted.Add(path, size);
                            if (size < 0) stage.EnsureDirectory(path);
                            else
                            {
                                output = stage.Open(path);
                                var saved = output.Length;
                                if (saved > size) throw new InvalidDataException("暂存文件长度无效。");
                                EnsureSpace(folder, size - saved);
                                remaining = size;
                                result = saved;
                            }
                            meter.Update(done, count, entries);
                            break;
                        }
                        case "tree-check":
                        case "tree-data":
                        {
                            if (output == null || length == 0 || length > remaining) throw new InvalidDataException("分块长度无效。");
                            if (frame.Kind == "tree-check")
                            {
                                if (output.Length - output.Position < length) throw new InvalidDataException("断点无效。");
                                await output.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                                if (LanProtocol.Hash(buffer.AsSpan(0, length)) != frame.Hash)
                                {
                                    output.Position -= length;
                                    output.SetLength(output.Position);
                                    EnsureSpace(folder, remaining);
                                    break;
                                }
                            }
                            else
                            {
                                if (output.Position != output.Length || LanProtocol.Hash(buffer.AsSpan(0, length)) != frame.Hash)
                                    throw new InvalidDataException("分块校验失败。");
                                await output.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                            }
                            remaining -= length;
                            done += length;
                            result = length;
                            meter.Update(done, count, entries, resumed: frame.Kind == "tree-check", bytes: length);
                            break;
                        }
                        case "tree-end":
                        {
                            if (remaining != 0 || count != entries || declared != offer.Length || selected == 0)
                                throw new InvalidDataException("没有可接收内容或清单不完整。");
                            await CloseFile().ConfigureAwait(false);
                            // 首次传输也要核对暂存区，避免夹带未授权内容。
                            {
                                var last = Environment.TickCount64;
                                var actual = 0L;
                                var pending = new Stack<string>();
                                pending.Push(root);
                                while (pending.TryPop(out var parent))
                                {
                                    stage.Verify(parent);
                                    foreach (var path in Directory.EnumerateFileSystemEntries(parent))
                                    {
                                        token.ThrowIfCancellationRequested();
                                        stage.Verify(path);
                                        if (!accepted.TryGetValue(path, out var expectedSize))
                                            throw new InvalidDataException("暂存目录内容已变化。");
                                        if (expectedSize < 0) pending.Push(path);
                                        else if (new FileInfo(path).Length != expectedSize)
                                            throw new InvalidDataException("暂存文件长度已变化。");
                                        actual++;
                                        if (Environment.TickCount64 - last >= 5000)
                                        {
                                            await session.WriteAsync(new("tree-progress", frame.Id), null, null, token).ConfigureAwait(false);
                                            last = Environment.TickCount64;
                                        }
                                    }
                                }
                                if (actual != selected) throw new InvalidDataException("断点目录清单无效。");
                            }
                            var target = Path.Combine(folder, offer.Name);
                            for (long index = 1; Directory.Exists(target) || File.Exists(target); index++)
                                target = Path.Combine(folder, $"{offer.Name} ({index})");
                            if (clipboard != null && !clipboard.CanApply()) throw new OperationCanceledException();
                            token.ThrowIfCancellationRequested();
                            Directory.Move(root, target);
                            published = true;
                            activity = activity with { State = SyncState.Completed, Folder = target, Completed = done };
                            if (clipboard != null)
                            {
                                try
                                {
                                    await clipboard.ApplyAsync(Directory.GetFileSystemEntries(target), peer, token).ConfigureAwait(false);
                                    ClipboardNotice?.Invoke(this, $"已接收来自 {peer} 的文件，可直接粘贴。");
                                }
                                catch
                                {
                                    activity = activity with { Issue = SyncIssue.Clipboard };
                                    ClipboardNotice?.Invoke(this, "文件已保存，可从收件列表打开；本次未写入剪贴板。");
                                }
                            }
                            RecordActivity(activity);
                            Progress?.Invoke(this, new(offer.Name, done, done, "已接收", meter.PayloadBytes, meter.ReusedBytes));
                            await Reply(frame.Id, activity.Issue == SyncIssue.None).ConfigureAwait(false);
                            return;
                        }
                        default: throw new InvalidDataException("未知文件分块。");
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested && !published)
                {
                    await CloseFile().ConfigureAwait(false);
                    // 先结束暂存区操作再回执，避免发送端立即重试或清理时与旧任务争用。
                    stage.Discard();
                    cleaned = true;
                    RecordActivity(activity with { State = SyncState.Failed, Issue = SyncActivityStore.IssueFor(ex), Completed = done });
                    await Reply(frame.Id, false).ConfigureAwait(false);
                    return;
                }
                await Reply(frame.Id, true, result).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            keep = !published;
            throw;
        }
        finally
        {
            await CloseFile().ConfigureAwait(false);
            if (!cleaned && !published && Directory.Exists(root))
            {
                var checkpoint = new Checkpoint(stage, Guid.NewGuid());
                if (keep && Checkpoints.TryAdd(key, checkpoint)) _ = ExpireAsync(key, checkpoint);
                else stage.Discard();
            }
        }
    }
}
