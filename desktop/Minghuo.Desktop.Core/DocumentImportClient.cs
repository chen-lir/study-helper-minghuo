using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minghuo.Desktop.Core;

public sealed class ImportSource
{
    internal ImportSource(string path, string displayName, string format, long sizeBytes, string sha256)
    {
        Path = path;
        DisplayName = displayName;
        Format = format;
        SizeBytes = sizeBytes;
        Sha256 = sha256;
    }

    internal string Path { get; }
    public string DisplayName { get; }
    public string Format { get; }
    public long SizeBytes { get; }
    public string Sha256 { get; }
}

public sealed class ImportValidationException : IOException
{
    internal ImportValidationException(string message) : base(message) { }
}

public sealed class DocumentSourceChangedException() : IOException("The selected document has changed.")
{
}

public sealed record DocumentStatus(
    Guid Id, string DisplayName, string Format, string State, string Stage, int Revision, DateTimeOffset UpdatedAt,
    string? ErrorCode = null, bool Retryable = false);

public sealed record ChatMessage(string Role, string Text);
public sealed record ExplanationSection(string Label, string Text);
public sealed record ExplanationReference(string AnchorId, string Label);
public sealed record ReadingDetail(IReadOnlyList<ExplanationSection> Sections, ExplanationReference? Reference);

public abstract record SourcePreview;
public sealed record PdfPagePreview(byte[] Png) : SourcePreview;
public sealed record ParagraphPreview(int ParagraphOrdinal, string[] SectionPath, string Text, bool Truncated)
    : SourcePreview;

public sealed class DocumentImportClient : IDisposable
{
    private const int MaxSourceBytes = 50 * 1024 * 1024;
    private const int MaxIndexBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;
    private readonly Uri service;
    private readonly InstallationIdentity identity;

    public DocumentImportClient(Uri service, InstallationIdentity identity) : this(service, identity,
        new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
    }

    internal DocumentImportClient(Uri service, InstallationIdentity identity, HttpMessageHandler handler)
    {
        this.service = service;
        this.identity = identity;
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => client.Dispose();

    public async Task RegisterAsync(CancellationToken cancellationToken = default)
    {
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        await identity.RegisterAsync(client, service, deadline.Token);
    }

    public static async Task<ImportSource> InspectAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        var format = extension switch
        {
            ".pdf" => "pdf",
            ".docx" => "docx",
            _ => throw new ImportValidationException("仅支持 PDF 和 DOCX 文件。请先将其他格式另存为 PDF 或 DOCX。")
        };

        await using var stream = OpenSource(fullPath);
        var size = stream.Length;
        if (size == 0)
            throw new ImportValidationException("文件为空，请确认文件已保存或下载完成。");
        if (size > MaxSourceBytes)
            throw new ImportValidationException($"文件超过 {MaxSourceBytes / 1024 / 1024} MiB，请压缩或拆分后再导入。");

        var prefix = new byte[5];
        var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, cancellationToken);
        if (read != prefix.Length || (format == "pdf"
                ? !prefix.AsSpan().SequenceEqual("%PDF-"u8)
                : !prefix.AsSpan(0, 4).SequenceEqual("PK\u0003\u0004"u8)))
            throw new ImportValidationException("文件内容与扩展名不符，请用原应用重新导出 PDF 或 DOCX 文件。");

        stream.Position = 0;
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return new ImportSource(fullPath, Path.GetFileName(fullPath), format, size, Convert.ToHexStringLower(hash));
    }

    public async Task<DocumentStatus> ImportAsync(
        Guid documentId, ImportSource source, string consentVersion, CancellationToken cancellationToken = default,
        IProgress<long>? uploadProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consentVersion);
        if (documentId == Guid.Empty)
            throw new ArgumentException("A persistent document ID is required.", nameof(documentId));
        if (source.SizeBytes is < 1 or > MaxSourceBytes)
            throw new InvalidDataException("Invalid document size.");

        await using var file = OpenSource(source.Path);
        if (file.Length != source.SizeBytes)
            throw new DocumentSourceChangedException();
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
        if (!string.Equals(digest, source.Sha256, StringComparison.Ordinal))
            throw new DocumentSourceChangedException();

        var route = DocumentPath(documentId);
        using (var reserve = identity.CreateRequest(service, HttpMethod.Put, route))
        {
            reserve.Content = JsonContent.Create(new
            {
                source.DisplayName,
                source.Format,
                source.SizeBytes,
                source.Sha256,
                ConsentVersion = consentVersion
            }, options: JsonOptions);
            using var reply = await SendAsync(reserve, cancellationToken);
            var status = await ReadStatusAsync(reply, documentId, cancellationToken);
            if (status.State != "awaiting_upload")
                return status;
        }

        using var deadline = Deadline(cancellationToken, TimeSpan.FromMinutes(5));
        for (var attempt = 0; ; attempt++)
        {
            using var upload = identity.CreateRequest(service, HttpMethod.Put, route + "/source");
            upload.Headers.Add("X-Content-SHA256", digest);
            upload.Content = new UploadContent(file, uploadProgress);
            upload.Content.Headers.ContentLength = source.SizeBytes;
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var reply = await client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (reply.IsSuccessStatusCode)
                break;
            if (attempt >= 3 || !await IsBusyUploadAsync(reply, deadline.Token))
                throw new HttpRequestException("The document upload failed.", null, reply.StatusCode);

            // A cancelled upload can still be rolling back on the server.
            await Task.Delay(TimeSpan.FromMilliseconds(250 << attempt), deadline.Token);
            var current = await GetStatusAsync(documentId, deadline.Token);
            if (current.State != "awaiting_upload")
                return current;
        }

        return await GetStatusAsync(documentId, cancellationToken);
    }

    private static async Task<bool> IsBusyUploadAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode != HttpStatusCode.Conflict ||
            response.Content.Headers.ContentType?.MediaType != "application/problem+json")
            return false;
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var payload = await ReadBoundedAsync(stream, 4096, token);
        using var json = await JsonDocument.ParseAsync(payload, cancellationToken: token);
        var problem = json.RootElement;
        return problem.ValueKind == JsonValueKind.Object &&
            problem.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
            code.GetString() == "REQUEST_IN_PROGRESS" &&
            problem.TryGetProperty("retryable", out var retryable) && retryable.ValueKind == JsonValueKind.True;
    }

    private sealed class UploadContent(FileStream file, IProgress<long>? progress) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = file.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            file.Position = 0;
            var buffer = new byte[64 * 1024];
            progress?.Report(0);
            while (file.Position < file.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0)
                    throw new EndOfStreamException();
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                progress?.Report(file.Position);
            }
        }
    }

    public async Task RetryAnalysisAsync(Guid documentId, Guid requestId, CancellationToken cancellationToken = default)
    {
        if (requestId == Guid.Empty)
            throw new ArgumentException("A persistent retry request ID is required.", nameof(requestId));
        using var request = identity.CreateRequest(service, HttpMethod.Post, DocumentPath(documentId) + "/retry");
        request.Content = JsonContent.Create(new { RequestId = requestId }, options: JsonOptions);
        using var reply = await SendAsync(request, cancellationToken);
    }

    public async Task<DocumentStatus> GetStatusAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        using var request = identity.CreateRequest(service, HttpMethod.Get, DocumentPath(documentId));
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        using var reply = await SendAsync(request, deadline.Token);
        return await ReadStatusAsync(reply, documentId, deadline.Token);
    }

    public async Task<VerifiedDocumentIndex> GetIndexAsync(
        Guid documentId, int revision, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        using var request = identity.CreateRequest(service, HttpMethod.Get,
            FormattableString.Invariant($"{DocumentPath(documentId)}/index?revision={revision}"));
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        using var reply = await SendAsync(request, deadline.Token);
        if (!reply.Headers.TryGetValues("X-Index-SHA256", out var values))
            throw new InvalidDataException("The document index has no digest.");
        var hashes = values.ToArray();
        if (hashes.Length != 1 || hashes[0].Length != 64 || !hashes[0].All(Uri.IsHexDigit))
            throw new InvalidDataException("The document index has an invalid digest.");

        await using var wire = await reply.Content.ReadAsStreamAsync(deadline.Token);
        using var compressed = await ReadBoundedAsync(wire, MaxIndexBytes + 1024 * 1024, deadline.Token);
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var payload = await ReadBoundedAsync(gzip, MaxIndexBytes, deadline.Token);
        var computed = SHA256.HashData(payload.GetBuffer().AsSpan(0, (int)payload.Length));
        if (!CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(hashes[0])))
            throw new InvalidDataException("The document index digest does not match.");

        using var json = await JsonDocument.ParseAsync(payload, cancellationToken: deadline.Token);
        return VerifiedDocumentIndex.Parse(json.RootElement, documentId, revision);
    }

    public async Task<IReadOnlyList<string>> GetReadingSummaryAsync(
        ReadingLocation location, Guid requestId, CancellationToken cancellationToken = default)
    {
        using var json = await ReadExplanationAsync(location, requestId, "summary", cancellationToken);
        try
        {
            var value = json.RootElement;
            var items = value.GetProperty("bullets").EnumerateArray()
                .Select(item => item.GetProperty("text").GetString()).ToArray();
            if (items.Length is < 1 or > 3 || items.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 360))
                throw new InvalidDataException("Invalid reading summary.");
            return items.Select(item => item!).ToArray();
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid reading summary response.", error);
        }
    }

    public async Task<ReadingDetail> GetReadingDetailAsync(
        ReadingLocation location, Guid requestId, CancellationToken cancellationToken = default)
    {
        using var json = await ReadExplanationAsync(location, requestId, "detail", cancellationToken);
        return ParseDetail(json.RootElement, location);
    }

    public async Task SyncChatClearsAsync(LocalDocumentStore store, CancellationToken cancellationToken,
        Guid? documentId = null)
    {
        foreach (var pending in store.ReadPendingChatClears(documentId))
        {
            using var request = identity.CreateRequest(service, HttpMethod.Delete,
                $"{DocumentPath(pending.DocumentId)}/chat-receipts?epoch={pending.Epoch:D}");
            using var reply = await SendAsync(request, cancellationToken);
            if (reply.StatusCode != HttpStatusCode.NoContent)
                throw new InvalidDataException("The server did not confirm chat cleanup.");
            store.AcknowledgeChatClear(pending);
        }
    }

    public async Task<bool> SyncDocumentRemovalsAsync(LocalDocumentStore store, CancellationToken cancellationToken)
    {
        var hasFailure = false;
        foreach (var pending in store.ReadPendingRemovals())
        {
            try
            {
                if (!await SyncDocumentRemovalAsync(store, pending, cancellationToken))
                    hasFailure = true;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is (HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException))
            {
                hasFailure = true;
            }
        }
        return !hasFailure;
    }

    private async Task<bool> SyncDocumentRemovalAsync(LocalDocumentStore store, PendingDocumentRemoval pending,
        CancellationToken cancellationToken)
    {
        var path = DocumentPath(pending.DocumentId);
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        var status = pending.OperationId.HasValue
            ? await ReadRemovalAsync(HttpMethod.Get, path + "/deletion", deadline.Token) : null;
        status ??= await ReadRemovalAsync(HttpMethod.Delete, path, deadline.Token);
        if (status is null)
        {
            using var request = identity.CreateRequest(service, HttpMethod.Get, path);
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!await IsMissingDocumentAsync(reply, deadline.Token))
                return false;
            store.AcknowledgeRemoval(pending.DocumentId);
            return true;
        }

        if (pending.OperationId is Guid expected && status.OperationId != expected)
            throw new InvalidDataException("The document deletion operation changed unexpectedly.");
        if (status.State == "deleted")
            store.AcknowledgeRemoval(pending.DocumentId);
        else if (!pending.OperationId.HasValue)
            store.RecordRemovalOperation(pending.DocumentId, status.OperationId);
        return status.ErrorCode is null;
    }

    private static async Task<bool> IsMissingDocumentAsync(HttpResponseMessage reply, CancellationToken token)
    {
        var expected = reply.StatusCode switch
        {
            HttpStatusCode.NotFound => "DOCUMENT_NOT_FOUND",
            HttpStatusCode.Gone => "DOCUMENT_DELETED",
            _ => null
        };
        if (expected is null || reply.Content.Headers.ContentType?.MediaType != "application/problem+json")
            return false;
        await using var source = await reply.Content.ReadAsStreamAsync(token);
        using var data = await ReadBoundedAsync(source, 4096, token);
        using var problem = await JsonDocument.ParseAsync(data, cancellationToken: token);
        return problem.RootElement.ValueKind == JsonValueKind.Object &&
            problem.RootElement.TryGetProperty("code", out var code) &&
            code.ValueKind == JsonValueKind.String && code.GetString() == expected;
    }

    private async Task<RemovalStatus?> ReadRemovalAsync(HttpMethod method, string path, CancellationToken token)
    {
        using var request = identity.CreateRequest(service, method, path);
        using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (reply.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (reply.StatusCode != HttpStatusCode.OK && (method != HttpMethod.Delete || reply.StatusCode != HttpStatusCode.Accepted))
            throw new HttpRequestException("The server could not confirm document deletion.", null, reply.StatusCode);

        await using var source = await reply.Content.ReadAsStreamAsync(token);
        using var data = await ReadBoundedAsync(source, 4096, token);
        var status = await JsonSerializer.DeserializeAsync<RemovalStatus>(data, JsonOptions, token);
        if (status is null || status.OperationId == Guid.Empty || status.State is not ("deleting" or "deleted") ||
            (status.State == "deleted" && (reply.StatusCode != HttpStatusCode.OK || status.ReceiptId != status.OperationId)) ||
            (status.State == "deleting" && method == HttpMethod.Delete && reply.StatusCode != HttpStatusCode.Accepted))
            throw new InvalidDataException("Invalid document deletion status.");
        return status;
    }

    private sealed record RemovalStatus(Guid OperationId, string State, Guid? ReceiptId, string? ErrorCode);

    public async Task<ReadingDetail> AskReadingQuestionAsync(ReadingLocation location, Guid requestId, Guid chatEpoch,
        string question, IReadOnlyList<ChatMessage> history, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        if (question.Length > 2000 || history.Count > 6 || history.Sum(item => item.Text.Length) > 6000)
            throw new ArgumentException("The question or its context exceeds the allowed size.");
        var payload = new
        {
            requestId, location.Revision, kind = "question", location = new { location.AnchorId },
            chatEpoch, question, history
        };
        using var json = await ReadExplanationAsync(location, requestId, "question", cancellationToken, payload);
        return ParseDetail(json.RootElement, location);
    }

    private static ReadingDetail ParseDetail(JsonElement value, ReadingLocation location)
    {
        try
        {
            var sections = value.GetProperty("answerSections").EnumerateArray()
                .Select(item => new ExplanationSection(item.GetProperty("label").GetString() ?? "",
                    item.GetProperty("text").GetString() ?? "")).ToArray();
            if (sections.Length is < 1 or > 6 ||
                sections.Any(item => item.Label is not ("sourceExplanation" or "supplement" or "uncertainty") ||
                    string.IsNullOrWhiteSpace(item.Text) || item.Text.Length > 1800))
                throw new InvalidDataException("Invalid reading explanation sections.");
            ExplanationReference? reference = null;
            foreach (var item in value.GetProperty("references").EnumerateArray())
            {
                var anchor = item.GetProperty("anchorId").GetString();
                var label = item.GetProperty("label").GetString();
                if (anchor != location.AnchorId || string.IsNullOrWhiteSpace(label) || label.Length > 160)
                    throw new InvalidDataException("The explanation reference has an unexpected anchor.");
                reference ??= new ExplanationReference(anchor!, label);
            }
            return new ReadingDetail(sections, reference);
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid reading explanation response.", error);
        }
    }

    private async Task<JsonDocument> ReadExplanationAsync(ReadingLocation location, Guid requestId, string kind,
        CancellationToken cancellationToken, object? payload = null)
    {
        using var request = identity.CreateRequest(service, HttpMethod.Post,
            DocumentPath(location.DocumentId) + "/explanations");
        request.Content = JsonContent.Create(payload ?? new
        {
            requestId, location.Revision, kind, location = new { location.AnchorId }
        }, options: JsonOptions);
        var timeout = TimeSpan.FromSeconds(kind == "summary" ? 20 : 45);
        using var deadline = Deadline(cancellationToken, timeout);
        using var reply = await SendAsync(request, deadline.Token, timeout);
        await using var wire = await reply.Content.ReadAsStreamAsync(deadline.Token);
        using var data = await ReadBoundedAsync(wire, 64 * 1024, deadline.Token);
        var json = await JsonDocument.ParseAsync(data, cancellationToken: deadline.Token);
        try
        {
            var value = json.RootElement;
            if (value.GetProperty("requestId").GetGuid() != requestId ||
                value.GetProperty("revision").GetInt32() != location.Revision ||
                value.GetProperty("kind").GetString() != kind ||
                value.GetProperty("location").GetProperty("anchorId").GetString() != location.AnchorId)
                throw new InvalidDataException("The explanation belongs to a different request or location.");
            return json;
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
        {
            json.Dispose();
            throw new InvalidDataException("Invalid reading explanation response.", error);
        }
    }

    public async Task<SourcePreview> GetPreviewAsync(
        Guid documentId, int revision, string anchorId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        ArgumentException.ThrowIfNullOrWhiteSpace(anchorId);
        if (!Regex.IsMatch(anchorId, @"\A(?:page|paragraph)-[1-9][0-9]{0,5}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Invalid anchor identifier.", nameof(anchorId));

        var path = FormattableString.Invariant(
            $"{DocumentPath(documentId)}/anchors/{Uri.EscapeDataString(anchorId)}/preview?revision={revision}");
        using var request = identity.CreateRequest(service, HttpMethod.Get, path);
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        using var reply = await SendAsync(request, deadline.Token);
        var mediaType = reply.Content.Headers.ContentType?.MediaType;
        await using var stream = await reply.Content.ReadAsStreamAsync(deadline.Token);
        if (mediaType == "image/png" && anchorId.StartsWith("page-", StringComparison.Ordinal))
        {
            using var payload = await ReadBoundedAsync(stream, 16 * 1024 * 1024, deadline.Token);
            return ValidatePng(payload.ToArray());
        }
        if (mediaType != "application/json")
            throw new InvalidDataException("The server returned an unsupported preview.");
        using var json = await ReadBoundedAsync(stream, 256 * 1024, deadline.Token);
        var preview = await JsonSerializer.DeserializeAsync<ParagraphPreview>(json, JsonOptions, deadline.Token);
        if (preview is null || preview.ParagraphOrdinal < 1 || preview.Text is null || preview.SectionPath is null ||
            !string.Equals(anchorId, FormattableString.Invariant($"paragraph-{preview.ParagraphOrdinal}"), StringComparison.Ordinal))
            throw new InvalidDataException("The server returned an invalid paragraph preview.");
        return preview;
    }

    private static PdfPagePreview ValidatePng(byte[] payload)
    {
        if (payload.Length < 33 || !payload.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !payload.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16, 4)) is < 1 or > 1600 ||
            BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(20, 4)) is < 1 or > 1600)
            throw new InvalidDataException("The server returned an invalid PDF page image.");
        return new PdfPagePreview(payload);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var deadline = Deadline(cancellationToken, timeout ?? TimeSpan.FromSeconds(20));
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
            throw new HttpRequestException("The document request failed.", null, response.StatusCode);
    }

    private static async Task<DocumentStatus> ReadStatusAsync(
        HttpResponseMessage response, Guid expected, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(cancellationToken, TimeSpan.FromSeconds(20));
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var payload = await ReadBoundedAsync(stream, 256 * 1024, deadline.Token);
        var status = await JsonSerializer.DeserializeAsync<DocumentStatus>(payload, JsonOptions, deadline.Token);
        if (status is null || status.Id != expected || string.IsNullOrWhiteSpace(status.State))
            throw new InvalidDataException("The server returned an invalid document status.");
        return status;
    }

    private static async Task<MemoryStream> ReadBoundedAsync(
        Stream source, int limit, CancellationToken cancellationToken)
    {
        var target = new MemoryStream();
        try
        {
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
            {
                if (target.Length + count > limit)
                    throw new InvalidDataException("The server response exceeds the allowed size.");
                target.Write(buffer, 0, count);
            }
            target.Position = 0;
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static CancellationTokenSource Deadline(CancellationToken cancellationToken, TimeSpan timeout)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        return deadline;
    }

    private static FileStream OpenSource(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string DocumentPath(Guid id) => $"/v1/documents/{id:D}";
}
