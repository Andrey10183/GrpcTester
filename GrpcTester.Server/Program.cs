using GrpcTester.Server.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using TlsTestCertificate = GrpcTester.Server.TlsTestCertificate;

var builder = WebApplication.CreateBuilder(args);
var httpPort = builder.Configuration.GetValue("GrpcTest:HttpPort", 50051);
var httpsPort = builder.Configuration.GetValue("GrpcTest:HttpsPort", 50052);
using var certificate = TlsTestCertificate.Create();
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenLocalhost(httpPort, listen => listen.Protocols = HttpProtocols.Http2);
    options.ListenLocalhost(httpsPort, listen =>
    {
        listen.Protocols = HttpProtocols.Http2;
        listen.UseHttps(certificate);
    });
});

builder.Services.AddGrpc();
builder.Services.AddGrpcReflection();
await using var app = builder.Build();
app.MapGrpcService<UtilityService>();
app.MapGrpcService<HttpAnnotationTestService>();
app.MapGrpcService<TimeZoneService>();
app.MapGrpcService<ImportExampleService>();
app.MapGrpcService<CatalogService>();
app.MapGrpcService<AccountService>();
app.MapGrpcService<EnumService>();
app.MapGrpcService<ChoiceService>();
app.MapGrpcService<PresenceMapService>();
app.MapGrpcService<WellKnownTypesService>();
app.MapGrpcService<ExceptionTestService>();
app.MapGrpcService<StreamingTestService>();
app.MapGrpcService<CertificateTestService>();
app.MapGrpcReflectionService();
app.MapGet("/", () => $"gRPC test server is running. Use a gRPC client on http://localhost:{httpPort}.");
await app.StartAsync();
var certificatePath = TlsTestCertificate.WritePublicCertificate(certificate);
app.Logger.LogInformation("TLS test certificate for https://localhost:{HttpsPort}: {CertificatePath}", httpsPort, certificatePath);
await app.WaitForShutdownAsync();
