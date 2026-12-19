using System.Net;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using Minghuo.App;
using Minghuo.Desktop.Core;

internal sealed class PreviewRetrySmoke : HttpMessageHandler
{
    private readonly List<string> paths = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        paths.Add(request.RequestUri!.PathAndQuery);
        return Task.FromResult(paths.Count == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    paragraphOrdinal = 2, sectionPath = Array.Empty<string>(), text = "second", truncated = false
                })
            });
    }

    public static async Task RunAsync(Guid id, InstallationIdentity identity)
    {
        using var handler = new PreviewRetrySmoke();
        using var client = new DocumentImportClient(new Uri("https://example.invalid"), identity, handler);
        var index = LocatorSmoke.MakeIndex("paragraph", [["first example"], ["second example"]], id);
        var window = new SourcePreviewWindow(client, index, "paragraph-2")
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (handler.paths.Count == 0 || !window.OpenAnchor.IsEnabled)
                await Task.Delay(10, timeout.Token);
            if (window.OpenAnchor.Content.ToString() != "重试预览" || !window.Position.Text.Contains("第 2 段"))
                throw new InvalidOperationException("Preview failure lost its location or retry action.");
            window.OpenAnchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!window.OpenAnchor.IsEnabled)
                await Task.Delay(10, timeout.Token);
            if (handler.paths.Count != 2 || handler.paths[0] != handler.paths[1] ||
                !handler.paths[1].EndsWith("/anchors/paragraph-2/preview?revision=1", StringComparison.Ordinal) ||
                window.Paragraph.Text != "second" || window.OpenAnchor.Content.ToString() != "查看位置")
                throw new InvalidOperationException("Preview retry failed to recover the selected paragraph.");
            window.Anchors.SelectedIndex = 0;
            if (window.Paragraph.Text.Length != 0 || window.Position.Text.Contains("第 2 段"))
                throw new InvalidOperationException("Changing anchors retained the previous preview.");
        }
        finally
        {
            window.Close();
        }
    }
}
