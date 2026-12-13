using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class CertificateTestService : GrpcTester.Server.CertificateTestService.CertificateTestServiceBase
{
    public override Task<CertificateCheckResponse> Check(CertificateCheckRequest request, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        if (!http.Request.IsHttps)
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Use the HTTPS endpoint for this TLS test."));

        return Task.FromResult(new CertificateCheckResponse
        {
            Message = request.Message,
            Protocol = http.Request.Protocol,
            Tls = true
        });
    }
}
