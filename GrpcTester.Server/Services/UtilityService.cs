using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class UtilityService : GrpcTester.Server.UtilityService.UtilityServiceBase
{
    public override Task<EchoResponse> Echo(EchoRequest request, ServerCallContext context) =>
        Task.FromResult(new EchoResponse
        {
            Text = request.Text,
            CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? Guid.NewGuid().ToString("N") : request.CorrelationId,
            Length = request.Text.Length
        });

    public override Task<SampleJsonResponse> GetSampleJson(SampleJsonRequest request, ServerCallContext context) =>
        Task.FromResult(new SampleJsonResponse
        {
            Json = """{"name":"Demo","active":true,"items":[{"id":1,"tags":["alpha","beta"]},{"id":2,"tags":[]}],"meta":{"count":2}}"""
        });

    public override Task<SampleCronResponse> GetSampleCron(SampleCronRequest request, ServerCallContext context) =>
        Task.FromResult(new SampleCronResponse
        {
            WeekdayMorning = "0 9 * * MON-FRI",
            EveryFifteenMinutes = "*/15 * * * *",
            FirstDayOfMonth = "30 8 1 * *",
            MoreSchedules = { "0 18 * JUN-AUG FRI", "0 9 1 * MON", "@daily" }
        });

    public override Task<TimeResponse> GetTime(TimeRequest request, ServerCallContext context)
    {
        var utc = DateTime.UtcNow;
        var zoneId = string.IsNullOrWhiteSpace(request.TimeZone) ? "UTC" : request.TimeZone;
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.Utc; zoneId = "UTC (fallback)"; }
        return Task.FromResult(new TimeResponse
        {
            UtcTime = Timestamp.FromDateTime(utc),
            TimeZone = zoneId,
            Formatted = TimeZoneInfo.ConvertTimeFromUtc(utc, zone).ToString("yyyy-MM-dd HH:mm:ss")
        });
    }

    public override Task<SumResponse> Sum(SumRequest request, ServerCallContext context)
    {
        var sum = request.Values.Sum();
        return Task.FromResult(new SumResponse { Sum = sum, Count = request.Values.Count, Average = request.Values.Count == 0 ? 0 : (double)sum / request.Values.Count });
    }
}
