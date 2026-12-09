using System.IO;
using Kestrel.Config;
using Kestrel.Memory;
using Kestrel.Telemetry;
using OpenCvSharp;

namespace Kestrel.Hardware;

public sealed class OpticsService : IDisposable
{
    private readonly OpticsOptions _cfg;
    private readonly SandboxFileSystem _fs;
    private readonly ITelemetryBus _bus;
    private readonly object _frameLock = new();
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Mat? _latestFrame;

    public OpticsService(LoadedConfig config, SandboxFileSystem fs, ITelemetryBus bus)
    {
        _cfg = config.Options.Hardware.Optics;
        _fs = fs;
        _bus = bus;
    }

    public bool HasLiveFrame
    {
        get
        {
            lock (_frameLock)
            {
                return _latestFrame is not null && !_latestFrame.Empty();
            }
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_captureTask is not null) return;

            if (!_cfg.Enabled)
            {
                _bus.Emit("OPTICS_STATUS", new { enabled = false, message = "Optics disabled in config." });
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _captureTask = Task.Run(() => CaptureLoopAsync(token), token);
        }
    }

    private async Task CaptureLoopAsync(CancellationToken token)
    {
        var targetFps = Math.Clamp(_cfg.PreviewFps, 1, 10);
        var delayMs = 1000 / targetFps;

        try
        {
            using var capture = new VideoCapture(_cfg.DeviceIndex, VideoCaptureAPIs.DSHOW);
            capture.Set(VideoCaptureProperties.FrameWidth, _cfg.CaptureWidth);
            capture.Set(VideoCaptureProperties.FrameHeight, _cfg.CaptureHeight);

            if (!capture.IsOpened())
            {
                _bus.Emit("OPTICS_STATUS", new
                {
                    enabled = true,
                    open = false,
                    deviceIndex = _cfg.DeviceIndex,
                    message = "Unable to open optics device."
                });
                return;
            }

            _bus.Emit("OPTICS_STATUS", new
            {
                enabled = true,
                open = true,
                deviceIndex = _cfg.DeviceIndex,
                width = (int)capture.Get(VideoCaptureProperties.FrameWidth),
                height = (int)capture.Get(VideoCaptureProperties.FrameHeight),
                fps = targetFps
            });

            using var frame = new Mat();
            while (!token.IsCancellationRequested)
            {
                if (!capture.Read(frame) || frame.Empty())
                {
                    await Task.Delay(delayMs, token);
                    continue;
                }

                lock (_frameLock)
                {
                    _latestFrame?.Dispose();
                    _latestFrame = frame.Clone();
                }

                Cv2.ImEncode(".jpg", frame, out var jpegBytes);
                _bus.Emit("OPTICS_PREVIEW_FRAME", new
                {
                    mime = "image/jpeg",
                    base64 = Convert.ToBase64String(jpegBytes),
                    width = frame.Width,
                    height = frame.Height,
                    utc = DateTimeOffset.UtcNow
                });

                await Task.Delay(delayMs, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _bus.Emit("OPTICS_STATUS", new
            {
                enabled = true,
                open = false,
                deviceIndex = _cfg.DeviceIndex,
                message = ex.Message
            });
        }
    }

    public string CaptureSnapshot()
    {
        Mat? frameCopy;
        lock (_frameLock)
        {
            frameCopy = _latestFrame?.Clone();
        }

        if (frameCopy is null || frameCopy.Empty())
        {
            frameCopy?.Dispose();
            return "ERR_OPTICS_NO_FRAME_AVAILABLE";
        }

        using (frameCopy)
        {
            var fileName = $"capture_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.jpg";
            var relativePath = $"captures/{fileName}";
            var fullPath = _fs.ResolveSafePath(relativePath);
            Cv2.ImWrite(fullPath, frameCopy);
            _bus.Emit("OPTICS_SNAPSHOT", new { path = relativePath, utc = DateTimeOffset.UtcNow });
            return relativePath;
        }
    }

    public byte[]? TryReadSnapshotBytes(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith("ERR_", StringComparison.Ordinal))
            return null;

        try
        {
            var fullPath = _fs.ResolveSafePath(relativePath);
            return File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_lifecycleLock)
        {
            cts = _cts;
            task = _captureTask;
            _cts = null;
            _captureTask = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            try
            {
                task?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
            }
            cts.Dispose();
        }

        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }
}
