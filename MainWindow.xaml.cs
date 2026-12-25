using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Kestrel.Agent;
using Kestrel.Chrono;
using Kestrel.Config;
using Kestrel.Documents;
using Kestrel.Hardware;
using Kestrel.Host;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Microsoft.Web.WebView2.Core;

namespace Kestrel;

public partial class MainWindow : Window
{
    private readonly LoadedConfig _config;
    private readonly KestrelRuntimeHost _runtime;
    private readonly WebViewTelemetryBus _telemetryBus;
    private readonly AgentMemoryModule _memory;
    private readonly AgentLoopEngine _loop;
    private readonly SleepController _chrono;
    private readonly SerialNodeManager _serial;
    private readonly OpticsService _optics;
    private readonly DocumentRenderService _docRenderer;
    private Microsoft.Web.WebView2.Wpf.WebView2? _printView;

    public MainWindow(
        LoadedConfig config,
        KestrelRuntimeHost runtime,
        WebViewTelemetryBus telemetryBus,
        AgentMemoryModule memory,
        AgentLoopEngine loop,
        SleepController chrono,
        SerialNodeManager serial,
        OpticsService optics,
        DocumentRenderService docRenderer)
    {
        _config = config;
        _runtime = runtime;
        _telemetryBus = telemetryBus;
        _memory = memory;
        _loop = loop;
        _chrono = chrono;
        _serial = serial;
        _optics = optics;
        _docRenderer = docRenderer;

        InitializeComponent();

        var callsign = string.IsNullOrWhiteSpace(_config.Options.System.Callsign)
            ? "KESTREL"
            : _config.Options.System.Callsign.Trim();
        Title = $"{callsign} // {_config.SandboxRootPath}";

        Loaded += async (_, _) => await InitializeFaceAsync();
        Closed += (_, _) =>
        {
            _docRenderer.DetachWebView();
            _printView?.Dispose();
            _telemetryBus.DetachSink();
            _runtime.Dispose();
        };
    }

    private async Task InitializeFaceAsync()
    {
        var webViewUserDataDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kestrel",
            "WebView2",
            App.ComputeAgentHash(_config.SandboxRootPath));
        System.IO.Directory.CreateDirectory(webViewUserDataDir);

        var webViewEnv = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewUserDataDir);
        await TelemetryView.EnsureCoreWebView2Async(webViewEnv);

        _printView = new Microsoft.Web.WebView2.Wpf.WebView2
        {
            Width = 0,
            Height = 0,
            IsHitTestVisible = false,
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        if (Content is System.Windows.Controls.Panel rootPanel)
        {
            rootPanel.Children.Insert(0, _printView);
        }

        await _printView.EnsureCoreWebView2Async(webViewEnv);
        _docRenderer.AttachWebView(Dispatcher, _printView, webViewEnv);

        var webUiDir = System.IO.Path.Combine(AppContext.BaseDirectory, "WebUI");
        TelemetryView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "kestrel.ui",
            webUiDir,
            CoreWebView2HostResourceAccessKind.Allow);

        TelemetryView.CoreWebView2.AddHostObjectToScript("kestrelBridge", new UiHostBridge(this));
        TelemetryView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            _telemetryBus.AttachSink(json => Dispatcher.InvokeAsync(() =>
            {
                if (TelemetryView.CoreWebView2 is null) return;
                TelemetryView.CoreWebView2.PostWebMessageAsJson(json);
            }));
        };

        TelemetryView.CoreWebView2.Navigate("https://kestrel.ui/index.html");

        // Start runtime after navigation setup; any events emitted before NavigationCompleted
        // are buffered by WebViewTelemetryBus and flushed automatically when the face is ready.
        _runtime.Start();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _serial.TriggerEmergencyStop();
            e.Handled = true;
        }
    }

    [ComVisible(true)]
    public sealed class UiHostBridge(MainWindow host)
    {
        public void TriggerEstop() => host._serial.TriggerEmergencyStop();
        public void ForceWake() => host._chrono.TriggerEarlyWake("OPERATOR_CONSOLE_OVERRIDE");
        public bool AdvanceMailPoll() => host._chrono.AdvanceMailPoll();
        public void SetCommentTts(bool enabled) => host._memory.SetCommentTtsEnabled(enabled);

        public void StartWindowDrag() => host.Dispatcher.Invoke(() =>
        {
            try
            {
                host.DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        });

        public void SetTxArmed(bool armed) => host._serial.SetTxArmed(armed);
        public string CaptureSnapshot() => host._optics.CaptureSnapshot();
        public string StartAgentLoop(string objective, int maxSteps = 40) => host._loop.Start(objective, maxSteps);
        public string StopAgentLoop(string reason = "OPERATOR_STOP") => host._loop.Stop(reason);
        public void MinimizeWindow() => host.Dispatcher.Invoke(() => host.WindowState = WindowState.Minimized);
        public void CloseWindow() => host.Dispatcher.Invoke(host.Close);
    }
}
