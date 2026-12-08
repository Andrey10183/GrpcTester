using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class ExceptionTestService : GrpcTester.Server.ExceptionTestService.ExceptionTestServiceBase
{
    public override Task<ErrorResponse> RaiseGrpcError(ErrorRequest request, ServerCallContext context)
    {
        if (!Enum.TryParse<StatusCode>(request.StatusCode, true, out var status) ||
            !Enum.IsDefined(status) || status == StatusCode.OK)
            status = StatusCode.InvalidArgument;

        throw new RpcException(new Status(status,
            string.IsNullOrWhiteSpace(request.Message) ? "Simulated gRPC error from the test service." : request.Message));
    }

    public override Task<ErrorResponse> RaiseUnhandledException(ErrorRequest request, ServerCallContext context) =>
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(request.Message)
            ? "Simulated unhandled exception from the test service."
            : request.Message);
}
