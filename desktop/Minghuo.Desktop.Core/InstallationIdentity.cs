using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Minghuo.Desktop.Core;

public sealed class InstallationIdentity
{
    private const int IdLength = 16;
    private const int SecretLength = 32;
    private const int PayloadLength = IdLength + SecretLength;
    private const int MaxProtectedLength = 4096;
    private readonly string secret;

    private InstallationIdentity(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != PayloadLength)
            throw new InvalidDataException("Invalid installation identity.");
        Id = new Guid(payload[..IdLength]);
        secret = Convert.ToHexStringLower(payload[IdLength..]);
    }

    public Guid Id { get; }

    public static InstallationIdentity LoadOrCreate(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return Load(path);
        }
        catch (FileNotFoundException)
        {
            return Create(path);
        }
    }

    public async Task RegisterAsync(HttpClient client, Uri service, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(service, HttpMethod.Put, $"/v1/installations/{Id:D}");
        using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (reply.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
            throw new HttpRequestException("Installation registration failed.", null, reply.StatusCode);
    }

    internal HttpRequestMessage CreateRequest(Uri service, HttpMethod method, string path)
    {
        if (!service.IsAbsoluteUri || service.Scheme != Uri.UriSchemeHttps || service.UserInfo.Length != 0)
            throw new ArgumentException("An HTTPS service origin is required.", nameof(service));
        var request = new HttpRequestMessage(method, new Uri(service, path));
        request.Headers.Add("X-Installation-Id", Id.ToString("D"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return request;
    }

    private static InstallationIdentity Load(string path)
    {
        // A concurrent first launch can briefly hold the destination during File.Move.
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return ReadIdentity(path);
            }
            catch (IOException error) when (error.HResult == sharingViolation && attempt < 5)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    private static InstallationIdentity ReadIdentity(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > MaxProtectedLength)
            throw new InvalidDataException("Invalid protected installation identity.");
        var protectedData = new byte[(int)file.Length];
        file.ReadExactly(protectedData);
        var payload = WindowsDataProtection.Transform(protectedData, protect: false);
        try
        {
            return new InstallationIdentity(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static InstallationIdentity Create(string path)
    {
        var payload = RandomNumberGenerator.GetBytes(PayloadLength);
        Guid.NewGuid().TryWriteBytes(payload);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var protectedData = WindowsDataProtection.Transform(payload, protect: true);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(protectedData);
                file.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                return Load(path);
            }

            return new InstallationIdentity(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            File.Delete(temporary);
        }
    }
}
