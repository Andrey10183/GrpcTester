using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class StreamingTestService : GrpcTester.Server.StreamingTestService.StreamingTestServiceBase
{
    public override async Task Watch(ServerStreamRequest request, IServerStreamWriter<ServerStreamResponse> responseStream,
        ServerCallContext context)
    {
        if (request.Count < 0 || request.Count > 100)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "count must be between 0 and 100."));

        for (var sequence = 1; sequence <= request.Count; sequence++)
        {
            await responseStream.WriteAsync(new ServerStreamResponse
            {
                Sequence = sequence,
                Message = $"{request.Prefix}{sequence}"
            });
        }
    }

    public override async Task<ClientStreamResponse> Upload(IAsyncStreamReader<ClientStreamRequest> requestStream,
        ServerCallContext context)
    {
        var response = new ClientStreamResponse();
        while (await requestStream.MoveNext(context.CancellationToken))
        {
            response.ItemCount++;
            response.Sum += requestStream.Current.Value;
            response.Labels.Add(requestStream.Current.Label);
        }
        return response;
    }

    public override async Task Chat(IAsyncStreamReader<DuplexStreamRequest> requestStream,
        IServerStreamWriter<DuplexStreamResponse> responseStream, ServerCallContext context)
    {
        while (await requestStream.MoveNext(context.CancellationToken))
        {
            var message = requestStream.Current;
            await responseStream.WriteAsync(new DuplexStreamResponse
            {
                Sequence = message.Sequence,
                Reply = $"Received: {message.Message}"
            });
        }
    }
}
