using Google.Protobuf.Reflection;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed record ReflectedType(string Syntax, Edition Edition, byte[] Descriptor, IEnumerable<string> References);
    private sealed record ReflectedService(string FileName, ServiceDescriptorProto Descriptor,
        Dictionary<string, ReflectedType> Types);

    private static string SummarizeReflectionChanges(IReadOnlyList<ProtoDocument> previous,
        IReadOnlyList<Dictionary<string, FileDescriptorProto>> previousFiles, IReadOnlyList<ProtoDocument> updated,
        Dictionary<string, GrpcReflectionTransport.Descriptor> received)
    {
        var oldServices = new Dictionary<string, ReflectedService>(StringComparer.Ordinal);
        for (var index = 0; index < previous.Count; index++)
            IndexReflectedServices(previous[index].Reflection!, previousFiles[index], oldServices);
        var newServices = new Dictionary<string, ReflectedService>(StringComparer.Ordinal);
        var newFiles = received.ToDictionary(entry => entry.Key, entry => entry.Value.File, StringComparer.Ordinal);
        foreach (var document in updated) IndexReflectedServices(document.Reflection!, newFiles, newServices);

        var added = new List<string>();
        var changed = new List<string>();
        var removed = new List<string>();
        foreach (var name in oldServices.Keys.Union(newServices.Keys).Order(StringComparer.Ordinal))
        {
            if (!oldServices.TryGetValue(name, out var before))
            {
                AddReflectionServiceChanges(added, name, newServices[name].Descriptor);
                continue;
            }
            if (!newServices.TryGetValue(name, out var after))
            {
                AddReflectionServiceChanges(removed, name, before.Descriptor);
                continue;
            }

            var oldMethods = before.Descriptor.Methods.ToDictionary(method => method.Name, StringComparer.Ordinal);
            var newMethods = after.Descriptor.Methods.ToDictionary(method => method.Name, StringComparer.Ordinal);
            var rpcChanges = new List<string>();
            foreach (var method in oldMethods.Keys.Union(newMethods.Keys).Order(StringComparer.Ordinal))
            {
                var rpc = $"RPC · {name}/{method}";
                if (!oldMethods.TryGetValue(method, out var oldMethod)) added.Add(rpc);
                else if (!newMethods.TryGetValue(method, out var newMethod)) removed.Add(rpc);
                else if (!SameDescriptor(oldMethod, newMethod) ||
                    !SameReflectedTypes(oldMethod.InputType, oldMethod.OutputType, before.Types, after.Types))
                    rpcChanges.Add(rpc);
            }
            if (before.FileName != after.FileName || !SameDescriptor(before.Descriptor.Options, after.Descriptor.Options) ||
                rpcChanges.Count > 0 || !oldMethods.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(newMethods.Keys))
            {
                changed.Add($"Service · {name}");
                changed.AddRange(rpcChanges);
            }
        }

        var sections = new List<string>();
        AddReflectionChangeSection(sections, "Added", added);
        AddReflectionChangeSection(sections, "Changed", changed);
        AddReflectionChangeSection(sections, "Removed", removed);
        return sections.Count > 0 ? string.Join("\n\n", sections) : "No schema changes.";
    }

    private static void AddReflectionServiceChanges(List<string> changes, string name, ServiceDescriptorProto service)
    {
        changes.Add($"Service · {name}");
        changes.AddRange(service.Methods.Select(method => method.Name).Order(StringComparer.Ordinal)
            .Select(method => $"RPC · {name}/{method}"));
    }

    private static void AddReflectionChangeSection(List<string> sections, string title, List<string> changes)
    {
        if (changes.Count > 0) sections.Add(title + "\n" + string.Join("\n", changes));
    }

    private static void IndexReflectedServices(ReflectionSchema schema, Dictionary<string, FileDescriptorProto> files,
        Dictionary<string, ReflectedService> services)
    {
        var types = new Dictionary<string, ReflectedType>(StringComparer.Ordinal);
        foreach (var name in DescriptorClosure(schema.RootName, files))
        {
            var file = files[name];
            var syntax = string.IsNullOrEmpty(file.Syntax) ? "proto2" : file.Syntax;
            void AddEnums(string prefix, IEnumerable<EnumDescriptorProto> declarations)
            {
                foreach (var declaration in declarations)
                    types[GrpcReflectionTransport.ServiceName(prefix, declaration.Name)] =
                        new(syntax, file.Edition, SerializeDescriptor(declaration), []);
            }
            void AddMessages(string prefix, IEnumerable<DescriptorProto> declarations)
            {
                foreach (var declaration in declarations)
                {
                    var fullName = GrpcReflectionTransport.ServiceName(prefix, declaration.Name);
                    types[fullName] = new(syntax, file.Edition, SerializeDescriptor(declaration),
                        declaration.Fields.Select(field => field.TypeName).Where(type => !string.IsNullOrEmpty(type)));
                    AddEnums(fullName, declaration.EnumTypes);
                    AddMessages(fullName, declaration.NestedTypes);
                }
            }
            AddEnums(file.Package, file.EnumTypes);
            AddMessages(file.Package, file.MessageTypes);
        }

        var root = files[schema.RootName];
        foreach (var service in root.Services)
        {
            var name = GrpcReflectionTransport.ServiceName(root.Package, service.Name);
            if (schema.Services.Contains(name, StringComparer.Ordinal))
                services[name] = new(root.Name, service, types);
        }
    }

    private static bool SameReflectedTypes(string input, string output,
        Dictionary<string, ReflectedType> before, Dictionary<string, ReflectedType> after)
    {
        var pending = new Stack<string>([input, output]);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var reference))
        {
            var name = reference.TrimStart('.');
            if (!visited.Add(name)) continue;
            var oldType = before.GetValueOrDefault(name);
            var newType = after.GetValueOrDefault(name);
            if (oldType is null && newType is null) continue;
            if (oldType is null || newType is null || oldType.Syntax != newType.Syntax || oldType.Edition != newType.Edition ||
                !oldType.Descriptor.AsSpan().SequenceEqual(newType.Descriptor)) return false;
            foreach (var nested in oldType.References) pending.Push(nested);
        }
        return true;
    }

    private static bool SameDescriptor<T>(T? before, T? after) where T : class
    {
        if (before is null || after is null) return before is null && after is null;
        return SerializeDescriptor(before).AsSpan().SequenceEqual(SerializeDescriptor(after));
    }

    private static byte[] SerializeDescriptor<T>(T descriptor) where T : class
    {
        using var bytes = new MemoryStream();
        FileDescriptorSet.Serializer.Serialize(bytes, descriptor);
        return bytes.ToArray();
    }
}
