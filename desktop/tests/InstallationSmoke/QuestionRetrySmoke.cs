using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using Minghuo.App;
using Minghuo.Desktop.Core;
using Minghuo.Windows;

internal static class QuestionRetrySmoke
{
    public static async Task RunAsync(string directory, ImportSource source)
    {
        var store = new LocalDocumentStore(Path.Combine(directory, "question-retry.sqlite3"));
        var primary = new MonitorPlacement.Display("primary", new Rect(0, 0, 1920, 1040), true);
        var secondary = new MonitorPlacement.Display("secondary", new Rect(-2560, -300, 2560, 1400), false);
        if (MonitorPlacement.Resolve([primary, secondary], "secondary") != secondary ||
            MonitorPlacement.Resolve([primary], "secondary") != primary ||
            MonitorPlacement.Dock(secondary.WorkArea, new Size(204, 60), true, 0.5) != new Point(-204, 370) ||
            MonitorPlacement.Dock(secondary.WorkArea, new Size(204, 60), false, 1) != new Point(-2560, 1040))
            throw new InvalidOperationException("Badge placement failed on a secondary or disconnected monitor.");
        store.SaveBadgePosition(false, 0.5, "disconnected");
        store = new LocalDocumentStore(Path.Combine(directory, "question-retry.sqlite3"));
        if (store.ReadBadgePosition() != (false, 0.5, "disconnected"))
            throw new InvalidOperationException("Badge position did not survive reopening.");
        var doc = store.Add(source, "v1") with { State = "ready", Revision = 1 };
        var index = LocatorSmoke.MakeIndex("page", [["first example"], ["second example"]], doc.Id);
        var pipeline = new WindowReadingPipeline(new ReadingLocator(index), new UnusedOcr());
        var identity = InstallationIdentity.LoadOrCreate(Path.Combine(directory, "retry.dpapi"));
        await PreviewRetrySmoke.RunAsync(doc.Id, identity);
        using var handler = new QuestionService(doc.Id);
        using var client = new DocumentImportClient(new Uri("https://example.invalid"), identity, handler);
        var epoch = store.GetChatEpoch(doc.Id);
        for (var i = 1; i <= 25; i++)
            store.SaveChatTurn(doc.Id, epoch, new ReadingChatTurn(Guid.NewGuid(), i == 25 ? 2 : 1,
                i == 24 ? "page-99" : i == 1 ? "page-2" : "page-1", $"Q{i:D2}", "Answer"));
        var window = new LearningWindow(doc, pipeline, client, index, store)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        window.Show();
        try
        {
            void CheckPage(int start, int end)
            {
                var expected = Enumerable.Range(start, end - start + 1).Select(i => $"Q{i:D2}");
                var actual = window.Conversation.Inlines.OfType<Run>()
                    .SelectMany(run => run.Text.ReplaceLineEndings("\n").Split('\n')).Where(line => line.StartsWith('Q'));
                if (!actual.SequenceEqual(expected) || window.OlderChat.IsEnabled != (start > 1) ||
                    window.NewerChat.IsEnabled != (end < 25))
                    throw new InvalidOperationException("Incorrect local conversation page or navigation boundary.");
            }
            CheckPage(14, 25);
            if (window.Conversation.Inlines.OfType<Hyperlink>().Count() != 10 ||
                window.Conversation.Inlines.OfType<Run>().Count(run => run.Text.Contains("原文不可用")) != 2)
                throw new InvalidOperationException("History linked an unavailable source or a different revision.");
            window.Question.Text = "Draft";
            window.OlderChat.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            CheckPage(2, 13);
            window.OlderChat.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            CheckPage(1, 1);
            if (window.Conversation.Inlines.OfType<Hyperlink>().Count() != 1)
                throw new InvalidOperationException("History navigation retained stale source links.");
            VerifyHistoryPreview(window, handler);
            CheckPage(1, 1);
            window.NewerChat.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            CheckPage(2, 13);
            if (window.Question.Text != "Draft" || handler.Calls != 0)
                throw new InvalidOperationException("Browsing local history changed the draft or sent a question.");
            store.ClearChat(doc.Id);
            window.UpdateSummary(new ReadingLocation(doc.Id, 1, "page-1", 1));
            window.Question.Text = "First question";
            await window.SendQuestionAsync(retry: false);
            if (window.RetryPanel.Visibility != Visibility.Visible || !window.RetryQuestionButton.IsEnabled)
                throw new InvalidOperationException("Failed question has no retry action.");

            window.Question.Text = "New draft";
            window.CollapseButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            window.UpdateSummary(new ReadingLocation(doc.Id, 1, "page-2", 1));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (!window.Badge.IsVisible || window.ReadingPanel.IsVisible ||
                Math.Abs(window.Left - SystemParameters.WorkArea.Left) > 2 ||
                window.ActualHeight > 90 || window.ExpandButton.Content.ToString() != "明惑 · 空闲")
                throw new InvalidOperationException("A location update changed the docked badge.");
            window.ExpandButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!window.ReadingPanel.IsVisible || window.Question.Text != "New draft" || !window.RetryQuestionButton.IsEnabled)
                throw new InvalidOperationException("Expanding lost the question draft or retry action.");
            window.SwitchWindowButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (window.WindowChoices.SelectedIndex != -1 || !window.WindowChoices.IsEnabled ||
                window.StartButton.IsEnabled || window.Summary.Visibility != Visibility.Collapsed ||
                window.Question.Text != "New draft" || !window.RetryQuestionButton.IsEnabled)
                throw new InvalidOperationException("Refreshing windows retained a location or lost the original question.");
            window.RetryQuestionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (store.ReadRecentChat(doc.Id, 1).Count == 0)
                await Task.Delay(10, timeout.Token);
            var saved = store.ReadRecentChat(doc.Id, 3).Single();
            if (saved.AnchorId != "page-1" || saved.Question != "First question" ||
                window.Question.Text != "New draft" || window.RetryPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Retry changed the original location or replaced the draft.");
            await window.SendQuestionAsync(retry: true);
            if (handler.Calls != 2)
                throw new InvalidOperationException("A completed question was sent again.");

            handler.FailNext = true;
            window.UpdateSummary(new ReadingLocation(doc.Id, 1, "page-2", 1));
            await window.SendQuestionAsync(retry: false);
            store.ClearChat(doc.Id);
            await window.SendQuestionAsync(retry: true);
            if (handler.Calls != 3 || store.ReadRecentChat(doc.Id, 1).Count != 0 ||
                window.RetryPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Retry reused a cleared conversation.");
            await VerifySwitchAsync(window, doc.Id);
        }
        finally
        {
            window.Close();
        }
    }

    private static void VerifyHistoryPreview(LearningWindow window, QuestionService handler)
    {
        var link = window.Conversation.Inlines.OfType<Hyperlink>().Single();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var step = 0;
        timer.Tick += (_, _) =>
        {
            var preview = window.OwnedWindows.OfType<SourcePreviewWindow>().FirstOrDefault();
            if (preview is null)
                return;
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
            {
                preview.Close();
                return;
            }
            if (!preview.OpenAnchor.IsEnabled || preview.Page.Source is null)
                return;
            var away = step == 1;
            if (preview.Anchors.SelectedIndex != (away ? 0 : 1) || preview.ReturnToSource.IsEnabled != away ||
                preview.ReturnToSource.Visibility != Visibility.Visible)
            {
                preview.Close();
                return;
            }
            if (++step == 3)
                preview.Close();
            else
                (away ? preview.ReturnToSource : preview.PreviousAnchor)
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        };
        timer.Start();
        try { link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent)); }
        finally { timer.Stop(); }
        if (step != 3 || !handler.PreviewPages.SequenceEqual(new[] { 2, 1, 2 }))
            throw new InvalidOperationException("History preview did not return to its original PDF page.");
    }

    private static async Task VerifySwitchAsync(LearningWindow window, Guid documentId)
    {
        var fixture = new Window
        {
            Title = "Synthetic reader", ShowActivated = false, ShowInTaskbar = false,
            Width = 160, Height = 100, Opacity = 0
        };
        fixture.Show();
        try
        {
            var target = WindowTarget.TryCreate(new WindowInteropHelper(fixture).Handle)
                ?? throw new InvalidOperationException("Synthetic window unavailable.");
            window.WindowChoices.ItemsSource = new[] { target };
            window.WindowChoices.SelectedIndex = 0;
            if (!window.StartButton.IsEnabled || window.PauseButton.IsEnabled)
                throw new InvalidOperationException("Selecting a window started sharing without confirmation.");
            window.StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!window.PauseButton.IsEnabled || window.WindowChoices.IsEnabled)
                throw new InvalidOperationException("The confirmed window was not locked during sharing.");
            window.UpdateSummary(new ReadingLocation(documentId, 1, "page-1", 1));
            if (window.RetrySummaryButton.Visibility != Visibility.Visible)
                throw new InvalidOperationException("A failed summary could not be retried.");
            window.RetrySummaryButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!window.Summary.Text.Contains("Recovered summary") || window.RetrySummaryButton.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Summary retry did not restore the current reading points.");
            window.DetailButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (window.DetailButton.Content.ToString() != "重试讲解")
                throw new InvalidOperationException("Detail retry was not offered.");
            window.DetailButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!window.DetailText.Text.Contains("Recovered detail"))
                throw new InvalidOperationException("Detail retry failed.");
            window.UpdateSummary(new ReadingLocation(documentId, 1, "page-2", 1));
            if (window.RetrySummaryButton.Visibility != Visibility.Visible || window.DetailText.Text.Length != 0)
                throw new InvalidOperationException("Changing pages reused the previous explanation.");
            window.SwitchWindowButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (!window.WindowChoices.IsEnabled)
                await Task.Delay(10, timeout.Token);
            if (window.RetrySummaryButton.Visibility != Visibility.Collapsed ||
                window.WindowChoices.SelectedIndex != -1 || window.StartButton.IsEnabled ||
                window.PauseButton.IsEnabled || window.ExpandButton.Content.ToString() != "明惑 · 空闲")
                throw new InvalidOperationException("Switching failed to stop the old session and require new consent.");
        }
        finally
        {
            fixture.Close();
        }
    }

    private sealed class UnusedOcr : IWindowOcr
    {
        public Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> png, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Question retry must not start capture.");
    }

    private sealed class QuestionService(Guid documentId) : HttpMessageHandler
    {
        private string? original;
        private readonly Dictionary<Guid, string> explanations = new();
        public int Calls { get; private set; }
        public List<int> PreviewPages { get; } = [];
        public bool FailNext { get; set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var page = Enumerable.Range(1, 2).Single(number => request.RequestUri?.PathAndQuery ==
                    $"/v1/documents/{documentId:D}/anchors/page-{number}/preview?revision=1");
                PreviewPages.Add(page);
                // Synthetic one-pixel PNG for the WPF decoder.
                var image = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
                image.Headers.ContentType = new("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = image };
            }
            if (request.RequestUri?.AbsolutePath != $"/v1/documents/{documentId:D}/explanations")
                throw new InvalidOperationException("Unexpected question target.");
            var payload = await request.Content!.ReadAsStringAsync(token);
            using var json = JsonDocument.Parse(payload);
            var body = json.RootElement;
            var kind = body.GetProperty("kind").GetString();
            if (kind is "summary" or "detail")
            {
                var requestId = body.GetProperty("requestId").GetGuid();
                if (explanations.TryAdd(requestId, payload))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (explanations[requestId] != payload)
                    throw new InvalidOperationException("Explanation retry changed its original request.");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        requestId, kind, revision = 1, location = new { anchorId = "page-1" },
                        bullets = new[] { new { text = "Recovered summary" } },
                        answerSections = new[] { new { label = "sourceExplanation", text = "Recovered detail" } },
                        references = Array.Empty<object>()
                    }))
                };
            }
            Calls++;
            if (FailNext)
            {
                FailNext = false;
                original = payload;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (original != payload)
                throw new InvalidOperationException("Retry changed request identity, context or question.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    requestId = json.RootElement.GetProperty("requestId").GetGuid(),
                    kind = "question", revision = 1, location = new { anchorId = "page-1" },
                    answerSections = new[] { new { label = "sourceExplanation", text = "Synthetic answer" } },
                    references = Array.Empty<object>()
                })
            };
        }
    }
}
