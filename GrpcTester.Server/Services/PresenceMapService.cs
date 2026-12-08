using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class PresenceMapService : GrpcTester.Server.PresenceMapService.PresenceMapServiceBase
{
    public override Task<PresenceMapResponse> Inspect(PresenceMapRequest request, ServerCallContext context)
    {
        var response = new PresenceMapResponse
        {
            NicknameWasSet = request.HasNickname,
            RetryCountWasSet = request.HasRetryCount
        };

        if (request.HasNickname) response.Nickname = request.Nickname;
        if (request.HasRetryCount) response.RetryCount = request.RetryCount;
        foreach (var item in request.Labels) response.Labels.Add(item.Key, item.Value);
        foreach (var item in request.Counters) response.Counters.Add(item.Key, item.Value);
        foreach (var item in request.DetailsByName) response.DetailsByName.Add(item.Key, item.Value);
        foreach (var item in request.Statuses) response.Statuses.Add(item.Key, item.Value);

        return Task.FromResult(response);
    }
}
