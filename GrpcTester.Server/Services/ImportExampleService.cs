using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class ImportExampleService : ImportExample.ImportExampleService.ImportExampleServiceBase
{
    public override Task<ImportExample.EchoResponse> Echo(ImportExample.EchoRequest request, ServerCallContext context) =>
        Task.FromResult(new ImportExample.EchoResponse { Text = request.Text, Length = request.Text.Length });
}
