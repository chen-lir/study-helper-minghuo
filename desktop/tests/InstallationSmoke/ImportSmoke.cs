using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Minghuo.Desktop.Core;

internal static class ImportSmoke
{
    public static async Task RunAsync(InstallationIdentity identity, string directory)
    {
        var path = Path.Combine(directory, $"document-{Guid.NewGuid():N}.pdf");
        async Task CheckRejection(string file, string reason)
        {
            try { await DocumentImportClient.InspectAsync(file); }
            catch (ImportValidationException error) when (error.Message.Contains(reason) &&
                !error.Message.Contains(Path.GetFileName(file))) { return; }
            throw new InvalidOperationException("Missing local import rejection reason.");
        }
        await CheckRejection(Path.ChangeExtension(path, ".doc"), "仅支持");
        await File.WriteAllBytesAsync(path, []);
        await CheckRejection(path, "为空");
        await File.WriteAllTextAsync(path, "invalid");
        await CheckRejection(path, "扩展名");
        using (var large = File.OpenWrite(path))
            large.SetLength(50 * 1024 * 1024 + 1);
        await CheckRejection(path, "50 MiB");
        var content = new byte[150_123];
        "%PDF-1.7\nsynthetic desktop import fixture"u8.CopyTo(content);
        await File.WriteAllBytesAsync(path, content);
        var inspected = await DocumentImportClient.InspectAsync(path);
        var docId = Guid.NewGuid();
        var service = new Uri("https://example.invalid/");
        using var handler = new FixtureService(identity.Id, docId, content);
        using var importer = new DocumentImportClient(service, identity, handler);
        if (handler.Requests != 0 || inspected.SizeBytes != content.Length || inspected.Format != "pdf")
            throw new InvalidOperationException("Local inspection must not contact the service.");

        using var stop = new CancellationTokenSource();
        var interrupted = new UploadProgress(stop);
        try
        {
            await importer.ImportAsync(docId, inspected, "v1", stop.Token, interrupted);
            throw new InvalidOperationException("An interrupted upload was accepted.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (handler.Uploads != 0 || interrupted.Samples[^1] >= content.Length)
                throw new InvalidOperationException("Cancellation reported an incomplete upload as sent.");
        }

        var progress = new UploadProgress();
        handler.ConflictCode = "DELETE_PENDING";
        try
        {
            await importer.ImportAsync(docId, inspected, "v1");
            throw new InvalidOperationException("A deletion conflict was retried.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
        {
            if (handler.StatusReads != 0)
                throw new InvalidOperationException("An unrelated conflict triggered an upload retry.");
        }
        handler.ConflictCode = "REQUEST_IN_PROGRESS";
        var imported = await importer.ImportAsync(docId, inspected, "v1", uploadProgress: progress);
        var samples = progress.Samples;
        if (samples.Count < 3 || samples[0] != 0 || samples[^1] != content.Length ||
            samples.Zip(samples.Skip(1)).Any(pair => pair.First >= pair.Second))
            throw new InvalidOperationException("Upload progress did not track the bytes sent.");
        if (imported.State != "queued" || handler.Uploads != 1 || handler.StatusReads != 2)
            throw new InvalidOperationException("The source was not queued exactly once.");

        samples.Clear();
        var resumed = await importer.ImportAsync(docId, inspected, "v1", uploadProgress: progress);
        if (resumed.State != "queued" || handler.Uploads != 1 || samples.Count != 0)
            throw new InvalidOperationException("Resuming a queued import retransmitted source bytes.");

        using var concurrent = new FixtureService(identity.Id, docId, content)
        {
            ConflictCode = "REQUEST_IN_PROGRESS",
            QueuedDuringConflict = true
        };
        using var competingClient = new DocumentImportClient(service, identity, concurrent);
        var alreadyQueued = await competingClient.ImportAsync(docId, inspected, "v1", uploadProgress: progress);
        if (alreadyQueued.State != "queued" || concurrent.Uploads != 0 || samples.Count != 0)
            throw new InvalidOperationException("A concurrent upload was sent again after the status check.");

        var index = await importer.GetIndexAsync(docId, 1);
        if (index.DocumentId != docId || index.Revision != 1)
            throw new InvalidOperationException("The downloaded index has the wrong identity.");

        var preview = await importer.GetPreviewAsync(docId, 1, "paragraph-1");
        if (preview is not ParagraphPreview { Text: "Synthetic original", ParagraphOrdinal: 1 })
            throw new InvalidOperationException("The source paragraph was not validated.");
        handler.WrongParagraph = true;
        await MustReject(() => importer.GetPreviewAsync(docId, 1, "paragraph-1"));
        handler.WrongParagraph = false;

        var summaryId = Guid.NewGuid();
        var location = new ReadingLocation(docId, 1, "paragraph-1", 1.0);
        var points = await importer.GetReadingSummaryAsync(location, summaryId);
        if (!points.SequenceEqual(["Synthetic summary"]))
            throw new InvalidOperationException("The reading summary was not validated.");

        var detail = await importer.GetReadingDetailAsync(location, Guid.NewGuid());
        if (detail.Sections.Single().Label != "sourceExplanation" || detail.Reference?.AnchorId != "paragraph-1")
            throw new InvalidOperationException("The reading detail was not bound to its origin.");
        handler.WrongDetailAnchor = true;
        await MustReject(() => importer.GetReadingDetailAsync(location, Guid.NewGuid()));
        handler.WrongDetailAnchor = false;
        var answer = await importer.AskReadingQuestionAsync(location, Guid.NewGuid(), Guid.NewGuid(),
            "Synthetic question", [new ChatMessage("user", "Synthetic history")]);
        if (answer.Sections.Single().Text != "Synthetic detail" || answer.Reference?.AnchorId != "paragraph-1")
            throw new InvalidOperationException("The answer was not associated with the captured anchor.");

        handler.CorruptDigest = true;
        await MustReject(() => importer.GetIndexAsync(docId, 1));
        handler.CorruptDigest = false;
        handler.CorruptPostings = true;
        await MustReject(() => importer.GetIndexAsync(docId, 1));

        var before = handler.Requests;
        content[^1] ^= 1;
        await File.WriteAllBytesAsync(path, content);
        await MustReject(() => importer.ImportAsync(docId, inspected, "v1"));
        if (handler.Requests != before)
            throw new InvalidOperationException("A changed file must be rejected before a request is sent.");
    }

    private static async Task MustReject(Func<Task> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("A corrupt or changed document was accepted.");
        }
        catch (Exception error) when (error is InvalidDataException or DocumentSourceChangedException)
        {
        }
    }

    private sealed class UploadProgress(CancellationTokenSource? stop = null) : IProgress<long>
    {
        public List<long> Samples { get; } = [];

        public void Report(long sent)
        {
            Samples.Add(sent);
            if (sent > 0)
                stop?.Cancel();
        }
    }

    private sealed class FixtureService(Guid installationId, Guid docId, byte[] source) : HttpMessageHandler
    {
        private readonly string digest = Convert.ToHexStringLower(SHA256.HashData(source));

        public int Requests { get; private set; }
        public int Uploads { get; private set; }
        public int StatusReads { get; private set; }
        public string? ConflictCode { get; set; }
        public bool QueuedDuringConflict { get; init; }
        public bool CorruptDigest { get; set; }
        public bool CorruptPostings { get; set; }
        public bool WrongParagraph { get; set; }
        public bool WrongDetailAnchor { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (!request.Headers.GetValues("X-Installation-Id").SequenceEqual([installationId.ToString("D")]) ||
                request.Headers.Authorization?.Scheme != "Bearer" ||
                request.Headers.Authorization.Parameter?.Length != 64)
                throw new InvalidOperationException("Missing installation credentials.");

            var path = request.RequestUri?.PathAndQuery;
            var reservation = $"/v1/documents/{docId:D}";
            if (path == reservation && request.Method == HttpMethod.Put)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var body = json.RootElement;
                if (body.GetProperty("sha256").GetString() != digest ||
                    body.GetProperty("consentVersion").GetString() != "v1" ||
                    body.GetProperty("sizeBytes").GetInt64() != source.Length ||
                    body.GetProperty("displayName").GetString()?.Contains('/') != false ||
                    body.EnumerateObject().Count() != 5)
                    throw new InvalidOperationException("Invalid upload reservation.");
                return Status(Uploads == 0 ? HttpStatusCode.Created : HttpStatusCode.OK);
            }

            if (path == reservation + "/source" && request.Method == HttpMethod.Put)
            {
                if (ConflictCode is { } code)
                {
                    ConflictCode = null;
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = JsonContent.Create(new { code, retryable = true }, mediaType: new("application/problem+json"))
                    };
                }
                if (!request.Headers.GetValues("X-Content-SHA256").SequenceEqual([digest]) ||
                    request.Content?.Headers.ContentLength != source.Length ||
                    !(await request.Content.ReadAsByteArrayAsync(cancellationToken)).SequenceEqual(source))
                    throw new InvalidOperationException("Uploaded bytes differ from the reservation.");
                Uploads++;
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            if (path == reservation && request.Method == HttpMethod.Get)
            {
                StatusReads++;
                return Status(HttpStatusCode.OK);
            }
            if (path == reservation + "/index?revision=1" && request.Method == HttpMethod.Get)
                return IndexResponse();
            if (path == reservation + "/anchors/paragraph-1/preview?revision=1" && request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        paragraphOrdinal = WrongParagraph ? 2 : 1,
                        sectionPath = Array.Empty<string>(),
                        text = "Synthetic original",
                        truncated = false
                    }), System.Text.Encoding.UTF8, "application/json")
                };
            if (path == reservation + "/explanations" && request.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var body = json.RootElement;
                var kind = body.GetProperty("kind").GetString();
                if (body.EnumerateObject().Count() != (kind == "question" ? 7 : 4) ||
                    body.GetProperty("location").EnumerateObject().Count() != 1 ||
                    body.GetProperty("location").GetProperty("anchorId").GetString() != "paragraph-1")
                    throw new InvalidOperationException("The explanation transmitted non-location data.");
                if (kind == "question" && (body.GetProperty("chatEpoch").GetGuid() == Guid.Empty ||
                    body.GetProperty("question").GetString() != "Synthetic question" ||
                    body.GetProperty("history")[0].GetProperty("text").GetString() != "Synthetic history"))
                    throw new InvalidOperationException("Invalid explicit question context.");
                if (kind is "detail" or "question")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            requestId = body.GetProperty("requestId").GetGuid(),
                            kind, revision = 1, location = new { anchorId = "paragraph-1" },
                            answerSections = new[] { new { label = "sourceExplanation", text = "Synthetic detail" } },
                            references = new[] { new { anchorId = WrongDetailAnchor ? "paragraph-2" : "paragraph-1", label = "第 1 段" } }
                        }))
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        requestId = body.GetProperty("requestId").GetGuid(),
                        kind = "summary", revision = 1, location = new { anchorId = "paragraph-1" },
                        bullets = new[] { new { text = "Synthetic summary" } }
                    }))
                };
            }
            throw new InvalidOperationException("Unexpected import request.");
        }

        private HttpResponseMessage Status(HttpStatusCode status)
        {
            var state = Uploads > 0 || (QueuedDuringConflict && StatusReads > 0) ? "queued" : "awaiting_upload";
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = docId, displayName = "fixture.pdf", format = "pdf", state, stage = state,
                    revision = 0, updatedAt = DateTimeOffset.UnixEpoch
                }))
            };
        }

        private HttpResponseMessage IndexResponse()
        {
            var raw = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1, normVersion = "norm-v1", docId, revision = 1,
                anchors = new[] { new { id = "a1" } },
                spans = new[] { new { id = "s1", anchorId = "a1", ordinal = 1, features = new[] { "example" } } },
                postings = new { example = new[] { CorruptPostings ? 2 : 1 } }
            });
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
                gzip.Write(raw);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(compressed.ToArray())
            };
            response.Headers.Add("X-Index-SHA256",
                Convert.ToHexStringLower(SHA256.HashData(CorruptDigest ? [] : raw)));
            return response;
        }
    }
}
