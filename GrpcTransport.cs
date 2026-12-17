using System.Net;
using System.Net.Security;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Grpc.Core;

namespace GrpcTester;

internal static class GrpcTransport
{
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-type", "content-length", "host", "te", "trailer", "transfer-encoding", "connection", "keep-alive",
        "proxy-connection", "upgrade", "user-agent", "grpc-encoding", "grpc-accept-encoding", "grpc-timeout",
        "grpc-status", "grpc-message", "grpc-status-details-bin"
    };

    public static async Task<GrpcCallResult> CallAsync(string address, string package, ServiceMethod method, byte[] protobufRequest,
        ProtoMessage responseMessage, IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums,
        IReadOnlyList<GrpcMetadata> metadata,
        string? trustedCertificateBase64 = null, CancellationToken cancellationToken = default,
        GrpcResponseStatus? responseStatus = null)
    {
        var uri = BuildUri(address, package, method);
        using var handler = new HttpClientHandler();
        using var trustedCertificate = string.IsNullOrWhiteSpace(trustedCertificateBase64)
            ? null
            : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(trustedCertificateBase64));
        if (trustedCertificate is not null)
            handler.ServerCertificateCustomValidationCallback = (_, serverCertificate, _, errors) =>
                ValidateServerCertificate(serverCertificate, errors, trustedCertificate);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var framed = new byte[protobufRequest.Length + 5];
        framed[0] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(1, 4), protobufRequest.Length);
        protobufRequest.CopyTo(framed, 5);

        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(framed)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("TE", "trailers");
        foreach (var item in metadata)
        {
            var key = item.Key.Trim().ToLowerInvariant();
            if (!Regex.IsMatch(key, "^[a-z0-9._-]+$"))
                throw new InvalidDataException($"Invalid metadata key '{item.Key}'. Use lowercase ASCII letters, digits, '.', '_' or '-'.");
            if (ReservedHeaders.Contains(key) || key.StartsWith("grpc-", StringComparison.Ordinal))
                throw new InvalidDataException($"Metadata key '{key}' is reserved by the gRPC transport.");
            if (item.Value.Any(c => c < 0x20 || c > 0x7e))
                throw new InvalidDataException($"Metadata value for '{key}' must contain printable ASCII characters only.");
            if (key.EndsWith("-bin", StringComparison.Ordinal))
            {
                try { _ = Convert.FromBase64String(item.Value); }
                catch (FormatException) { throw new InvalidDataException($"Metadata value for '{key}' must be valid Base64."); }
            }
            if (!request.Headers.TryAddWithoutValidation(key, item.Value))
                throw new InvalidDataException($"Could not add metadata '{key}' to the request.");
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        responseStatus?.Observe(response);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var status = GetHeader(response, "grpc-status");
        var message = GetHeader(response, "grpc-message");
        if (status is not null && status != "0")
            throw new GrpcCallException($"gRPC status {status}: {WebUtility.UrlDecode(message ?? "Unknown error")}");
        if (!response.IsSuccessStatusCode)
            throw new GrpcCallException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}. Check the server address and HTTP/2 configuration.");
        if (status is null)
            throw new GrpcCallException("The server did not return grpc-status. Check that the address points to a gRPC endpoint.");

        var protobufResponse = Unframe(body);
        var decoded = GrpcWireCodec.Decode(protobufResponse, responseMessage, messages, enums);
        return new GrpcCallResult(decoded, uri, status);
    }

    internal static Metadata CreateGrpcMetadata(IReadOnlyList<GrpcMetadata> items)
    {
        var metadata = new Metadata();
        foreach (var item in items)
        {
            var key = item.Key.Trim().ToLowerInvariant();
            if (!Regex.IsMatch(key, "^[a-z0-9._-]+$"))
                throw new InvalidDataException($"Invalid metadata key '{item.Key}'.");
            if (ReservedHeaders.Contains(key) || key.StartsWith("grpc-", StringComparison.Ordinal))
                throw new InvalidDataException($"Metadata key '{key}' is reserved by the gRPC transport.");
            if (key.EndsWith("-bin", StringComparison.Ordinal))
            {
                try { metadata.Add(key, Convert.FromBase64String(item.Value)); }
                catch (FormatException ex) { throw new InvalidDataException($"Metadata value for '{key}' must be valid Base64.", ex); }
            }
            else
            {
                if (item.Value.Any(c => c < 0x20 || c > 0x7e))
                    throw new InvalidDataException($"Metadata value for '{key}' must contain printable ASCII characters only.");
                metadata.Add(key, item.Value);
            }
        }
        return metadata;
    }

    internal static bool ValidateServerCertificate(X509Certificate2? serverCertificate, SslPolicyErrors errors, X509Certificate2 trustedCertificate)
    {
        if (serverCertificate is null ||
            errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ||
            errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
        if (errors == SslPolicyErrors.None) return true;

        if (serverCertificate.RawData.AsSpan().SequenceEqual(trustedCertificate.RawData))
            return DateTime.UtcNow >= serverCertificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= serverCertificate.NotAfter.ToUniversalTime();

        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedCertificate);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(serverCertificate);
    }

    internal static Uri BuildUri(string address, string package, ServiceMethod method)
    {
        var baseUri = BuildBaseUri(address);
        var serviceName = string.IsNullOrWhiteSpace(package) ? method.Service : $"{package}.{method.Service}";
        return new UriBuilder(baseUri) { Path = $"/{serviceName}/{method.Name}", Query = "", Fragment = "" }.Uri;
    }

    internal static Uri BuildBaseUri(string address)
    {
        address = address.Trim();
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidDataException("Enter a server address, for example localhost:50051.");
        var baseUriText = address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? address : "http://" + address;
        if (!Uri.TryCreate(baseUriText, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("Address must be in host:port or http(s)://host:port format.");
        return new UriBuilder(baseUri) { Path = "", Query = "", Fragment = "" }.Uri;
    }

    internal static string? GetHeader(HttpResponseMessage response, string name)
    {
        if (response.TrailingHeaders.TryGetValues(name, out var trailers)) return trailers.FirstOrDefault();
        if (response.Headers.TryGetValues(name, out var headers)) return headers.FirstOrDefault();
        return null;
    }

    private static byte[] Unframe(byte[] body)
    {
        if (body.Length < 5) throw new InvalidDataException("The gRPC response is shorter than a frame header.");
        if (body[0] != 0) throw new InvalidDataException("Compressed gRPC responses are not supported yet.");
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(1, 4));
        if (length < 0 || length != body.Length - 5) throw new InvalidDataException("The gRPC response size does not match the frame length.");
        return body.AsSpan(5, length).ToArray();
    }
}

internal sealed record GrpcCallResult(object? Response, Uri Endpoint, string Status);
internal sealed class GrpcCallException(string message) : Exception(message);
internal sealed record GrpcMetadata(string Key, string Value);
