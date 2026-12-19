using System.IO;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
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
        var alternate = Directory.CreateDirectory(Path.Combine(sourceDirectory, "alternate"));
        var wrong = Path.Combine(alternate.FullName, original.DisplayName);
        await File.WriteAllTextAsync(wrong, "%PDF-1.7\nsynthetic local librarX");
        if (new FileInfo(wrong).Length != original.SizeBytes)
            throw new InvalidOperationException("Mismatch fixture must have the same length.");
        var choices = new Queue<string?>([wrong, null, wrong, copy]);
        string? SelectOriginal(string title)
        {
            if (!title.Contains(original.DisplayName) || title.Contains("不匹配") != (choices.Count % 2 == 1))
                throw new InvalidOperationException("Original file selection did not explain the mismatch.");
            return choices.Dequeue();
        }
        var cancelled = await MainWindow.ReselectOriginalAsync(store, restored, SelectOriginal, CancellationToken.None);
        if (cancelled is not null || store.ReadAll().Single().Source.Path != originalPath)
            throw new InvalidOperationException("Cancelling after a mismatch changed the approved import.");
        var moved = await MainWindow.ReselectOriginalAsync(store, restored, SelectOriginal, CancellationToken.None);
        if (moved is null || moved.Id != added.Id || choices.Count != 0)
            throw new InvalidOperationException("Reselecting the original did not preserve its identity.");
        if (moved.Source.DisplayName != original.DisplayName || store.ReadAll().Single().Source.Path != copy)
            throw new InvalidOperationException("Replacing a path changed the original document reservation.");

        var bytes = await File.ReadAllBytesAsync(database);
        if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(original.DisplayName)) >= 0 ||
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(copy)) >= 0)
            throw new InvalidOperationException("The local database contains unprotected source details.");

        await VerifyWindowAsync(sourceDirectory, origin, original);
        await VerifyStatusRefreshAsync(sourceDirectory, original);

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

        // Reopen a version 4 database with existing documents and chats before removing one.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
        {
            db.Open();
            using var migration = db.CreateCommand();
            migration.CommandText = "DROP TABLE badge_position; DROP TABLE document_removals; PRAGMA user_version = 4;";
            migration.ExecuteNonQuery();
        }
        var migrated = new LocalDocumentStore(database);
        migrated.SaveBadgePosition(true, 0.25);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
        {
            db.Open();
            using var migration = db.CreateCommand();
            migration.CommandText = "ALTER TABLE badge_position DROP COLUMN monitor; PRAGMA user_version = 6;";
            migration.ExecuteNonQuery();
        }
        migrated = new LocalDocumentStore(database);
        if (migrated.ReadBadgePosition() != (true, 0.25, (string?)null))
            throw new InvalidOperationException("The version 6 badge position was lost during migration.");
        migrated.ClearChat(added.Id);
        var lateEpoch = migrated.GetChatEpoch(added.Id);
        migrated.SaveChatTurn(added.Id, lateEpoch, turn);
        migrated.Remove(added.Id);
        migrated.Remove(added.Id);
        migrated.SaveStatus(failure);
        var afterRemoval = new LocalDocumentStore(database);
        if (afterRemoval.ReadAll().Single().Id != other.Id || afterRemoval.ReadRecentChat(other.Id, 3).Single() != turn ||
            afterRemoval.ReadRecentChat(added.Id, 3).Count != 0 || afterRemoval.ReadPendingChatClears().Count != 0 ||
            afterRemoval.SaveChatTurn(added.Id, lateEpoch, turn) || afterRemoval.BeginAnalysisRetry(added.Id) is not null ||
            afterRemoval.ReadPendingRemovals().Single() != new PendingDocumentRemoval(added.Id, null))
            throw new InvalidOperationException("Removal did not leave only the pending identifier and the other document.");
        if ((await DocumentImportClient.InspectAsync(originalPath)).Sha256 != original.Sha256 ||
            (await DocumentImportClient.InspectAsync(copy)).Sha256 != original.Sha256)
            throw new InvalidOperationException("Removing a document changed its original file.");

        using var deletionTransport = new RemovalHandler(added.Id);
        using var remover = new DocumentImportClient(new Uri(origin), identity, deletionTransport);
        if (await remover.SyncDocumentRemovalsAsync(afterRemoval, CancellationToken.None) ||
            afterRemoval.ReadPendingRemovals().Single().OperationId is not null)
            throw new InvalidOperationException("An offline request cleared the local deletion record.");

        deletionTransport.Mode = "accepted";
        if (!await remover.SyncDocumentRemovalsAsync(afterRemoval, CancellationToken.None))
            throw new InvalidOperationException("An accepted deletion failed to synchronize.");
        afterRemoval = new LocalDocumentStore(database);
        if (afterRemoval.ReadPendingRemovals().Single().OperationId != deletionTransport.OperationId)
            throw new InvalidOperationException("Reopening the library lost the server operation ID.");

        deletionTransport.Mode = "proxy404";
        if (await remover.SyncDocumentRemovalsAsync(afterRemoval, CancellationToken.None) ||
            afterRemoval.ReadPendingRemovals().Count != 1)
            throw new InvalidOperationException("A generic 404 was accepted as proof of deletion.");

        deletionTransport.Mode = "deleted";
        if (!await remover.SyncDocumentRemovalsAsync(afterRemoval, CancellationToken.None) ||
            afterRemoval.ReadPendingRemovals().Count != 0)
            throw new InvalidOperationException("The valid deletion receipt was not acknowledged.");

        var expired = afterRemoval.Add(original, "v1");
        afterRemoval.Remove(expired.Id);
        afterRemoval.RecordRemovalOperation(expired.Id, Guid.NewGuid());
        using var expiryTransport = new RemovalHandler(expired.Id) { Mode = "expired" };
        using var expiryClient = new DocumentImportClient(new Uri(origin), identity, expiryTransport);
        if (!await expiryClient.SyncDocumentRemovalsAsync(afterRemoval, CancellationToken.None) ||
            afterRemoval.ReadPendingRemovals().Count != 0)
            throw new InvalidOperationException("The expired receipt was not cleared after checking document absence.");
    }

    private sealed class RemovalHandler(Guid documentId) : HttpMessageHandler
    {
        public Guid OperationId { get; } = Guid.NewGuid();
        public string Mode { get; set; } = "offline";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = $"/v1/documents/{documentId:D}";
            var target = request.RequestUri?.PathAndQuery;
            if (request.Content is not null || request.Headers.Authorization is null)
                throw new InvalidOperationException("Deletion requests must authenticate and send no content.");
            var response = (Mode, request.Method, target) switch
            {
                ("offline", var method, var route) when method == HttpMethod.Delete && route == path =>
                    new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                ("accepted", var method, var route) when method == HttpMethod.Delete && route == path =>
                    new HttpResponseMessage(HttpStatusCode.Accepted)
                    { Content = JsonContent.Create(new { operationId = OperationId, state = "deleting" }) },
                ("deleted", var method, var route) when method == HttpMethod.Get && route == path + "/deletion" =>
                    new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new { operationId = OperationId, receiptId = OperationId, state = "deleted" }) },
                ("expired", var method, var route) when method == HttpMethod.Get && route == path =>
                    new HttpResponseMessage(HttpStatusCode.NotFound)
                    { Content = JsonContent.Create(new { code = "DOCUMENT_NOT_FOUND" }, mediaType: new("application/problem+json")) },
                ("proxy404" or "expired", var method, var route) when
                    (method == HttpMethod.Get && route == path + "/deletion") ||
                    (route == path && (method == HttpMethod.Delete || method == HttpMethod.Get)) =>
                    new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => throw new InvalidOperationException("Unexpected deletion request.")
            };
            return Task.FromResult(response);
        }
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

    private static async Task VerifyStatusRefreshAsync(string directory, ImportSource original)
    {
        var library = new LocalDocumentStore(Path.Combine(directory, "refresh.sqlite3"));
        var records = Enumerable.Range(0, 5).Select(_ => library.Add(original, "v1")).ToArray();
        var identity = InstallationIdentity.LoadOrCreate(Path.Combine(directory, "refresh.dpapi"));
        using var handler = new StatusService(records);
        using var service = new DocumentImportClient(new Uri("https://example.invalid"), identity, handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var refresh = MainWindow.RefreshStatusesAsync(library, service, records, deadline.Token);
        await handler.ThreeStarted.Task.WaitAsync(deadline.Token);
        handler.Release.SetResult();
        var failures = await refresh;
        var saved = library.ReadAll().ToDictionary(record => record.Id);
        if (!failures.SetEquals([records[0].Id, records[2].Id, records[3].Id]) || saved[records[4].Id].State != "ready" ||
            records.Take(4).Any(record => saved[record.Id].State != record.State))
            throw new InvalidOperationException("A failed status request disrupted other documents.");
        using var blocked = new StatusService(records);
        using var pending = new DocumentImportClient(new Uri("https://example.invalid"), identity, blocked);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var inFlight = MainWindow.RefreshStatusesAsync(library, pending, records, stop.Token);
        await blocked.ThreeStarted.Task.WaitAsync(deadline.Token);
        stop.Cancel();
        try
        {
            await inFlight.WaitAsync(deadline.Token);
            throw new InvalidOperationException("Active status queries ignored cancellation.");
        }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
        if (blocked.Started != 3 || library.ReadAll().Any(row => row.State != saved[row.Id].State))
            throw new InvalidOperationException("Cancellation started queued requests or changed saved states.");
        try
        {
            await MainWindow.RefreshStatusesAsync(library, service, records, stop.Token);
            throw new InvalidOperationException("Status refresh swallowed caller cancellation.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private sealed class StatusService(LocalDocument[] records) : HttpMessageHandler
    {
        public TaskCompletionSource ThreeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int active;
        private int started;
        public int Started => Volatile.Read(ref started);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            try
            {
                Interlocked.Increment(ref started);
                var count = Interlocked.Increment(ref active);
                if (count > 3)
                    throw new InvalidOperationException("Too many concurrent status requests.");
                if (count == 3)
                    ThreeStarted.TrySetResult();
                await Release.Task.WaitAsync(token);
                return Respond(request);
            }
            finally { Interlocked.Decrement(ref active); }
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var i = Array.FindIndex(records, record => request.RequestUri?.AbsolutePath == $"/v1/documents/{record.Id:D}");
            return i switch
            {
                0 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                1 => new HttpResponseMessage(HttpStatusCode.NotFound),
                2 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") },
                3 => throw new TaskCanceledException("Synthetic timeout"),
                4 => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new DocumentStatus(records[i].Id, "sample.pdf", "pdf",
                        "ready", "ready", 1, DateTimeOffset.UtcNow))
                },
                _ => throw new InvalidOperationException("Unexpected document status request.")
            };
        }
    }

    private sealed class RefreshService : HttpMessageHandler
    {
        public TaskCompletionSource ResumeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requests;
        public int Requests => Volatile.Read(ref requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.StartsWith("/v1/installations/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Created);
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.StartsWith("/v1/documents/", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected refresh request.");
            var attempt = Interlocked.Increment(ref requests);
            if (attempt is 1 or 3)
            {
                (attempt == 1 ? Started : ResumeStarted).SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (attempt >= 4)
            {
                var id = Guid.Parse(request.RequestUri.Segments[^1]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new DocumentStatus(id, "sample.pdf", "pdf", "queued", "queued",
                        0, DateTimeOffset.UnixEpoch))
                };
            }
            // This pending import has no server reservation yet.
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static async Task VerifyRefreshButtonAsync(MainWindow window, RefreshService handler)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var button = window.RefreshButton;
        void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click();
        await handler.Started.Task.WaitAsync(timeout.Token);
        if (!button.IsEnabled || button.Content.ToString() != "停止查询" || !window.Message.Text.Contains("正在查询 1 份"))
            throw new InvalidOperationException("Active status refresh has no cancel action.");
        Click();
        while (!button.IsEnabled)
            await Task.Delay(10, timeout.Token);
        if (button.Content.ToString() != "刷新状态" || !window.Message.Text.Contains("已停止查询") ||
            !window.ResumeButton.IsEnabled || window.Documents.SelectedIndex != 0)
            throw new InvalidOperationException("Cancelling refresh lost the selected pending import.");
        Click();
        while (!button.IsEnabled || button.Content.ToString() != "刷新状态")
            await Task.Delay(10, timeout.Token);
        if (handler.Requests != 2 || !window.Message.Text.Contains("已完成 1 份") || !window.ResumeButton.IsEnabled)
            throw new InvalidOperationException("Manual refresh did not recover after cancellation.");

        window.ResumeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await handler.ResumeStarted.Task.WaitAsync(timeout.Token);
        if (!window.CancelUploadButton.IsEnabled || window.UploadPanel.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Cloud verification cannot be cancelled.");
        window.CancelUploadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (!window.ResumeButton.IsEnabled)
            await Task.Delay(10, timeout.Token);
        if (window.UploadPanel.Visibility != Visibility.Collapsed || !window.Message.Text.Contains("已停止"))
            throw new InvalidOperationException("Cancelled verification did not restore the pending import.");
        window.ResumeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (!window.ImportButton.IsEnabled)
            await Task.Delay(10, timeout.Token);
        if (window.ResumeButton.IsEnabled || !window.Message.Text.Contains("无需重复上传") ||
            window.UploadPanel.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Resume failed to recognize the existing cloud upload.");
    }

    private static async Task VerifyWindowAsync(string directory, string origin, ImportSource original)
    {
        using var handler = new RefreshService();
        await RunWindowAsync(origin, directory, () => handler, async window =>
        {
            if (!window.RemoveButton.IsEnabled)
                throw new InvalidOperationException("The selected document cannot be removed from the window.");
            await VerifyRefreshButtonAsync(window, handler);
            await QuestionRetrySmoke.RunAsync(directory, original);
        }, TimeSpan.FromSeconds(10));
    }

    internal static async Task RunWindowAsync(string origin, string directory, Func<HttpMessageHandler> transport,
        Func<MainWindow, Task> verify, TimeSpan timeout)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow(origin, directory,
                    (service, identity) => new DocumentImportClient(service, identity, transport()))
                {
                    ShowActivated = false, ShowInTaskbar = false, Opacity = 0
                };
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        var grid = window.Documents;
                        if (grid.Items.Count != 1)
                            throw new InvalidOperationException("The window did not load the saved document.");
                        grid.SelectedIndex = 0;
                        if (!window.ResumeButton.IsEnabled)
                            throw new InvalidOperationException("The pending document cannot be resumed from the window.");
                        await verify(window);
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
        await completion.Task.WaitAsync(timeout);
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("The desktop test window did not close.");
    }
}
