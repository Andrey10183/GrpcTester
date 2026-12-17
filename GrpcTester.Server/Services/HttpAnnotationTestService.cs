using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class HttpAnnotationTestService : GrpcTester.Server.HttpAnnotationTestService.HttpAnnotationTestServiceBase
{
    public override Task<HttpAnnotationItemResponse> GetItem(HttpAnnotationItemRequest request, ServerCallContext context) =>
        Task.FromResult(new HttpAnnotationItemResponse
        {
            Id = request.Id,
            Name = $"Test item {request.Id}"
        });
}
