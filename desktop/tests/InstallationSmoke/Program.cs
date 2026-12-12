using System.Net;
using Minghuo.Desktop.Core;

if (args is ["--wgc"])
{
    await WindowCaptureSmoke.RunAsync();
    await LearningSessionSmoke.RunAsync();
    return;
}

if (args is [ "--live" or "--live-interrupt", _, _, _, _ ])
{
    await LiveImportSmoke.RunAsync(args);
    return;
}

if (args.Length != 1)
    throw new ArgumentException("Provide a directory for synthetic test artifacts.");

var path = Path.Combine(args[0], $"installation-{Guid.NewGuid():N}.dpapi");
var original = InstallationIdentity.LoadOrCreate(path);
var loaded = InstallationIdentity.LoadOrCreate(path);
if (original.Id != loaded.Id)
    throw new InvalidOperationException("The installation ID changed after reopening.");

using var handler = new RegistrationHandler(original.Id);
using var client = new HttpClient(handler);
var service = new Uri("https://example.invalid/");
await original.RegisterAsync(client, service);
await loaded.RegisterAsync(client, service);

var concurrentPath = path + ".concurrent";
var tasks = Enumerable.Range(0, 12)
    .Select(_ => Task.Run(() => InstallationIdentity.LoadOrCreate(concurrentPath).Id));
Guid[] ids = await Task.WhenAll(tasks);
if (ids.Distinct().Count() != 1)
    throw new InvalidOperationException("Concurrent initialization returned multiple IDs.");

var damagedPath = path + ".damaged";
byte[] damaged = File.ReadAllBytes(path);
damaged[0] ^= 0xff;
File.WriteAllBytes(damagedPath, damaged);
try
{
    InstallationIdentity.LoadOrCreate(damagedPath);
    throw new InvalidOperationException("Invalid protected data was accepted.");
}
catch (System.Security.Cryptography.CryptographicException)
{
    if (!damaged.SequenceEqual(File.ReadAllBytes(damagedPath)))
        throw new InvalidOperationException("Invalid protected data was overwritten.");
}
await ImportSmoke.RunAsync(loaded, args[0]);
await LibrarySmoke.RunAsync(args[0]);
LocatorSmoke.Run();
LearningSessionSmoke.CheckTitleMatching();
await WindowOcrSmoke.RunAsync();
Console.WriteLine("Installation identity, document import, desktop library, reading locator, and window OCR checks passed.");

sealed class RegistrationHandler(Guid id) : HttpMessageHandler
{
    private string? bearer;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var current = request.Headers.Authorization?.Parameter;
        if (request.Method != HttpMethod.Put || request.RequestUri?.AbsolutePath != $"/v1/installations/{id:D}"
            || !request.Headers.GetValues("X-Installation-Id").SequenceEqual([id.ToString("D")])
            || request.Headers.Authorization?.Scheme != "Bearer" || current?.Length != 64 || request.Content is not null)
            throw new InvalidOperationException("Invalid registration request.");

        if (bearer is not null && current != bearer)
            throw new InvalidOperationException("The bearer changed after reopening.");
        var status = bearer is null ? HttpStatusCode.Created : HttpStatusCode.OK;
        bearer = current;
        return Task.FromResult(new HttpResponseMessage(status));
    }
}
