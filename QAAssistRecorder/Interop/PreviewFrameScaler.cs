using System.Buffers;
using System.Runtime.InteropServices;
using System.Windows;
using SharpDX.Direct2D1;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using D3DDevice = SharpDX.Direct3D11.Device;
using D2DDevice = SharpDX.Direct2D1.Device;
using D2DContext = SharpDX.Direct2D1.DeviceContext;
using PixelFormat = SharpDX.Direct2D1.PixelFormat;
using AlphaMode = SharpDX.Direct2D1.AlphaMode;

namespace QAAssistRecorder.Interop;

// 메모리로 복사하기 전에 GPU에서 프레임을 축소합니다.
internal sealed class PreviewFrameScaler : IDisposable
{
    private readonly D3DDevice device;
    private readonly D2DDevice drawingDevice;
    private readonly D2DContext context;
    private Texture2D? renderTexture;
    private Texture2D? stagingTexture;
    private Bitmap1? target;
    private int width;
    private int height;

    public PreviewFrameScaler(D3DDevice device)
    {
        this.device = device;
        using var dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>();
        drawingDevice = new D2DDevice(dxgiDevice);
        try
        {
            context = new D2DContext(drawingDevice, DeviceContextOptions.None);
        }
        catch
        {
            drawingDevice.Dispose();
            throw;
        }
    }

    public PreviewFrame ReadFrame(Texture2D source, Int32Rect bounds, int maxWidth, int maxHeight)
    {
        double scale = Math.Min(1, Math.Min((double)maxWidth / bounds.Width, (double)maxHeight / bounds.Height));
        int outputWidth = Math.Max(1, (int)Math.Floor(bounds.Width * scale));
        int outputHeight = Math.Max(1, (int)Math.Floor(bounds.Height * scale));
        EnsureBuffer(outputWidth, outputHeight);

        using var surface = source.QueryInterface<Surface>();
        using var sourceBitmap = new Bitmap1(context, surface, new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96, BitmapOptions.None));
        context.BeginDraw();
        try
        {
            context.Clear(null);
            context.DrawBitmap(sourceBitmap, new RawRectangleF(0, 0, width, height), 1,
                BitmapInterpolationMode.Linear,
                new RawRectangleF(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height));
        }
        finally
        {
            context.EndDraw();
        }

        var immediateContext = device.ImmediateContext;
        immediateContext.CopyResource(renderTexture, stagingTexture);
        var data = immediateContext.MapSubresource(stagingTexture, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
        try
        {
            int length = checked(data.RowPitch * height);
            var pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                Marshal.Copy(data.DataPointer, pixels, 0, length);
                return new PreviewFrame(width, height, data.RowPitch, pixels);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(pixels);
                throw;
            }
        }
        finally
        {
            immediateContext.UnmapSubresource(stagingTexture, 0);
        }
    }

    private void EnsureBuffer(int outputWidth, int outputHeight)
    {
        if (width == outputWidth && height == outputHeight) return;
        ReleaseBuffer();
        var description = new Texture2DDescription
        {
            Width = outputWidth,
            Height = outputHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
        };
        renderTexture = new Texture2D(device, description);
        using var surface = renderTexture.QueryInterface<Surface>();
        target = new Bitmap1(context, surface, new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw));
        context.Target = target;

        description.Usage = ResourceUsage.Staging;
        description.BindFlags = BindFlags.None;
        description.CpuAccessFlags = CpuAccessFlags.Read;
        stagingTexture = new Texture2D(device, description);
        width = outputWidth;
        height = outputHeight;
    }

    private void ReleaseBuffer()
    {
        context.Target = null;
        target?.Dispose();
        target = null;
        stagingTexture?.Dispose();
        stagingTexture = null;
        renderTexture?.Dispose();
        renderTexture = null;
        width = height = 0;
    }

    public void Dispose()
    {
        ReleaseBuffer();
        context.Dispose();
        drawingDevice.Dispose();
    }
}

internal sealed class PreviewFrame(int width, int height, int stride, byte[] pixels) : IDisposable
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;
    public byte[] Pixels { get; } = pixels;

    public void Dispose() => ArrayPool<byte>.Shared.Return(Pixels);
}
