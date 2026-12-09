using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Minghuo.Windows;

internal static class WindowCaptureSmoke
{
    public static async Task RunAsync()
    {
        if (!SingleWindowCapture.IsSupported())
            throw new InvalidOperationException("Windows Graphics Capture is unavailable on this host.");

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var window = new Window
            {
                Title = "Minghuo Synthetic Capture",
                Width = 460, Height = 320, Left = 20, Top = 20,
                ShowActivated = false, ShowInTaskbar = false,
                Background = new SolidColorBrush(Color.FromRgb(36, 112, 205))
            };
            var redraw = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            var alternate = false;
            redraw.Tick += (_, _) =>
            {
                alternate = !alternate;
                window.Background = new SolidColorBrush(Color.FromRgb(36, 112, alternate ? (byte)207 : (byte)205));
            };
            window.Loaded += async (_, _) =>
            {
                redraw.Start();
                try
                {
                    var hwnd = new WindowInteropHelper(window).Handle;
                    var target = WindowTarget.TryCreate(hwnd)
                        ?? throw new InvalidOperationException("The synthetic window could not be identified.");
                    if (WindowTarget.List().Any(candidate => candidate.Handle == hwnd))
                        throw new InvalidOperationException("The application window was exposed as a capture candidate.");

                    await using (var capture = await SingleWindowCapture.StartConfirmedAsync(target))
                    {
                        using var first = await Read(capture);
                        var width = VerifyFrame(first);
                        window.Width = 510;
                        var resizedWidth = width;
                        for (var attempt = 0; attempt < 4 && resizedWidth == width; attempt++)
                        {
                            using var resized = await Read(capture);
                            resizedWidth = VerifyFrame(resized);
                        }
                        if (resizedWidth <= width)
                            throw new InvalidOperationException("The resized window did not produce wider frames.");
                    }
                    await using (var resumed = await SingleWindowCapture.StartConfirmedAsync(target))
                    {
                        using var fresh = await Read(resumed);
                        VerifyFrame(fresh);
                        window.Close();
                        if (target.IsCurrent())
                            throw new InvalidOperationException("A closed window still passed capture identity checks.");
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            using var closedFrame = await resumed.ReadFrameAsync(timeout.Token);
                            if (closedFrame is not null)
                                throw new InvalidOperationException("A closed window still produced a frame.");
                        }
                        catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                        {
                            // Windows already signalled that the window is closed.
                        }
                    }
                    completion.TrySetResult();
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
                finally
                {
                    redraw.Stop();
                    if (window.IsLoaded)
                        window.Close();
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            };
            try
            {
                window.Show();
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("Synthetic capture window did not shut down.");
        Console.WriteLine("Native WGC single-window capture passed.");
    }

    private static async Task<WindowFrame> Read(SingleWindowCapture capture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await capture.ReadFrameAsync(timeout.Token)
            ?? throw new InvalidOperationException("No valid frame arrived for the selected window.");
    }

    private static int VerifyFrame(WindowFrame frame)
    {
        var decoder = BitmapDecoder.Create(new MemoryStream(frame.Png.ToArray(), writable: false),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        if (frame.Thumbnail.Length != 1024 || bitmap.PixelWidth > 1920 || bitmap.PixelHeight > 1920 ||
            pixel[0] < 150 || pixel[1] < 70 || pixel[2] > 90)
            throw new InvalidOperationException("The captured image did not contain the expected synthetic pixels.");
        return bitmap.PixelWidth;
    }
}
