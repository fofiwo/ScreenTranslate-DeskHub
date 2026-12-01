using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using OverTranslate.Models;
using OverTranslate.Services.ClipboardHistory;
using OverTranslate.Views.ClipboardHistory;
using Xunit;

namespace OverTranslate.Tests;

public sealed partial class ScreenTranslateShellTests
{
    private static void VerifyClipboardWriteUnderContention()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-contention-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        var record = store.Add(new() { Text = "DeskHub benchmark 测试文本 " + new string('x', 10_000) });
        var window = new ClipboardHistoryWindow(store, settings: new AppSettings(), saveSettings: () => true)
        { Left = -10000, Top = -10000, ShowActivated = false };
        window.SetWindowPinned(true);
        using var held = new ManualResetEventSlim();
        var opened = false;
        var released = 0;
        var holder = new Thread(() =>
        {
            for (var attempt = 0; attempt < 40 && !opened; attempt++)
            {
                opened = RecopyOpenClipboard(IntPtr.Zero);
                if (!opened) Thread.Sleep(5);
            }
            held.Set();
            if (!opened) return;
            try { Thread.Sleep(700); }
            finally { RecopyCloseClipboard(); Interlocked.Exchange(ref released, 1); }
        });
        try
        {
            window.Show();
            PumpUntil(() => !window.IsRefreshing && window.SelectedRecord?.Id == record.Id);
            holder.Start();
            Assert.True(held.Wait(TimeSpan.FromSeconds(3)) && opened);
            var copy = window.CopySelectedAsync();
            var responsive = ObserveUiWhileClipboardIsHeld();
            async Task<bool> ObserveUiWhileClipboardIsHeld()
            {
                await Task.Delay(150);
                return Volatile.Read(ref released) == 0 && !copy.IsCompleted;
            }

            PumpUntil(() => copy.IsCompleted && responsive.IsCompleted);
            copy.GetAwaiter().GetResult();
            Assert.True(responsive.GetAwaiter().GetResult(), "The dispatcher must still process work while the system clipboard is held.");
            var data = System.Windows.Clipboard.GetDataObject();
            Assert.NotNull(data);
            Assert.Equal(record.Text, data.GetData(System.Windows.DataFormats.UnicodeText));
            Assert.True(data.GetDataPresent(ClipboardContent.HistoryOrigin));
            Assert.Null(ClipboardContent.Capture(data, "fixture"));
        }
        finally
        {
            if (holder.ThreadState != ThreadState.Unstarted) holder.Join();
            window.Close();
            Directory.Delete(folder, true);
        }
    }

    [DllImport("user32.dll", EntryPoint = "OpenClipboard")]
    private static extern bool RecopyOpenClipboard(IntPtr owner);
    [DllImport("user32.dll", EntryPoint = "CloseClipboard")]
    private static extern bool RecopyCloseClipboard();

    private static void VerifyClipboardRecopyPosition()
    {
        var folder = Path.Combine(Path.GetTempPath(), "clipboard-recopy-" + Guid.NewGuid().ToString("N"));
        var store = new ClipboardHistoryStore(folder);
        for (var i = 0; i < 70; i++) store.Add(new() { Text = "recopy fixture " + i });
        var window = new ClipboardHistoryWindow(store, _ => Task.CompletedTask)
        { Left = -10000, Top = -10000, ShowActivated = false };
        window.SetWindowPinned(true);
        try
        {
            window.Show(); PumpUntil(() => !window.IsRefreshing); window.UpdateLayout();
            var list = (ListBox)window.FindName("HistoryList");
            var scroll = Visuals<ScrollViewer>(list).First();
            var target = (ClipboardRecordView)list.Items[60];
            list.SelectedItem = target; list.ScrollIntoView(target); window.UpdateLayout();
            Assert.True(scroll.VerticalOffset > 0);
            var copy = window.CopySelectedAsync(); PumpUntil(() => copy.IsCompleted); copy.GetAwaiter().GetResult();
            Assert.False(window.IsVisible);
            window.ShowPanel(); PumpUntil(() => !window.IsRefreshing); window.UpdateLayout();
            Assert.Equal(target.Record.Id, ((ClipboardRecordView)list.Items[0]).Record.Id);
            PumpUntil(() => scroll.VerticalOffset == 0);
            Assert.Equal(target.Record.Id, window.SelectedRecord!.Id);
        }
        finally { window.Close(); Directory.Delete(folder, true); }
    }
}
