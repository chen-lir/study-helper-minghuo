using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Minghuo.App;
using Minghuo.Desktop.Core;

internal static class LibrarySmoke
{
    public static async Task RunAsync(string directory)
    {
        var sourceDirectory = Path.GetFullPath(Path.Combine(directory, "library-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(sourceDirectory);
        var originalPath = Path.Combine(sourceDirectory, "synthetic-private-title.pdf");
        await File.WriteAllTextAsync(originalPath, "%PDF-1.7\nsynthetic local library");
        var original = await DocumentImportClient.InspectAsync(originalPath);
        const string origin = "https://example.invalid";
        var profile = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));
        var database = Path.Combine(sourceDirectory, profile, "library.sqlite3");
        var store = new LocalDocumentStore(database);
        var added = store.Add(original, "v1");
        var restored = new LocalDocumentStore(database).ReadAll().Single();
        if (restored.Id != added.Id || restored.Source.Path != originalPath ||
            restored.ConsentVersion != "v1" || restored.State != "awaiting_upload")
            throw new InvalidOperationException("The pending import did not survive reopening the database.");

        var copy = Path.Combine(sourceDirectory, "file-moved.pdf");
        File.Copy(originalPath, copy);
        var moved = store.Relocate(restored, await DocumentImportClient.InspectAsync(copy));
        if (moved.Source.DisplayName != original.DisplayName || store.ReadAll().Single().Source.Path != copy)
            throw new InvalidOperationException("Replacing a path changed the original document reservation.");

        var bytes = await File.ReadAllBytesAsync(database);
        if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(original.DisplayName)) >= 0 ||
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(copy)) >= 0)
            throw new InvalidOperationException("The local database contains unprotected source details.");

        await VerifyWindowAsync(sourceDirectory, origin);

        store.SaveStatus(new DocumentStatus(added.Id, original.DisplayName, "pdf", "queued", "queued",
            0, DateTimeOffset.UnixEpoch));
        store.SaveStatus(new DocumentStatus(added.Id, original.DisplayName, "pdf", "awaiting_upload", "awaiting_upload",
            0, DateTimeOffset.UnixEpoch.AddSeconds(-1)));
        if (store.ReadAll().Single().State != "queued")
            throw new InvalidOperationException("A delayed server status overwrote a newer state.");

        var failure = new DocumentStatus(added.Id, original.DisplayName, "pdf", "failed", "failed",
            0, DateTimeOffset.UnixEpoch.AddSeconds(2), "PARSER_TIMEOUT", true);
        store.SaveStatus(failure);
        var request = store.BeginAnalysisRetry(added.Id);
        var reopened = new LocalDocumentStore(database);
        reopened.SaveStatus(failure);
        if (request is null || reopened.BeginAnalysisRetry(added.Id) != request
            || reopened.ReadAll().Single() is not { ErrorCode: "PARSER_TIMEOUT", Retryable: true })
            throw new InvalidOperationException("The failed import did not retain its retry request after reopening.");
        reopened.SaveStatus(failure with { State = "queued", Retryable = false, UpdatedAt = failure.UpdatedAt.AddSeconds(1) });
        if (reopened.BeginAnalysisRetry(added.Id) is not null)
            throw new InvalidOperationException("A queued document can still be retried.");
        reopened.SaveStatus(failure with { UpdatedAt = failure.UpdatedAt.AddSeconds(2) });
        var next = reopened.BeginAnalysisRetry(added.Id);
        if (next is null || next == request)
            throw new InvalidOperationException("A later failure reused an already acknowledged request.");

        var epoch = reopened.GetChatEpoch(added.Id);
        var turn = new ReadingChatTurn(Guid.NewGuid(), 1, "page-7", "Synthetic private question", "Synthetic private answer");
        if (!reopened.SaveChatTurn(added.Id, epoch, turn) || reopened.SaveChatTurn(added.Id, epoch, turn) ||
            reopened.SaveChatTurn(added.Id, Guid.NewGuid(), turn with { RequestId = Guid.NewGuid() }))
            throw new InvalidOperationException("The chat epoch or duplicate request was not enforced.");
        var reloaded = new LocalDocumentStore(database);
        if (reloaded.GetChatEpoch(added.Id) != epoch || reloaded.ReadRecentChat(added.Id, 3).Single() != turn)
            throw new InvalidOperationException("The encrypted chat did not survive reopening.");
        var onDisk = await File.ReadAllBytesAsync(database);
        if (onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(turn.Question)) >= 0 ||
            onDisk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(turn.Answer)) >= 0)
            throw new InvalidOperationException("Chat plaintext was found in the SQLite data.");

        var other = reloaded.Add(original, "v1");
        var otherEpoch = reloaded.GetChatEpoch(other.Id);
        reloaded.SaveChatTurn(other.Id, otherEpoch, turn);
        reloaded.ClearChat(added.Id);
        var recovered = new LocalDocumentStore(database);
        var nextEpoch = recovered.GetChatEpoch(added.Id);
        var pending = recovered.ReadPendingChatClears(added.Id).Single();
        if (nextEpoch == epoch || pending.Epoch != epoch ||
            recovered.SaveChatTurn(added.Id, epoch, turn with { RequestId = Guid.NewGuid() }) ||
            recovered.ReadRecentChat(added.Id, 3).Count != 0 ||
            recovered.ReadRecentChat(other.Id, 3).Single() != turn)
            throw new InvalidOperationException("Chat cleanup did not isolate the old epoch and document.");

        var identity = InstallationIdentity.LoadOrCreate(Path.Combine(sourceDirectory, "cleanup-test.dpapi"));
        using var transport = new ChatClearHandler(pending);
        using var client = new DocumentImportClient(new Uri(origin), identity, transport);
        try
        {
            await client.SyncChatClearsAsync(recovered, CancellationToken.None);
            throw new InvalidOperationException("The offline cleanup unexpectedly succeeded.");
        }
        catch (HttpRequestException)
        {
            if (recovered.ReadPendingChatClears().Single() != pending)
                throw new InvalidOperationException("Failed cloud cleanup did not retain its receipt.");
        }
        transport.Available = true;
        await client.SyncChatClearsAsync(recovered, CancellationToken.None);
        if (recovered.ReadPendingChatClears().Count != 0 ||
            !recovered.SaveChatTurn(added.Id, nextEpoch, turn with { RequestId = Guid.NewGuid() }))
            throw new InvalidOperationException("Cleanup acknowledgment did not preserve the new epoch.");
    }

    private sealed class ChatClearHandler(PendingChatClear pending) : HttpMessageHandler
    {
        public bool Available { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = $"/v1/documents/{pending.DocumentId:D}/chat-receipts?epoch={pending.Epoch:D}";
            if (request.Method != HttpMethod.Delete || request.RequestUri?.PathAndQuery != path || request.Content is not null)
                throw new InvalidOperationException("Cleanup sent more than the document ID and old epoch.");
            return Task.FromResult(new HttpResponseMessage(Available ? HttpStatusCode.NoContent : HttpStatusCode.ServiceUnavailable));
        }
    }

    private static async Task VerifyWindowAsync(string directory, string origin)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow(origin, directory)
                {
                    ShowActivated = false, ShowInTaskbar = false, Opacity = 0
                };
                window.Loaded += (_, _) =>
                {
                    try
                    {
                        var grid = (DataGrid)window.FindName("Documents");
                        if (grid.Items.Count != 1)
                            throw new InvalidOperationException("The window did not load the saved document.");
                        grid.SelectedIndex = 0;
                        if (!((Button)window.FindName("ResumeButton")).IsEnabled)
                            throw new InvalidOperationException("The pending document cannot be resumed from the window.");
                        completion.TrySetResult();
                    }
                    catch (Exception error)
                    {
                        completion.TrySetException(error);
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }
                };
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
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("The desktop test window did not close.");
    }
}
