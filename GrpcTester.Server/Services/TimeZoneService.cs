using System.Globalization;
using Grpc.Core;

namespace GrpcTester.Server.Services;

public sealed class TimeZoneService : GrpcTester.Server.TimeZoneService.TimeZoneServiceBase
{
    private static readonly (string City, string ZoneId)[] Cities =
    [
        ("New York", "America/New_York"),
        ("Tokyo", "Asia/Tokyo"),
        ("Moscow", "Europe/Moscow"),
        ("London", "Europe/London")
    ];

    public override Task<TimestampBatch> EchoTimestamps(TimestampBatch request, ServerCallContext context) =>
        Task.FromResult(request);

    public override Task<ConvertTimeResponse> Convert(ConvertTimeRequest request, ServerCallContext context)
    {
        var timestamp = request.UtcTime;
        if (timestamp is null || timestamp.Seconds is < -62135596800L or > 253402300799L ||
            timestamp.Nanos is < 0 or > 999999999)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Provide a valid utc_time Timestamp."));
        }

        var utc = DateTimeOffset.FromUnixTimeSeconds(timestamp.Seconds);
        var fraction = timestamp.Nanos == 0 ? "" : "." + timestamp.Nanos.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
        var response = new ConvertTimeResponse { UtcTime = timestamp };
        foreach (var (city, zoneId) in Cities)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            var offset = zone.GetUtcOffset(utc);
            var localTicks = utc.Ticks + offset.Ticks;
            if (localTicks < DateTime.MinValue.Ticks || localTicks > DateTime.MaxValue.Ticks)
                throw new RpcException(new Status(StatusCode.OutOfRange, $"Local time in {city} is outside the supported date range."));
            var local = utc.ToOffset(offset);
            response.Cities.Add(new CityTime
            {
                City = city,
                TimeZone = zoneId,
                LocalTime = local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
                    + fraction + local.ToString("zzz", CultureInfo.InvariantCulture)
            });
        }
        return Task.FromResult(response);
    }
}
