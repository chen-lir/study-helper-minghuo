using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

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

public sealed class DocumentSourceChangedException() : IOException("The selected document has changed.")
{
}

public sealed record DocumentStatus(
    Guid Id, string DisplayName, string Format, string State, string Stage, int Revision, DateTimeOffset UpdatedAt);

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
            _ => throw new InvalidDataException("Unsupported document format.")
        };

        await using var stream = OpenSource(fullPath);
        var size = stream.Length;
        if (size is < 1 or > MaxSourceBytes)
            throw new InvalidDataException("The document must be between 1 byte and 50 MiB.");

        var prefix = new byte[5];
        var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, cancellationToken);
        if (read != prefix.Length || (format == "pdf"
                ? !prefix.AsSpan().SequenceEqual("%PDF-"u8)
                : !prefix.AsSpan(0, 4).SequenceEqual("PK\u0003\u0004"u8)))
            throw new InvalidDataException("The file signature does not match its document format.");

        stream.Position = 0;
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return new ImportSource(fullPath, Path.GetFileName(fullPath), format, size, Convert.ToHexStringLower(hash));
    }

    public async Task<DocumentStatus> ImportAsync(
        Guid documentId, ImportSource source, string consentVersion, CancellationToken cancellationToken = default)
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

        file.Position = 0;
        using (var upload = identity.CreateRequest(service, HttpMethod.Put, route + "/source"))
        {
            upload.Headers.Add("X-Content-SHA256", digest);
            upload.Content = new StreamContent(file);
            upload.Content.Headers.ContentLength = source.SizeBytes;
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var reply = await SendAsync(upload, cancellationToken, TimeSpan.FromMinutes(5));
        }

        return await GetStatusAsync(documentId, cancellationToken);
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
