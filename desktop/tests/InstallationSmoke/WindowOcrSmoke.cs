using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Minghuo.Desktop.Core;

internal static class WindowOcrSmoke
{
    public static async Task RunAsync()
    {
        CheckTsv();
        await CheckPipelineAsync();

        var executable = Environment.GetEnvironmentVariable("MINGHUO_TEST_TESSERACT");
        var languageData = Environment.GetEnvironmentVariable("MINGHUO_TEST_TESSDATA");
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(languageData))
            return;

        var png = await RenderFixtureAsync();
        var ocr = new TesseractWindowOcr(executable, languageData);
        var lines = await ocr.ReadAsync(png, CancellationToken.None);
        if (!lines.Any(line => line.Text.Contains("Synthetic reading example", StringComparison.OrdinalIgnoreCase)) ||
            !lines.Any(line => line.Text.Replace(" ", "").Contains("中文", StringComparison.Ordinal)))
            throw new InvalidOperationException("The local OCR process did not read both synthetic languages.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await ocr.ReadAsync(png, cancelled.Token);
            throw new InvalidOperationException("A cancelled OCR request was accepted.");
        }
        catch (OperationCanceledException)
        {
        }
        Console.WriteLine("Real Tesseract stdin/TSV OCR passed.");
    }

    private static void CheckTsv()
    {
        const string tsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
            "5\t1\t1\t1\t1\t1\t100\t0\t40\t24\t92.0\tToolbar\n" +
            "5\t1\t1\t1\t2\t1\t100\t200\t40\t30\t95.0\t学\n" +
            "5\t1\t1\t1\t2\t2\t140\t200\t40\t30\t92.0\t习\n" +
            "5\t1\t1\t1\t2\t3\t185\t200\t100\t30\t92.0\talpha\n" +
            "5\t1\t1\t1\t3\t1\t490\t250\t100\t30\t92.0\tInvalid\n";
        var lines = TesseractWindowOcr.ReadLines(Encoding.UTF8.GetBytes(tsv), 500, 500);
        if (lines.Count != 1 || lines[0].Text != "学习 alpha" || Math.Abs(lines[0].CenterY - 0.43) > 0.00001)
            throw new InvalidOperationException("TSV geometry or Chinese line reconstruction failed.");
    }

    private static async Task CheckPipelineAsync()
    {
        string[] text = ["gravity acceleration orbit planet velocity", "energy conservation changes kinetic potential"];
        var fake = new FakeOcr(text.Select(line => new OcrLine(line, 0.5)).ToArray());
        var locator = new ReadingLocator(LocatorSmoke.MakeIndex("page", [text]));
        var pipeline = new WindowReadingPipeline(locator, fake);
        byte[] thumbnail = new byte[FrameStabilityGate.ThumbnailSize];
        byte[] sample = new byte[33];

        await pipeline.SubmitFrameAsync(0, TimeSpan.Zero, true, thumbnail, sample);
        var generation = pipeline.Activate();
        for (var index = 0; index <= 4; index++)
            await Submit(generation, index * 250);
        if (fake.Calls != 0)
            throw new InvalidOperationException("An unstable or unauthorized frame reached OCR.");

        await Submit(generation, 1250);
        await Submit(generation, 1500);
        await Submit(generation, 1750);
        if (fake.Calls != 1 || pipeline.Current is not null)
            throw new InvalidOperationException("A single OCR sample confirmed a location.");
        await Submit(generation, 2000);
        if (pipeline.Current?.AnchorId != "page-1")
            throw new InvalidOperationException("Stable OCR did not reach the locator.");

        Array.Fill(thumbnail, (byte)200);
        await Submit(generation, 2250);
        if (pipeline.Current is not null)
            throw new InvalidOperationException("A changed picture retained the last reading location.");

        for (var time = 2500; time <= 3250; time += 250)
            await Submit(generation, time);
        fake.Delayed = new TaskCompletionSource<IReadOnlyList<OcrLine>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = Submit(generation, 3500);
        pipeline.Pause();
        fake.Delayed.SetResult(fake.Lines);
        await delayed;
        if (pipeline.Current is not null || !fake.ActiveToken.IsCancellationRequested)
            throw new InvalidOperationException("A pending OCR result survived pausing the session.");

        var resumed = pipeline.Activate();
        await Submit(generation, 3750);
        if (pipeline.Current is not null)
            throw new InvalidOperationException("An old capture generation was accepted.");
        fake.Delayed = null;
        for (var time = 3750; time <= 5750; time += 250)
            await Submit(resumed, time);
        if (pipeline.Current?.AnchorId != "page-1")
            throw new InvalidOperationException("The resumed window never obtained a fresh location.");
        pipeline.CheckUnavailable(resumed, TimeSpan.FromMilliseconds(7250));
        if (pipeline.Current is not null)
            throw new InvalidOperationException("Frame loss retained a reading location.");

        Task Submit(long selected, int ms) => pipeline.SubmitFrameAsync(
            selected, TimeSpan.FromMilliseconds(ms), true, thumbnail, sample);
    }

    private static async Task<byte[]> RenderFixtureAsync()
    {
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1000, 380));
                    var typeface = new Typeface("Microsoft YaHei UI");
                    drawing.DrawText(new FormattedText("Synthetic reading example", CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, typeface, 48, Brushes.Black, 1), new Point(80, 105));
                    drawing.DrawText(new FormattedText("明惑中文识别测试", CultureInfo.GetCultureInfo("zh-CN"),
                        FlowDirection.LeftToRight, typeface, 48, Brushes.Black, 1), new Point(80, 215));
                }
                var bitmap = new RenderTargetBitmap(1000, 380, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var data = new MemoryStream();
                encoder.Save(data);
                completion.SetResult(data.ToArray());
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class FakeOcr(IReadOnlyList<OcrLine> lines) : IWindowOcr
    {
        public int Calls { get; private set; }
        public IReadOnlyList<OcrLine> Lines { get; } = lines;
        public CancellationToken ActiveToken { get; private set; }
        public TaskCompletionSource<IReadOnlyList<OcrLine>>? Delayed { get; set; }

        public Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> png, CancellationToken cancellationToken)
        {
            Calls++;
            ActiveToken = cancellationToken;
            return Delayed?.Task ?? Task.FromResult(Lines);
        }
    }
}
