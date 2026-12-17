using System.Net;
using System.Net.Sockets;
using OverTranslate.Services.Lan;
using Xunit;

namespace OverTranslate.Tests;

public sealed class LanStreamingTests
{
    [Fact]
    public async Task Slow_file_progress_survives_idle_windows_but_reverse_traffic_cannot_mask_a_stall()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        await connect;
        using var left = new LanMultiplexStream(client.GetStream());
        using var right = new LanMultiplexStream(server.GetStream());
        var bytes = new byte[8 * LanMultiplexStream.MaxChunk];
        Random.Shared.NextBytes(bytes);
        var received = new byte[bytes.Length];
        var idle = TimeSpan.FromSeconds(1);
        var read = right.Files.ReadExactlyAsync(received.AsMemory(), token).AsTask();
        var watched = LanNode.WaitForProgressAsync(read, () => right.LastFileRead, idle, token);
        // 整批超过一个空闲窗口，每个分块仍在窗口内到达。
        for (var offset = 0; offset < bytes.Length; offset += LanMultiplexStream.MaxChunk)
        {
            await Task.Delay(200, token);
            await left.Files.WriteAsync(bytes.AsMemory(offset, LanMultiplexStream.MaxChunk), token);
        }
        await watched;
        Assert.Equal(bytes, received);

        var lastRead = right.LastFileRead;
        var lastWrite = left.LastFileWrite;
        Assert.True(lastRead > 0 && lastWrite > 0);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stalled = right.Files.ReadExactlyAsync(new byte[1], pending.Token).AsTask();
        var timeout = LanNode.WaitForProgressAsync(stalled, () => right.LastFileRead, idle, token);
        try
        {
            for (var i = 0; i < 6; i++)
            {
                await right.Files.WriteAsync(new byte[] { 1 }, token);
                await left.Files.ReadExactlyAsync(new byte[1], token);
                await left.Clipboard.WriteAsync(new byte[] { 2 }, token);
                await right.Clipboard.ReadExactlyAsync(new byte[1], token);
                await Task.Delay(200, token);
            }
            Assert.Equal(lastRead, right.LastFileRead);
            Assert.Equal(lastWrite, left.LastFileWrite);
            await Assert.ThrowsAsync<TimeoutException>(() => timeout);
        }
        finally
        {
            pending.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled);
        }
    }

    [Fact]
    public void Streaming_offer_above_64_GiB_is_accepted_only_in_new_protocol()
    {
        var offer = new LanHeader("file-offer", Guid.NewGuid().ToString("N"), "large",
            64L * 1024 * 1024 * 1024 + 1, new string('A', 64), Origin: "10001", ClipboardFiles: true, Streaming: true);
        LanProtocol.ValidatePayload(offer);
        Assert.Throws<InvalidDataException>(() => LanProtocol.ValidatePayload(offer with { Streaming = false }));
        Assert.Throws<InvalidDataException>(() => LanProtocol.ValidatePayload(offer with { Name = "../invalid" }));
    }

    [Fact]
    public async Task Replaced_checkpoint_cannot_be_opened_or_cleaned_as_an_owned_file()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var stage = new LanReceiveStage(Path.Combine(root.FullName, "stage"));
            stage.EnsureDirectory(stage.Root);
            var name = Path.Combine(stage.Root, "part");
            await using (var stream = stage.Open(name)) stream.WriteByte(1);
            File.Move(name, Path.Combine(root.FullName, "original"));
            File.WriteAllText(name, "replacement");
            Assert.Throws<InvalidDataException>(() => stage.Open(name));
            stage.Discard();
            Assert.Equal("replacement", File.ReadAllText(name));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Auto_batch_can_be_cancelled_in_preparation_by_id()
    {
        var root = Directory.CreateTempSubdirectory();
        await using var host = new LanNode("receiver", () => root.FullName);
        await using var client = new LanNode("sender", () => root.FullName);
        try
        {
            host.ConfirmPairAsync = (_, _) => Task.FromResult(true);
            await host.ListenAsync(IPAddress.Loopback, 0);
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            var path = Path.Combine(root.FullName, "fixture.txt");
            File.WriteAllText(path, "payload");
            var store = client.Activities = new SyncActivityStore(Path.Combine(root.FullName, "test.json"));
            store.Changed += (_, _) =>
            {
                if (store.Snapshot().FirstOrDefault() is { State: SyncState.Preparing } entry)
                    client.CancelStream(entry.Id);
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.SendClipboardFilesAsync([path], default, () => true));
            Assert.Equal(SyncState.Cancelled, Assert.Single(store.Snapshot()).State);
            Assert.True(client.IsConnected);
        }
        finally { root.Delete(true); }
    }

    // 大容量实传仅显式启用，常规回归始终保留原有用例和超时。
    public static IEnumerable<object[]> TransferSizes()
    {
        yield return [256L * 1024 * 1024 + 1];
        if (Environment.GetEnvironmentVariable("DESKHUB_LAN_LARGE_TEST") == "1")
            yield return [64L * 1024 * 1024 * 1024 + 1];
    }

    [Theory]
    [MemberData(nameof(TransferSizes))]
    public async Task Clipboard_tree_streams_beyond_old_size_depth_and_filename_limits(long length)
    {
        var root = Directory.CreateTempSubdirectory();
        await using var host = new LanNode("large-host", () => Path.Combine(root.FullName, "receive"));
        await using var client = new LanNode("large-client", () => root.FullName);
        try
        {
            host.ConfirmPairAsync = (_, _) => Task.FromResult(true);
            string? received = null;
            host.PrepareClipboardFiles = () => new(LanClipboardFileTypes.Folders, () => true, (paths, _, _) =>
            {
                received = Assert.Single(paths);
                return Task.CompletedTask;
            });
            await host.ListenAsync(IPAddress.Loopback, 0);
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            var source = Path.Combine(root.FullName, "src");
            var nested = Path.Combine(Enumerable.Repeat("d", 66).ToArray());
            Directory.CreateDirectory(Path.Combine(source, nested));
            var relative = Path.Combine(nested, new string('a', 201) + ".bin");
            var large = length > uint.MaxValue;
            if (large) Assert.True(new DriveInfo(root.Root.FullName).AvailableFreeSpace > 2 * length + 1024L * 1024 * 1024);
            LanProgress? receipt = null;
            host.Progress += (_, p) => { if (p.Phase == "已接收") receipt = p; };
            using (var stream = File.Create(Path.Combine(source, relative)))
            {
                stream.WriteByte(11);
                stream.Position = length / 2;
                stream.WriteByte(53);
                stream.Position = length - 1;
                stream.WriteByte(71);
            }
            Assert.True(await client.SendClipboardFilesAsync([source], default, () => true, folders: true)
                .WaitAsync(TimeSpan.FromMinutes(large ? 90 : 3)));
            Assert.NotNull(receipt);
            Assert.Equal(length, receipt.PayloadBytes);
            using var result = File.OpenRead(Path.Combine(received!, relative));
            Assert.Equal(length, result.Length);
            Assert.Equal(11, result.ReadByte());
            result.Position = length / 2;
            Assert.Equal(53, result.ReadByte());
            result.Position = length - 1;
            Assert.Equal(71, result.ReadByte());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Extra_local_files_are_neither_published_nor_deleted(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory();
        var folder = Path.Combine(root.FullName, "incoming");
        await using var host = new LanNode("receiver", () => folder);
        await using var client = new LanNode("sender", () => root.FullName);
        using var stop = new CancellationTokenSource();
        try
        {
            host.ConfirmPairAsync = (_, _) => Task.FromResult(true);
            host.ConfirmFilesAsync = (_, _) => Task.FromResult<string?>(folder);
            await host.ListenAsync(IPAddress.Loopback, 0);
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            var source = Path.Combine(root.FullName, "one.bin");
            File.WriteAllText(source, "data");
            string? extra = null;
            client.Progress += (_, p) =>
            {
                if (extra != null || p.Completed == 0) return;
                extra = Path.Combine(Assert.Single(Directory.GetDirectories(folder)), "local-only.txt");
                File.WriteAllText(extra, "unrelated");
                if (cancel) stop.Cancel();
            };
            var sending = client.SendBundleAsync([source], stop.Token);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            else Assert.False(await sending);
            Assert.NotNull(extra);
            Assert.True(File.Exists(extra));
            Assert.Equal("unrelated", File.ReadAllText(extra));
            Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(extra)!));
            Assert.Empty(Directory.GetDirectories(folder, "接收文件*"));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_reuses_verified_blocks_on_retry(bool corrupt)
    {
        var root = Directory.CreateTempSubdirectory();
        await using var host = new LanNode("resume-host", () => root.FullName);
        await using var client = new LanNode("resume-client", () => root.FullName);
        try
        {
            var folder = Path.Combine(root.FullName, "received");
            host.ConfirmPairAsync = (_, _) => Task.FromResult(true);
            host.ConfirmFilesAsync = (_, _) => Task.FromResult<string?>(folder);
            await host.ListenAsync(IPAddress.Loopback, 0);
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            var file = Path.Combine(root.FullName, "fixture.bin");
            var bytes = new byte[3 * 1024 * 1024 + 17];
            Random.Shared.NextBytes(bytes);
            File.WriteAllBytes(file, bytes);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LanProgress? receipt = null;
            host.Progress += (_, p) => { if (p.Phase == "已接收") receipt = p; };
            client.Progress += (_, p) =>
            {
                if (p.Completed > 0 && !first.Task.IsCompleted)
                {
                    client.ToggleFilePause();
                    first.TrySetResult();
                }
            };
            // IsConnected 在会话开始取消时已变为 false，等到接收循环释放文件并登记断点。
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Changed += (_, _) =>
            {
                if (!host.IsConnected && host.PeerName.Length == 0) disconnected.TrySetResult();
            };
            var sending = client.SendBundleAsync([file]);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await client.StopAsync();
            var failure = await Record.ExceptionAsync(() => sending);
            Assert.True(failure is IOException or OperationCanceledException or ObjectDisposedException);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(host.IsConnected);
            if (corrupt)
            {
                var partial = Assert.Single(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
                using var damaged = File.OpenWrite(partial);
                damaged.WriteByte((byte)(bytes[0] ^ 1));
            }
            Assert.StartsWith(".screentranslate-", Path.GetFileName(Assert.Single(Directory.GetDirectories(folder))));
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            Assert.True(await client.SendBundleAsync([file]).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.NotNull(receipt);
            Assert.Equal(corrupt ? 0 : 1024 * 1024, receipt.ReusedBytes);
            Assert.Equal(bytes.Length - receipt.ReusedBytes, receipt.PayloadBytes);
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "*", SearchOption.AllDirectories))));
            Assert.Single(Directory.GetDirectories(folder));
        }
        finally { root.Delete(true); }
    }

    public static IEnumerable<object[]> SelectionCounts()
    {
        yield return [101];
        if (Environment.GetEnvironmentVariable("DESKHUB_LAN_LARGE_TEST") == "1") yield return [10001];
    }

    [Theory]
    [MemberData(nameof(SelectionCounts))]
    public async Task Large_selection_pauses_then_resumes_without_archive(int count)
    {
        var root = Directory.CreateTempSubdirectory();
        await using var host = new LanNode("host", () => root.FullName);
        await using var client = new LanNode("client", () => root.FullName);
        try
        {
            host.ConfirmPairAsync = (_, _) => Task.FromResult(true);
            host.ConfirmFilesAsync = (_, _) => Task.FromResult<string?>(Path.Combine(root.FullName, "received"));
            await host.ListenAsync(IPAddress.Loopback, 0);
            await client.ConnectAsync(IPAddress.Loopback, host.Port, host.PairCode);
            var source = Directory.CreateDirectory(Path.Combine(root.FullName, "batch")).FullName;
            var paths = Enumerable.Range(0, count).Select(i => Path.Combine(source, $"{i}.txt")).ToArray();
            foreach (var path in paths) File.WriteAllText(path, "example");
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Progress += (_, p) =>
            {
                if (p.Phase == "发送中" && p.Completed > 0 && !paused.Task.IsCompleted)
                {
                    client.ToggleFilePause();
                    paused.TrySetResult();
                }
            };
            var transfer = client.SendBundleAsync(count > 10000 ? [source] : paths);
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(250);
            Assert.False(transfer.IsCompleted);
            Assert.True(client.FilePaused);
            client.ToggleFilePause();
            Assert.True(await transfer.WaitAsync(TimeSpan.FromSeconds(count > 10000 ? 600 : 30)));
            var files = Directory.GetFiles(Path.Combine(root.FullName, "received"), "*", SearchOption.AllDirectories);
            Assert.Equal(count, files.Length);
            Assert.All(files, file => Assert.Equal("example", File.ReadAllText(file)));
        }
        finally { root.Delete(true); }
    }
}
