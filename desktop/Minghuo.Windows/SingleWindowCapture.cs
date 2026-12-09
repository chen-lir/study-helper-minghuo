using System.Security.Cryptography;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Minghuo.Windows;

public sealed class WindowFrame(byte[] png, byte[] thumbnail) : IDisposable
{
    public ReadOnlyMemory<byte> Png => png;
    public ReadOnlyMemory<byte> Thumbnail => thumbnail;

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(png);
        CryptographicOperations.ZeroMemory(thumbnail);
    }
}

public sealed class SingleWindowCapture : IAsyncDisposable
{
    private const DirectXPixelFormat PixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    private readonly WindowTarget target;
    private readonly GraphicsCaptureItem item;
    private readonly IDirect3DDevice device;
    private readonly Direct3D11CaptureFramePool pool;
    private readonly GraphicsCaptureSession session;
    private readonly SemaphoreSlim arrived = new(0, 1);
    private readonly SemaphoreSlim reader = new(1, 1);
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationToken lifetime;
    private readonly object shutdownLock = new();
    private SizeInt32 poolSize;
    private Task? disposeTask;

    private SingleWindowCapture(WindowTarget target, GraphicsCaptureItem item, IDirect3DDevice device,
        Direct3D11CaptureFramePool pool, GraphicsCaptureSession session, SizeInt32 size)
    {
        this.target = target;
        this.item = item;
        this.device = device;
        this.pool = pool;
        this.session = session;
        poolSize = size;
        lifetime = closed.Token;
        pool.FrameArrived += OnFrame;
        item.Closed += OnTargetClosed;
    }

    public static bool IsSupported() => GraphicsCaptureSession.IsSupported();

    public static async Task<SingleWindowCapture> StartConfirmedAsync(WindowTarget confirmedTarget)
    {
        ArgumentNullException.ThrowIfNull(confirmedTarget);
        return await Task.Run(async () =>
        {
            if (!IsSupported() || !confirmedTarget.IsCurrent())
                throw new InvalidOperationException("The confirmed capture target is unavailable.");
            var item = CaptureInterop.CreateItem(confirmedTarget.Handle);
            var size = item.Size;
            if (!Valid(size))
                throw new InvalidOperationException("The capture target dimensions are unsupported.");
            var device = CaptureInterop.CreateDevice();
            Direct3D11CaptureFramePool? pool = null;
            SingleWindowCapture? capture = null;
            try
            {
                pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, PixelFormat, 1, size);
                var session = pool.CreateCaptureSession(item);
                capture = new SingleWindowCapture(confirmedTarget, item, device, pool, session, size);
                session.IsCursorCaptureEnabled = false;
                if (!confirmedTarget.IsCurrent())
                    throw new InvalidOperationException("The confirmed capture target changed.");
                session.StartCapture();
                return capture;
            }
            catch
            {
                if (capture is not null)
                    await capture.DisposeAsync().ConfigureAwait(false);
                else
                {
                    pool?.Dispose();
                    device.Dispose();
                }
                throw;
            }
        }).ConfigureAwait(false);
    }

    public async Task<WindowFrame?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        lock (shutdownLock)
            ObjectDisposedException.ThrowIf(disposeTask is not null, this);
        using var token = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
        await reader.WaitAsync(token.Token).ConfigureAwait(false);
        try
        {
            while (target.IsCurrent())
            {
                await arrived.WaitAsync(token.Token).ConfigureAwait(false);
                token.Token.ThrowIfCancellationRequested();
                SizeInt32 size;
                using (var frame = pool.TryGetNextFrame())
                {
                    if (frame is null)
                        continue;
                    if (!target.IsCurrent())
                        return null;
                    size = frame.ContentSize;
                    if (!Valid(size))
                        return null;
                    if (size.Width == poolSize.Width && size.Height == poolSize.Height)
                    {
                        var result = await ConvertFrameAsync(frame, size, token.Token).ConfigureAwait(false);
                        if (!token.IsCancellationRequested && target.IsCurrent())
                            return result;
                        result.Dispose();
                        return null;
                    }
                }
                pool.Recreate(device, PixelFormat, 1, size);
                poolSize = size;
            }
            return null;
        }
        finally
        {
            reader.Release();
        }
    }

    private void OnFrame(Direct3D11CaptureFramePool _, object __)
    {
        if (lifetime.IsCancellationRequested)
            return;
        try { arrived.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void OnTargetClosed(GraphicsCaptureItem _, object __) => closed.Cancel();

    public ValueTask DisposeAsync()
    {
        lock (shutdownLock)
            return new ValueTask(disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await closed.CancelAsync().ConfigureAwait(false);
        await reader.WaitAsync().ConfigureAwait(false);
        pool.FrameArrived -= OnFrame;
        item.Closed -= OnTargetClosed;
        try { session.Dispose(); }
        finally
        {
            try { pool.Dispose(); }
            finally { device.Dispose(); }
        }
        // Event callbacks already in flight can still see the cancelled lifetime.
    }

    private static bool Valid(SizeInt32 size) => size.Width is > 0 and <= 8192 && size.Height is > 0 and <= 8192 &&
        (long)size.Width * size.Height <= 16 * 1024 * 1024;

    private static async Task<WindowFrame> ConvertFrameAsync(Direct3D11CaptureFrame frame, SizeInt32 size,
        CancellationToken token)
    {
        using var image = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(token)
            .ConfigureAwait(false);
        if (image.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
            !Valid(new SizeInt32 { Width = image.PixelWidth, Height = image.PixelHeight }) ||
            image.PixelWidth < size.Width || image.PixelHeight < size.Height)
            throw new InvalidDataException("The capture surface is smaller than its content.");
        var source = new global::Windows.Storage.Streams.Buffer((uint)checked(image.PixelWidth * image.PixelHeight * 4));
        image.CopyToBuffer(source);
        using var input = DataReader.FromBuffer(source);
        var raw = new byte[source.Length];
        input.ReadBytes(raw);

        var scale = Math.Min(1.0, 1920.0 / Math.Max(size.Width, size.Height));
        var width = Math.Max(1, (int)(size.Width * scale));
        var height = Math.Max(1, (int)(size.Height * scale));
        var resized = new byte[width * height * 4];
        var gray = new byte[32 * 32];
        try
        {
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var pixel = (y * size.Height / height * image.PixelWidth + x * size.Width / width) * 4;
                var output = (y * width + x) * 4;
                resized[output] = raw[pixel];
                resized[output + 1] = raw[pixel + 1];
                resized[output + 2] = raw[pixel + 2];
                resized[output + 3] = 255;
            }
            for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
            {
                var pixel = ((2 * y + 1) * height / 64 * width + (2 * x + 1) * width / 64) * 4;
                gray[y * 32 + x] = (byte)((29 * resized[pixel] + 150 * resized[pixel + 1] + 77 * resized[pixel + 2]) / 256);
            }

            using var destination = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, destination).AsTask(token)
                .ConfigureAwait(false);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height,
                96, 96, resized);
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            if (destination.Size is < 33 or > 16 * 1024 * 1024)
                throw new InvalidDataException("The encoded frame is outside the allowed size.");
            using var data = new DataReader(destination.GetInputStreamAt(0));
            var length = (uint)destination.Size;
            if (await data.LoadAsync(length).AsTask(token).ConfigureAwait(false) != length)
                throw new InvalidDataException("Incomplete captured image.");
            var png = new byte[length];
            data.ReadBytes(png);
            return new WindowFrame(png, gray);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            CryptographicOperations.ZeroMemory(resized);
        }
    }
}
