using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Minghuo.Desktop.Core;

internal static class LiveImportSmoke
{
    public static async Task RunAsync(string[] args)
    {
        var directory = args[1];
        var origin = new Uri(args[2]);
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(args[3]);
        if (!origin.IsLoopback)
            throw new ArgumentException("The live smoke test requires a loopback service.");

        var expected = certificate.GetCertHash(HashAlgorithmName.SHA256);
        using var handler = new SocketsHttpHandler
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
        var identity = InstallationIdentity.LoadOrCreate(Path.Combine(directory, $"live-{Guid.NewGuid():N}.dpapi"));
        using var importer = new DocumentImportClient(origin, identity, handler);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await importer.RegisterAsync(time.Token);
        var document = await DocumentImportClient.InspectAsync(args[4], time.Token);
        var id = Guid.NewGuid();
        var status = await importer.ImportAsync(id, document, "v1", time.Token);
        while (status.State is "queued" or "parsing" or "graphing")
        {
            await Task.Delay(250, time.Token);
            status = await importer.GetStatusAsync(id, time.Token);
        }
        if (status.State != "ready")
            throw new InvalidOperationException($"Unexpected live analysis state: {status.State}.");
        var index = await importer.GetIndexAsync(id, status.Revision, time.Token);
        if (index.DocumentId != id || index.Payload.GetProperty("spans").GetArrayLength() == 0)
            throw new InvalidOperationException("The live document index is invalid.");
        var anchor = index.Payload.GetProperty("anchors")[0].GetProperty("id").GetString()!;
        var preview = await importer.GetPreviewAsync(id, status.Revision, anchor, time.Token);
        if (document.Format == "pdf" && preview is not PdfPagePreview { Png.Length: > 0 } ||
            document.Format == "docx" && preview is not ParagraphPreview { Text.Length: > 0 })
            throw new InvalidOperationException("The live source preview is invalid.");
        Console.WriteLine("Live HTTPS document import, index, and source preview checks passed.");
    }
}
