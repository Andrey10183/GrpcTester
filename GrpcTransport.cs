using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace GrpcTester;

internal static class GrpcTransport
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-type", "content-length", "host", "te", "trailer", "transfer-encoding", "connection", "keep-alive",
        "proxy-connection", "upgrade", "user-agent", "grpc-encoding", "grpc-accept-encoding", "grpc-timeout",
        "grpc-status", "grpc-message", "grpc-status-details-bin"
    };

    public static async Task<GrpcCallResult> CallAsync(string address, string package, ServiceMethod method, byte[] protobufRequest,
        ProtoMessage responseMessage, IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyList<GrpcMetadata> metadata,
        CancellationToken cancellationToken = default)
    {
        var uri = BuildUri(address, package, method);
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
                throw new InvalidDataException($"Некорректный ключ metadata '{item.Key}'. Разрешены строчные латинские буквы, цифры, '.', '_' и '-'.");
            if (ReservedHeaders.Contains(key) || key.StartsWith("grpc-", StringComparison.Ordinal))
                throw new InvalidDataException($"Ключ '{key}' зарезервирован транспортом gRPC и не может быть задан как пользовательская metadata.");
            if (item.Value.Any(c => c < 0x20 || c > 0x7e))
                throw new InvalidDataException($"Значение metadata '{key}' должно содержать ASCII-символы без управляющих символов.");
            if (key.EndsWith("-bin", StringComparison.Ordinal))
            {
                try { _ = Convert.FromBase64String(item.Value); }
                catch (FormatException) { throw new InvalidDataException($"Значение ключа '{key}' должно быть в формате Base64."); }
            }
            if (!request.Headers.TryAddWithoutValidation(key, item.Value))
                throw new InvalidDataException($"Не удалось добавить metadata '{key}' в запрос.");
        }
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var status = GetHeader(response, "grpc-status");
        var message = GetHeader(response, "grpc-message");
        if (status is not null && status != "0")
            throw new GrpcCallException($"gRPC status {status}: {WebUtility.UrlDecode(message ?? "Unknown error")}");
        if (!response.IsSuccessStatusCode)
            throw new GrpcCallException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}. Проверьте адрес и включение HTTP/2 на сервере.");
        if (status is null && body.Length == 0)
            throw new GrpcCallException("Сервер не вернул gRPC trailers (grpc-status). Проверьте, что адрес ведёт на gRPC endpoint.");

        var protobufResponse = Unframe(body);
        var decoded = GrpcWireCodec.Decode(protobufResponse, responseMessage, messages);
        return new GrpcCallResult(decoded, uri, status ?? "0");
    }

    private static Uri BuildUri(string address, string package, ServiceMethod method)
    {
        address = address.Trim();
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidDataException("Введите адрес сервера, например localhost:50051.");
        var baseUriText = address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? address : "http://" + address;
        if (!Uri.TryCreate(baseUriText, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("Адрес должен иметь формат host:port или http(s)://host:port.");
        var serviceName = string.IsNullOrWhiteSpace(package) ? method.Service : $"{package}.{method.Service}";
        return new UriBuilder(baseUri) { Path = $"/{serviceName}/{method.Name}", Query = "", Fragment = "" }.Uri;
    }

    private static string? GetHeader(HttpResponseMessage response, string name)
    {
        if (response.TrailingHeaders.TryGetValues(name, out var trailers)) return trailers.FirstOrDefault();
        if (response.Headers.TryGetValues(name, out var headers)) return headers.FirstOrDefault();
        return null;
    }

    private static byte[] Unframe(byte[] body)
    {
        if (body.Length < 5) throw new InvalidDataException("gRPC ответ короче заголовка frame.");
        if (body[0] != 0) throw new InvalidDataException("Сжатые gRPC ответы пока не поддерживаются.");
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(1, 4));
        if (length < 0 || length != body.Length - 5) throw new InvalidDataException("Размер gRPC ответа не совпадает с длиной frame.");
        return body.AsSpan(5, length).ToArray();
    }
}

internal sealed record GrpcCallResult(object Response, Uri Endpoint, string Status);
internal sealed class GrpcCallException(string message) : Exception(message);
internal sealed record GrpcMetadata(string Key, string Value);
