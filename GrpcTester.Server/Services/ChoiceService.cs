using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class ChoiceService : GrpcTester.Server.ChoiceService.ChoiceServiceBase
{
    public override Task<SubmitChoiceResponse> SubmitChoice(SubmitChoiceRequest request, ServerCallContext context)
    {
        var response = new SubmitChoiceResponse { RequestId = request.RequestId };
        switch ((int)request.ContentCase)
        {
            case 2:
                response.TextResult = $"Echo: {request.Text}";
                break;
            case 3:
                response.NumberResult = request.Number * 2;
                break;
            case 4:
                response.DetailsResult = new ChoiceDetailsResponse { Title = request.Details.Title };
                response.DetailsResult.Labels.AddRange(request.Details.Labels);
                break;
            default:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Set one of the content fields: text, number, or details."));
        }
        return Task.FromResult(response);
    }
}
