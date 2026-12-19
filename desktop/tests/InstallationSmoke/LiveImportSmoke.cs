using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Minghuo.Desktop.Core;

internal static class LiveImportSmoke
{
    private sealed class RecoveryTransport(HttpMessageHandler inner, Guid id, bool interrupt) : DelegatingHandler(inner)
    {
        private int checks;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path.StartsWith("/v1/installations/", StringComparison.Ordinal))
                return base.SendAsync(request, token);
            if (request.Method == HttpMethod.Get && path == $"/v1/documents/{id:D}")
            {
                if (interrupt && Interlocked.Increment(ref checks) == 1)
                {
                    Console.WriteLine("Simulating HTTP 503 for the first recovery query.");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }
                return base.SendAsync(request, token);
            }
            throw new InvalidOperationException("Unexpected network activity during library recovery.");
        }
    }

    private sealed class InterruptUpload(CancellationTokenSource stop) : IProgress<long>
    {
        public long Sent { get; private set; }

        public void Report(long sent)
        {
            Sent = sent;
            if (sent >= 1024 * 1024)
                stop.Cancel();
        }
    }

    public static async Task RunAsync(string[] args)
    {
        var directory = Path.Combine(args[1], $"live-{Guid.NewGuid():N}");
        var origin = new Uri(args[2]);
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(args[3]);
        if (!origin.IsLoopback || origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
            throw new ArgumentException("The live smoke test requires a loopback HTTPS origin.");

        var expected = certificate.GetCertHash(HashAlgorithmName.SHA256);
        SocketsHttpHandler Transport() => new()
        {
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, remote, _, errors) =>
                    remote is not null &&
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                    CryptographicOperations.FixedTimeEquals(expected, remote.GetCertHash(HashAlgorithmName.SHA256))
            }
        };
        var authority = origin.GetLeftPart(UriPartial.Authority);
        var profile = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(authority)));
        var root = Path.Combine(directory, profile);
        var identity = InstallationIdentity.LoadOrCreate(Path.Combine(root, "installation.dpapi"));
        using var importer = new DocumentImportClient(origin, identity, Transport());
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await importer.RegisterAsync(time.Token);
        var document = await DocumentImportClient.InspectAsync(args[4], time.Token);
        var database = Path.Combine(root, "library.sqlite3");
        var library = new LocalDocumentStore(database);
        var id = library.Add(document, "v1").Id;
        var interrupt = args[0] == "--live-interrupt";
        if (interrupt)
        {
            if (document.SizeBytes < 2 * 1024 * 1024)
                throw new ArgumentException("The interruption test needs a synthetic file of at least 2 MiB.");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(time.Token);
            var progress = new InterruptUpload(stop);
            try
            {
                await importer.ImportAsync(id, document, "v1", stop.Token, progress);
                throw new InvalidOperationException("An interrupted upload completed unexpectedly.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !time.IsCancellationRequested)
            {
                if (progress.Sent < 1024 * 1024 || progress.Sent >= document.SizeBytes)
                    throw new InvalidOperationException("The interruption did not occur mid-upload.");
            }
            library = new LocalDocumentStore(database);
            var pending = library.ReadAll().Single();
            var remote = await importer.GetStatusAsync(id, time.Token);
            if (pending.Id != id || pending.State != "awaiting_upload" || remote.State != "awaiting_upload")
                throw new InvalidOperationException("Interrupted upload advanced or lost its reservation.");
            document = pending.Source;
            Console.WriteLine($"Upload interrupted after {progress.Sent} bytes. Resuming the same reservation.");
        }
        // Simulate exiting after the server received the bytes but before saving its response locally.
        await importer.ImportAsync(id, document, "v1", time.Token);
        HttpMessageHandler RecoveryClient() => new RecoveryTransport(Transport(), id, interrupt);
        await LibrarySmoke.RunWindowAsync(authority, directory, RecoveryClient, async window =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            while (!window.LearnButton.IsEnabled || !window.PreviewButton.IsEnabled)
            {
                if (library.ReadAll().Single().State == "failed")
                    throw new InvalidOperationException("Background analysis failed during recovery.");
                await Task.Delay(250, timeout.Token);
            }
            if (window.ResumeButton.IsEnabled || window.Documents.SelectedIndex != 0 || window.Documents.Items.Count != 1)
                throw new InvalidOperationException("Recovery lost or duplicated the selected import.");
        }, TimeSpan.FromSeconds(60));
        var status = new LocalDocumentStore(database).ReadAll().Single();
        if (status.Id != id || status.State != "ready" || status.Revision < 1)
            throw new InvalidOperationException("The restored document was not persisted as ready.");
        var index = await importer.GetIndexAsync(id, status.Revision, time.Token);
        if (index.DocumentId != id || index.Payload.GetProperty("spans").GetArrayLength() == 0)
            throw new InvalidOperationException("The live document index is invalid.");
        var anchor = index.Payload.GetProperty("anchors")[0].GetProperty("id").GetString()!;
        var preview = await importer.GetPreviewAsync(id, status.Revision, anchor, time.Token);
        if (document.Format == "pdf" && preview is not PdfPagePreview { Png.Length: > 0 } ||
            document.Format == "docx" && preview is not ParagraphPreview { Text.Length: > 0 })
            throw new InvalidOperationException("The live source preview is invalid.");

        library.Remove(id);
        library = new LocalDocumentStore(database);
        while (library.ReadPendingRemovals().Count != 0)
        {
            if (!await importer.SyncDocumentRemovalsAsync(library, time.Token))
                throw new InvalidOperationException("Live cloud removal could not be synchronized.");
            await Task.Delay(250, time.Token);
        }
        if (library.ReadAll().Count != 0 ||
            (await DocumentImportClient.InspectAsync(args[4], time.Token)).Sha256 != document.Sha256)
            throw new InvalidOperationException("Live removal changed the source file or left a local record.");
        try
        {
            await importer.GetStatusAsync(id, time.Token);
            throw new InvalidOperationException("The live service still returns the removed document.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Gone)
        {
        }
        Console.WriteLine("Live HTTPS import, desktop recovery, index, source preview, and document removal checks passed.");
    }
}
