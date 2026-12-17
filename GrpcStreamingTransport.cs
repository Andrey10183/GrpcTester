using Grpc.Core;
using Grpc.Net.Client;
using System.Security.Cryptography.X509Certificates;

namespace GrpcTester;

internal static class GrpcStreamingTransport
{
    private static readonly Marshaller<byte[]> ByteMarshaller = Marshallers.Create<byte[]>(value => value, value => value);

    public static async Task CallServerStreamingAsync(string address, string package, ServiceMethod serviceMethod,
        byte[] request, IReadOnlyList<GrpcMetadata> metadata, string? trustedCertificateBase64,
        Func<byte[], Task> onResponse, CancellationToken cancellationToken = default, GrpcResponseStatus? responseStatus = null)
    {
        var resources = CreateHandler(trustedCertificateBase64);
        using var trustedCertificate = resources.Certificate;
        using var handler = resources.Handler;
        using var client = new HttpClient(responseStatus?.Track(handler) ?? handler);
        using var channel = GrpcChannel.ForAddress(GrpcTransport.BuildBaseUri(address), new GrpcChannelOptions { HttpClient = client });
        var method = CreateMethod(serviceMethod, MethodType.ServerStreaming, package);
        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(method, null,
            new CallOptions(headers: GrpcTransport.CreateGrpcMetadata(metadata), cancellationToken: cancellationToken), request);
        while (await call.ResponseStream.MoveNext(cancellationToken))
            await onResponse(call.ResponseStream.Current);
        _ = call.GetStatus();
    }

    public static async Task<byte[]> CallClientStreamingAsync(string address, string package, ServiceMethod serviceMethod,
        IReadOnlyList<byte[]> requests, IReadOnlyList<GrpcMetadata> metadata, string? trustedCertificateBase64,
        CancellationToken cancellationToken = default, GrpcResponseStatus? responseStatus = null)
    {
        var resources = CreateHandler(trustedCertificateBase64);
        using var trustedCertificate = resources.Certificate;
        using var handler = resources.Handler;
        using var client = new HttpClient(responseStatus?.Track(handler) ?? handler);
        using var channel = GrpcChannel.ForAddress(GrpcTransport.BuildBaseUri(address), new GrpcChannelOptions { HttpClient = client });
        var method = CreateMethod(serviceMethod, MethodType.ClientStreaming, package);
        using var call = channel.CreateCallInvoker().AsyncClientStreamingCall(method, null,
            new CallOptions(headers: GrpcTransport.CreateGrpcMetadata(metadata), cancellationToken: cancellationToken));
        foreach (var request in requests)
            await call.RequestStream.WriteAsync(request);
        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }

    public static async Task CallDuplexStreamingAsync(string address, string package, ServiceMethod serviceMethod,
        IReadOnlyList<byte[]> requests, IReadOnlyList<GrpcMetadata> metadata, string? trustedCertificateBase64,
        Func<byte[], Task> onResponse, CancellationToken cancellationToken = default, GrpcResponseStatus? responseStatus = null)
    {
        var resources = CreateHandler(trustedCertificateBase64);
        using var trustedCertificate = resources.Certificate;
        using var handler = resources.Handler;
        using var client = new HttpClient(responseStatus?.Track(handler) ?? handler);
        using var channel = GrpcChannel.ForAddress(GrpcTransport.BuildBaseUri(address), new GrpcChannelOptions { HttpClient = client });
        var method = CreateMethod(serviceMethod, MethodType.DuplexStreaming, package);
        using var call = channel.CreateCallInvoker().AsyncDuplexStreamingCall(method, null,
            new CallOptions(headers: GrpcTransport.CreateGrpcMetadata(metadata), cancellationToken: cancellationToken));
        var responseTask = Task.Run(async () =>
        {
            while (await call.ResponseStream.MoveNext(cancellationToken))
                await onResponse(call.ResponseStream.Current);
        }, cancellationToken);

        try
        {
            foreach (var request in requests)
                await call.RequestStream.WriteAsync(request);
            await call.RequestStream.CompleteAsync();
        }
        catch
        {
            call.Dispose();
            try { await responseTask; }
            catch { /* Preserve the original send error. */ }
            throw;
        }
        await responseTask;
        _ = call.GetStatus();
    }

    public static GrpcDuplexSession StartInteractiveDuplexStreaming(string address, string package, ServiceMethod serviceMethod,
        IReadOnlyList<GrpcMetadata> metadata, string? trustedCertificateBase64, Func<byte[], Task> onResponse,
        CancellationToken cancellationToken, GrpcResponseStatus? responseStatus = null)
    {
        var resources = CreateHandler(trustedCertificateBase64);
        var client = new HttpClient(responseStatus?.Track(resources.Handler) ?? resources.Handler);
        try
        {
            var channel = GrpcChannel.ForAddress(GrpcTransport.BuildBaseUri(address), new GrpcChannelOptions { HttpClient = client });
            var method = CreateMethod(serviceMethod, MethodType.DuplexStreaming, package);
            var call = channel.CreateCallInvoker().AsyncDuplexStreamingCall(method, null,
                new CallOptions(headers: GrpcTransport.CreateGrpcMetadata(metadata), cancellationToken: cancellationToken));
            return new GrpcDuplexSession(resources.Certificate, resources.Handler, client, channel, call, onResponse);
        }
        catch
        {
            client.Dispose();
            resources.Handler.Dispose();
            resources.Certificate?.Dispose();
            throw;
        }
    }

    private static Method<byte[], byte[]> CreateMethod(ServiceMethod method, MethodType type, string package)
    {
        var serviceName = string.IsNullOrWhiteSpace(package) ? method.Service : $"{package}.{method.Service}";
        return new Method<byte[], byte[]>(type, serviceName, method.Name, ByteMarshaller, ByteMarshaller);
    }

    internal static (HttpClientHandler Handler, X509Certificate2? Certificate) CreateHandler(string? trustedCertificateBase64)
    {
        var handler = new HttpClientHandler();
        X509Certificate2? certificate = null;
        if (!string.IsNullOrWhiteSpace(trustedCertificateBase64))
        {
            certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(trustedCertificateBase64));
            handler.ServerCertificateCustomValidationCallback = (_, serverCertificate, _, errors) =>
                GrpcTransport.ValidateServerCertificate(serverCertificate, errors, certificate);
        }
        return (handler, certificate);
    }
}

internal sealed class GrpcDuplexSession : IDisposable
{
    private readonly X509Certificate2? _certificate;
    private readonly HttpClientHandler _handler;
    private readonly HttpClient _client;
    private readonly GrpcChannel _channel;
    private readonly AsyncDuplexStreamingCall<byte[], byte[]> _call;
    public Task Completion { get; }

    public GrpcDuplexSession(X509Certificate2? certificate, HttpClientHandler handler, HttpClient client,
        GrpcChannel channel, AsyncDuplexStreamingCall<byte[], byte[]> call, Func<byte[], Task> onResponse)
    {
        _certificate = certificate;
        _handler = handler;
        _client = client;
        _channel = channel;
        _call = call;
        Completion = Task.Run(async () =>
        {
            while (await _call.ResponseStream.MoveNext()) await onResponse(_call.ResponseStream.Current);
            _ = _call.GetStatus();
        });
    }

    public Task SendAsync(byte[] request) => _call.RequestStream.WriteAsync(request);

    public Task CompleteRequestAsync() => _call.RequestStream.CompleteAsync();

    public void Dispose()
    {
        _call.Dispose();
        _channel.Dispose();
        _client.Dispose();
        _handler.Dispose();
        _certificate?.Dispose();
    }
}
