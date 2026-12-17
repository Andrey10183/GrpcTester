using System.Globalization;
using Grpc.Core;

namespace GrpcTester;

internal sealed class GrpcResponseStatus
{
    private HttpResponseMessage? _response;

    public void Observe(HttpResponseMessage response) => Volatile.Write(ref _response, response);

    // Grpc.Net.Client also creates status codes for local transport failures.
    // Read the wire headers and trailers to distinguish those from a server status.
    public StatusCode? Code
    {
        get
        {
            var response = Volatile.Read(ref _response);
            var mediaType = response?.Content.Headers.ContentType?.MediaType;
            if (response is null || mediaType is null ||
                (!mediaType.Equals("application/grpc", StringComparison.OrdinalIgnoreCase) &&
                 !mediaType.StartsWith("application/grpc+", StringComparison.OrdinalIgnoreCase)))
                return null;

            var header = GrpcTransport.GetHeader(response, "grpc-status");
            return int.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
                Enum.IsDefined((StatusCode)value) ? (StatusCode)value : null;
        }
    }

    public HttpMessageHandler Track(HttpMessageHandler handler) => new StatusHandler(handler, this);

    private sealed class StatusHandler(HttpMessageHandler inner, GrpcResponseStatus status) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            status.Observe(response);
            return response;
        }
    }
}
