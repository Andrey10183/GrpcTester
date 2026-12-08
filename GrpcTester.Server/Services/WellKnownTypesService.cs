using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class WellKnownTypesService : GrpcTester.Server.WellKnownTypesService.WellKnownTypesServiceBase
{
    public override Task<WellKnownTypesResponse> Echo(WellKnownTypesRequest request, ServerCallContext context) =>
        Task.FromResult(new WellKnownTypesResponse
        {
            Timeout = request.Timeout,
            Payload = request.Payload,
            Metadata = request.Metadata,
            DynamicValue = request.DynamicValue,
            Ratio = request.Ratio,
            FloatRatio = request.FloatRatio,
            LargeCount = request.LargeCount,
            UnsignedLargeCount = request.UnsignedLargeCount,
            SignedCount = request.SignedCount,
            UnsignedCount = request.UnsignedCount,
            Active = request.Active,
            Note = request.Note,
            Data = request.Data
        });
}
