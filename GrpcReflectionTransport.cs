using System.Text.Json;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;

namespace GrpcTester;

internal sealed class GrpcReflectionTransport(Uri address, IReadOnlyList<GrpcMetadata> metadata, string? certificate)
{
    private static readonly Marshaller<byte[]> Bytes = Marshallers.Create<byte[]>(data => data, data => data);
    private static readonly ProtoMessage Request = new("ReflectionRequest",
        [new(3, "file_by_filename", "string", false), new(4, "file_containing_symbol", "string", false),
         new(7, "list_services", "string", false)]);
    private static readonly ProtoMessage Response = new("ReflectionResponse",
        [new(4, "files", "Files", false), new(6, "services", "Services", false), new(7, "error", "Error", false)]);
    private static readonly Dictionary<string, ProtoMessage> Types = new[]
    {
        new ProtoMessage("Files", [new(1, "file_descriptor_proto", "bytes", true)]),
        new ProtoMessage("Services", [new(1, "service", "Service", true)]),
        new ProtoMessage("Service", [new(1, "name", "string", false)]),
        new ProtoMessage("Error", [new(1, "code", "int32", false), new(2, "message", "string", false)])
    }.ToDictionary(type => type.Name);
    private static readonly Dictionary<string, ProtoEnum> Enums = [];

    internal sealed record Catalog(string Protocol, string[] Services);
    internal sealed record Descriptor(FileDescriptorProto File, string Base64);

    public async Task<Catalog> ListAsync(CancellationToken cancellationToken)
    {
        try { return await ListAsync("v1", cancellationToken); }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            return await ListAsync("v1alpha", cancellationToken);
        }
    }

    private Task<Catalog> ListAsync(string protocol, CancellationToken cancellationToken) =>
        RunAsync(protocol, async send =>
        {
            var response = await send("list_services", "");
            var services = ReadList(response, "services", "service")
                .OfType<Dictionary<string, object?>>().Select(service => service.GetValueOrDefault("name") as string)
                .OfType<string>().Where(name => name.Length > 0 && !name.StartsWith("grpc.reflection.", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new Catalog(protocol, services);
        }, cancellationToken);

    public Task<Dictionary<string, Descriptor>> LoadAsync(string protocol, IReadOnlyList<string> services,
        CancellationToken cancellationToken, IReadOnlyList<string>? previousRoots = null) =>
        RunAsync(protocol, async send =>
        {
            var files = new Dictionary<string, Descriptor>(StringComparer.Ordinal);
            void AddFiles(Dictionary<string, object?> response)
            {
                foreach (var encoded in ReadList(response, "files", "file_descriptor_proto").OfType<string>())
                {
                    var file = DecodeDescriptor(encoded);
                    if (files.TryGetValue(file.Name, out var previous) && previous.Base64 != encoded)
                        throw new InvalidDataException($"Reflection returned conflicting schemas for '{file.Name}'.");
                    files.TryAdd(file.Name, new(file, encoded));
                }
            }

            var loadedServices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var service in services)
            {
                if (!loadedServices.Contains(service))
                {
                    AddFiles(await send("file_containing_symbol", service));
                    loadedServices.UnionWith(files.Values.SelectMany(descriptor => descriptor.File.Services
                        .Select(item => ServiceName(descriptor.File.Package, item.Name))));
                    if (!loadedServices.Contains(service))
                        throw new InvalidDataException($"Reflection did not return the schema for '{service}'.");
                }
            }
            foreach (var name in previousRoots ?? [])
            {
                if (files.ContainsKey(name)) continue;
                try { AddFiles(await send("file_by_filename", name)); }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound) { }
            }
            var pending = new Queue<string>(files.Values.SelectMany(descriptor => descriptor.File.Dependencies));
            while (pending.TryDequeue(out var name))
            {
                if (files.ContainsKey(name)) continue;
                var previous = files.Keys.ToHashSet(StringComparer.Ordinal);
                AddFiles(await send("file_by_filename", name));
                if (!files.ContainsKey(name)) throw new InvalidDataException($"Reflection did not return dependency '{name}'.");
                foreach (var dependency in files.Where(entry => !previous.Contains(entry.Key)).SelectMany(entry => entry.Value.File.Dependencies))
                    pending.Enqueue(dependency);
            }
            return files;
        }, cancellationToken);

    internal static string ServiceName(string? package, string name) =>
        string.IsNullOrEmpty(package) ? name : $"{package}.{name}";

    internal static FileDescriptorProto DecodeDescriptor(string encoded)
    {
        var file = FileDescriptorSet.Serializer.Deserialize<FileDescriptorProto>(Convert.FromBase64String(encoded).AsMemory());
        if (string.IsNullOrWhiteSpace(file.Name)) throw new InvalidDataException("A reflection descriptor is missing its file name.");
        return file;
    }

    private static List<object?> ReadList(Dictionary<string, object?> response, string field, string list)
    {
        if (response.GetValueOrDefault(field) is Dictionary<string, object?> envelope &&
            envelope.GetValueOrDefault(list) is List<object?> items) return items;
        throw new InvalidDataException("The server returned an unexpected reflection response.");
    }

    private async Task<T> RunAsync<T>(string protocol, Func<Func<string, string, Task<Dictionary<string, object?>>>, Task<T>> run,
        CancellationToken cancellationToken)
    {
        var resources = GrpcStreamingTransport.CreateHandler(certificate);
        using var trustedCertificate = resources.Certificate;
        using var handler = resources.Handler;
        using var client = new HttpClient(handler);
        using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpClient = client });
        var method = new Method<byte[], byte[]>(MethodType.DuplexStreaming, $"grpc.reflection.{protocol}.ServerReflection",
            "ServerReflectionInfo", Bytes, Bytes);
        using var call = channel.CreateCallInvoker().AsyncDuplexStreamingCall(method, null,
            new CallOptions(headers: GrpcTransport.CreateGrpcMetadata(metadata), cancellationToken: cancellationToken));

        async Task<Dictionary<string, object?>> Send(string field, string value)
        {
            var json = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [field] = value });
            await call.RequestStream.WriteAsync(GrpcWireCodec.Encode(json, Request, Types, Enums));
            if (!await call.ResponseStream.MoveNext(cancellationToken))
                throw new InvalidDataException("The server ended reflection before sending a response.");
            var response = (Dictionary<string, object?>)GrpcWireCodec.Decode(call.ResponseStream.Current, Response, Types, Enums)!;
            if (response.GetValueOrDefault("error") is Dictionary<string, object?> error)
                throw new RpcException(new Status((StatusCode)(error.GetValueOrDefault("code") as int? ?? (int)StatusCode.Unknown),
                    error.GetValueOrDefault("message") as string ?? "Reflection request failed."));
            return response;
        }

        var result = await run(Send);
        await call.RequestStream.CompleteAsync();
        if (await call.ResponseStream.MoveNext(cancellationToken))
            throw new InvalidDataException("The server returned an unsolicited reflection response.");
        return result;
    }
}
