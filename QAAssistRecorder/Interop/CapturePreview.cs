using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using D3DDevice = SharpDX.Direct3D11.Device;

namespace QAAssistRecorder.Interop;

internal sealed class CapturePreview : IDisposable
{
    private const int FrameBufferCount = 2;
    private readonly GraphicsCaptureItem item;
    private readonly Int32Rect? crop;
    private readonly CancellationTokenSource stopTokenSource = new();
    private D3DDevice? device;
    private IDirect3DDevice? captureDevice;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? session;
    private PreviewFrameScaler? scaler;
    private Task? worker;
    private PreviewFrame? pendingFrame;
    private Exception? captureError;
    private WriteableBitmap? bitmap;
    private PreviewSize previewSize = new(1, 1);
    private PreviewSize sourceSize = new(0, 0);
    private SizeInt32 poolSize;
    private volatile bool targetClosed;
    private int disposed;

    private sealed record PreviewSize(int Width, int Height);

    public (int Width, int Height) SourceSize
    {
        get
        {
            var size = Volatile.Read(ref sourceSize);
            return (size.Width, size.Height);
        }
    }

    public CapturePreview(IntPtr handle, bool isWindow, Int32Rect? crop, bool originalSize = false)
    {
        this.crop = crop;
        item = CreateCaptureItem(handle, isWindow);
        item.Closed += Item_Closed;
        try
        {
            device = new D3DDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
            using (var multithread = device.QueryInterface<SharpDX.Direct3D11.Multithread>())
            {
                multithread.SetMultithreadProtected(true);
            }
            using (var dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>())
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var pointer));
                try
                {
                    captureDevice = MarshalInterface<IDirect3DDevice>.FromAbi(pointer);
                }
                finally
                {
                    Marshal.Release(pointer);
                }
            }
            scaler = new PreviewFrameScaler(device);
            poolSize = item.Size;
            sourceSize = crop is { } bounds
                ? new PreviewSize(bounds.Width, bounds.Height)
                : new PreviewSize(poolSize.Width, poolSize.Height);
            if (originalSize) previewSize = sourceSize;
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(captureDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, FrameBufferCount, poolSize);
            session = framePool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = true;
            session.StartCapture();
            worker = Task.Run(RunCaptureAsync);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static async Task<BitmapSource> TakeSnapshotAsync(IntPtr handle, bool isWindow, Int32Rect? crop)
    {
        using var preview = new CapturePreview(handle, isWindow, crop, originalSize: true);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(3))
        {
            var size = preview.SourceSize;
            var frame = preview.CaptureFrame(size.Width, size.Height);
            if (frame != null && frame.PixelWidth == size.Width && frame.PixelHeight == size.Height)
            {
                frame.Freeze();
                return frame;
            }
            await Task.Delay(16);
        }
        throw new InvalidOperationException("캡처할 화면을 가져오지 못했습니다.");
    }

    // GPU 대기는 작업 스레드에서 처리하고 WPF 스레드에서는 비트맵만 갱신합니다.
    public BitmapSource? CaptureFrame(int maxWidth, int maxHeight)
    {
        if (Volatile.Read(ref captureError) is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        var requestedSize = Volatile.Read(ref previewSize);
        if (requestedSize.Width != maxWidth || requestedSize.Height != maxHeight)
        {
            Volatile.Write(ref previewSize, new PreviewSize(Math.Max(1, maxWidth), Math.Max(1, maxHeight)));
        }

        using var frame = Interlocked.Exchange(ref pendingFrame, null);
        if (frame == null) return bitmap;
        if (bitmap?.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
        {
            bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32, null);
        }
        bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Stride, 0);
        return bitmap;
    }

    private async Task RunCaptureAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / 60));
            while (await timer.WaitForNextTickAsync(stopTokenSource.Token).ConfigureAwait(false))
            {
                if (targetClosed) throw new InvalidOperationException("캡처 대상이 닫혔습니다.");
                ReadLatestFrame();
            }
        }
        catch (OperationCanceledException) when (stopTokenSource.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Volatile.Write(ref captureError, error);
        }
        finally
        {
            ReleaseCaptureResources();
        }
    }

    private void ReadLatestFrame()
    {
        Direct3D11CaptureFrame? frame = null;
        SizeInt32? resized = null;
        try
        {
            // 대기 중인 프레임 중 가장 최근 프레임만 사용합니다.
            for (int index = 0; index < FrameBufferCount; index++)
            {
                var next = framePool!.TryGetNextFrame();
                if (next == null) break;
                frame?.Dispose();
                frame = next;
            }
            if (frame == null) return;
            var size = frame.ContentSize;
            if (size.Width <= 0 || size.Height <= 0) return;
            var currentSourceSize = Volatile.Read(ref sourceSize);
            if (crop == null && (currentSourceSize.Width != size.Width || currentSourceSize.Height != size.Height))
            {
                Volatile.Write(ref sourceSize, new PreviewSize(size.Width, size.Height));
            }
            if (size.Width != poolSize.Width || size.Height != poolSize.Height)
            {
                resized = size;
                return;
            }

            var bounds = crop ?? new Int32Rect(0, 0, size.Width, size.Height);
            if (bounds.X < 0 || bounds.Y < 0 || bounds.X + bounds.Width > size.Width || bounds.Y + bounds.Height > size.Height)
            {
                throw new InvalidOperationException("선택한 영역이 화면 범위를 벗어났습니다. 영역을 다시 선택해 주세요.");
            }

            var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            var textureId = typeof(Texture2D).GUID;
            Marshal.ThrowExceptionForHR(access.GetInterface(ref textureId, out var pointer));
            using var texture = new Texture2D(pointer);
            var requestedSize = Volatile.Read(ref previewSize);
            var output = scaler!.ReadFrame(texture, bounds, requestedSize.Width, requestedSize.Height);
            // UI가 느려도 완료된 프레임은 하나만 유지합니다.
            Interlocked.Exchange(ref pendingFrame, output)?.Dispose();
        }
        finally
        {
            frame?.Dispose();
            if (resized is SizeInt32 size)
            {
                poolSize = size;
                framePool!.Recreate(captureDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, FrameBufferCount, poolSize);
            }
        }
    }

    private void Item_Closed(GraphicsCaptureItem sender, object args) => targetClosed = true;

    private void ReleaseCaptureResources()
    {
        item.Closed -= Item_Closed;
        session?.Dispose();
        framePool?.Dispose();
        scaler?.Dispose();
        captureDevice?.Dispose();
        device?.ImmediateContext.Dispose();
        device?.Dispose();
        Interlocked.Exchange(ref pendingFrame, null)?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopTokenSource.Cancel();
        if (worker == null)
        {
            ReleaseCaptureResources();
            stopTokenSource.Dispose();
        }
        else
        {
            // 대상 변경과 창 종료 시 UI 스레드에서 GPU 작업을 기다리지 않습니다.
            _ = worker.ContinueWith(completed =>
            {
                _ = completed.Exception;
                stopTokenSource.Dispose();
            }, TaskScheduler.Default);
        }
    }

    private static GraphicsCaptureItem CreateCaptureItem(IntPtr handle, bool isWindow)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out var name));
        IntPtr factoryPointer = IntPtr.Zero;
        IntPtr itemPointer = IntPtr.Zero;
        object? factory = null;
        try
        {
            var factoryId = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref factoryId, out factoryPointer));
            factory = Marshal.GetObjectForIUnknown(factoryPointer);
            var interop = (IGraphicsCaptureItemInterop)factory;
            var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            int result = isWindow
                ? interop.CreateForWindow(handle, ref itemId, out itemPointer)
                : interop.CreateForMonitor(handle, ref itemId, out itemPointer);
            Marshal.ThrowExceptionForHR(result);
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPointer);
        }
        finally
        {
            if (itemPointer != IntPtr.Zero) Marshal.Release(itemPointer);
            if (factory != null) Marshal.ReleaseComObject(factory);
            if (factoryPointer != IntPtr.Zero) Marshal.Release(factoryPointer);
            WindowsDeleteString(name);
        }
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr item);
        [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr item);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr pointer);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string value, int length, out IntPtr result);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr value);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr graphicsDevice);
}
