using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views;
using OverTranslate.Views.Capture;
using Xunit;

namespace OverTranslate.Tests;

public sealed partial class ScreenTranslateShellTests
{
    private static void VerifyOcrSelectionDismissal()
    {
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        var url = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var request = listener.GetContextAsync();

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var settings = SettingsService.Instance.Current;
        var savedOcr = settings.Ocr;
        var savedLiveOverlay = settings.LiveCaptureOverlay;
        var main = new MainWindow();
        var capture = new ScreenCaptureWindow(new System.Drawing.Bitmap(240, 180), new System.Drawing.Rectangle(0, 0, 240, 180));
        var closed = false;
        capture.Closed += (_, _) => closed = true;
        try
        {
            settings.Ocr = new OcrProviderSettings { Provider = OcrProviderKind.Http, Endpoint = url };
            settings.LiveCaptureOverlay = false;
            typeof(MainWindow).GetField("_captureWindow", flags)!.SetValue(main, capture);
            capture.Show();

            typeof(ScreenCaptureWindow).GetMethod("BeginSelection", flags)!.Invoke(capture, [new Point(20, 20)]);
            typeof(ScreenCaptureWindow).GetMethod("EndSelection", flags)!.Invoke(capture, [new Point(120, 80)]);
            var selected = capture.WaitForSelectionAsync();
            Assert.True(selected.IsCompletedSuccessfully && selected.Result);
            var extraction = (Task)typeof(MainWindow).GetMethod("ExtractSelectedTextAsync", flags)!.Invoke(main, [capture])!;
            PumpUntil(() => request.IsCompleted);
            using var response = request.GetAwaiter().GetResult().Response;
            Assert.False(extraction.IsCompleted);
            Assert.False(capture.IsVisible, "独立 OCR 第一次框选完成后应立即收起框选窗口。");

            var payload = Encoding.UTF8.GetBytes("""{"blocks":[]}""");
            response.ContentType = "application/json";
            response.ContentLength64 = payload.Length;
            response.Close(payload, willBlock: true);
            PumpUntil(() => extraction.IsCompleted);
            extraction.GetAwaiter().GetResult();
            Assert.True(closed);
        }
        finally
        {
            settings.Ocr = savedOcr;
            settings.LiveCaptureOverlay = savedLiveOverlay;
            if (!closed) main.ForceCloseOverlays();
            // 测试窗口的关闭不能触发整个 WPF 测试进程的退出流程。
            typeof(MainWindow).GetField("_exitingApplication", flags)!.SetValue(main, true);
            main.Close();
        }
    }
}
