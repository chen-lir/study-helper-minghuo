using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Minghuo.App;
using Minghuo.Desktop.Core;
using Minghuo.Windows;

internal static class LearningSessionSmoke
{
    private static readonly string[] Lines =
        ["gravity acceleration orbit planet velocity", "energy conservation changes kinetic potential"];

    public static void CheckTitleMatching()
    {
        if (!WindowDocumentIdentity.Matches("教材.pdf", "pdf", "msedge", "教材.pdf - Microsoft​ Edge") ||
            !WindowDocumentIdentity.Matches("教材.pdf", "pdf", "Acrobat", "教材.pdf - Adobe Acrobat Reader") ||
            !WindowDocumentIdentity.Matches("讲义.docx", "docx", "WINWORD", "讲义 - Word") ||
            WindowDocumentIdentity.Matches("教材.pdf", "pdf", "msedge", "另一本教材.pdf - Microsoft Edge") ||
            WindowDocumentIdentity.Matches("教材.pdf", "pdf", "unrelated", "教材.pdf - Microsoft Edge"))
            throw new InvalidOperationException("Native reader title matching accepted incorrect document evidence.");
    }

    public static async Task RunAsync()
    {
        var executable = Environment.GetEnvironmentVariable("MINGHUO_TEST_TESSERACT");
        var languageData = Environment.GetEnvironmentVariable("MINGHUO_TEST_TESSDATA");
        IWindowOcr? realOcr = !string.IsNullOrWhiteSpace(executable) && !string.IsNullOrWhiteSpace(languageData)
            ? new TesseractWindowOcr(executable, languageData)
            : null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var canvas = new Grid { Background = Brushes.White };
            var clockPixel = new Border
            {
                Width = 4, Height = 4, Background = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            canvas.Children.Add(clockPixel);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(30) };
            foreach (var line in Lines)
                text.Children.Add(new TextBlock { Text = line, FontSize = 24, Margin = new Thickness(0, 8, 0, 8) });
            canvas.Children.Add(text);
            var window = new Window
            {
                Title = "Minghuo Synthetic Reading Fixture",
                Width = 710, Height = 330, ShowActivated = false, ShowInTaskbar = false, Content = canvas
            };

            window.Loaded += async (_, _) =>
            {
                var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
                refresh.Tick += (_, _) => clockPixel.Background =
                    ReferenceEquals(clockPixel.Background, Brushes.Black) ? Brushes.White : Brushes.Black;
                try
                {
                    var target = WindowTarget.TryCreate(new WindowInteropHelper(window).Handle)
                        ?? throw new InvalidOperationException("Synthetic reading window unavailable.");
                    var locator = new ReadingLocator(LocatorSmoke.MakeIndex("page", [Lines]));
                    var ocr = new FixtureOcr(realOcr);
                    var pipeline = new WindowReadingPipeline(locator, ocr);
                    var title = window.Title;
                    var session = new WindowLearningSession(target, pipeline, value => value == title);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
                    var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var mismatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var progress = new Progress<LearningUpdate>(update =>
                    {
                        if (update.State == "matched" && update.Location?.AnchorId == "page-1")
                            matched.TrySetResult();
                        if (update.State == "different_document" && update.Location is null)
                            mismatched.TrySetResult();
                    });
                    refresh.Start();
                    var running = session.RunAsync(progress, timeout.Token);
                    try
                    {
                        await matched.Task.WaitAsync(timeout.Token);
                        if (ocr.Calls < 2)
                            throw new InvalidOperationException("WGC frames did not reach the locator.");
                        window.Title = "Minghuo Different Synthetic Document";
                        await mismatched.Task.WaitAsync(timeout.Token);
                        if (pipeline.Current is not null)
                            throw new InvalidOperationException("A different document retained the old reading location.");
                    }
                    finally
                    {
                        await timeout.CancelAsync();
                        await running;
                    }
                    if (pipeline.Current is not null)
                        throw new InvalidOperationException("A stopped session retained the reading location.");
                    completion.TrySetResult();
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
                finally
                {
                    refresh.Stop();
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(22));
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("The synthetic reading window did not stop.");
        Console.WriteLine(realOcr is not null
            ? "WGC to real Tesseract to locator, and document switch passed."
            : "WGC reading-session wiring and document switch passed with synthetic OCR.");
    }

    private sealed class FixtureOcr(IWindowOcr? native) : IWindowOcr
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> png, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (png.Length < 33)
                throw new InvalidOperationException("The native window did not produce PNG data.");
            Interlocked.Increment(ref calls);
            return native?.ReadAsync(png, cancellationToken)
                ?? Task.FromResult<IReadOnlyList<OcrLine>>(Lines.Select(line => new OcrLine(line, 0.5)).ToArray());
        }
    }
}
