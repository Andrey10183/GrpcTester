using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class EnumService : GrpcTester.Server.EnumService.EnumServiceBase
{
    public override Task<GetServiceStatusResponse> GetServiceStatus(GetServiceStatusRequest request, ServerCallContext context)
    {
        var status = request.ServiceName.ToLowerInvariant() switch
        {
            "busy" => (ServiceStatus)2,
            "failed" => (ServiceStatus)3,
            _ => (ServiceStatus)1
        };
        return Task.FromResult(new GetServiceStatusResponse
        {
            Status = status,
            Message = $"Service '{request.ServiceName}' status is {status}."
        });
    }
}
