using GrpcTester.Server.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenLocalhost(50051, listen => listen.Protocols = HttpProtocols.Http2);
});

builder.Services.AddGrpc();
var app = builder.Build();
app.MapGrpcService<UtilityService>();
app.MapGrpcService<CatalogService>();
app.MapGrpcService<AccountService>();
app.MapGrpcService<EnumService>();
app.MapGrpcService<ChoiceService>();
app.MapGrpcService<PresenceMapService>();
app.MapGrpcService<WellKnownTypesService>();
app.MapGrpcService<ExceptionTestService>();
app.MapGrpcService<StreamingTestService>();
app.MapGet("/", () => "gRPC test server is running. Use a gRPC client on http://localhost:50051.");
app.Run();
