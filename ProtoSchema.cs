using Google.Protobuf.Reflection;

namespace GrpcTester;

public partial class MainWindow
{
    private sealed class SchemaException(string message, ErrorSource? source) : Exception(message)
    {
        public ErrorSource? SourceLocation { get; } = source;
    }

    private sealed class ImportSnapshots(string directory, IReadOnlyList<SavedProto> workspace,
        IReadOnlyDictionary<string, string>? savedImports, bool useLocalFiles) : IFileSystem
    {
        private readonly StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        public Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);

        private string ImportName(string path) => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');

        private string? FindSnapshot(string path)
        {
            var import = ImportName(path);
            if (Sources.TryGetValue(import, out var cached)) return cached;
            if (!useLocalFiles) return savedImports?.GetValueOrDefault(import);
            var exact = workspace.FirstOrDefault(file => string.Equals(file.SourcePath, path, pathComparison));
            if (exact is not null) return exact.Content;

            var matches = workspace.Where(file => file.SourcePath is { } location && !IsWorkspaceSource(location)
                ? location.Replace('\\', '/').EndsWith("/" + import, pathComparison)
                : string.Equals(file.Name, import, pathComparison)).Take(2).ToArray();
            if (matches.Length > 1)
            {
                if (savedImports is not null && savedImports.TryGetValue(import, out var previous)) return previous;
                throw new InvalidDataException($"Ambiguous import '{import}' matches both '{matches[0].SourcePath}' and '{matches[1].SourcePath}'.");
            }
            return matches.FirstOrDefault()?.Content ?? savedImports?.GetValueOrDefault(import);
        }

        public bool Exists(string path) => FindSnapshot(path) is not null || (useLocalFiles && File.Exists(path));
        public TextReader OpenText(string path)
        {
            var content = FindSnapshot(path) ?? (useLocalFiles ? File.ReadAllText(path) : throw new FileNotFoundException(path));
            Sources[ImportName(path)] = content;
            return new StringReader(content);
        }
    }

    private static SavedProto ToSavedProto(ProtoDocument document) => new()
    {
        Name = document.Name, SourcePath = document.SourcePath, Content = document.Content, Imports = document.Imports,
        Reflection = document.Reflection
    };

    private static ProtoDocument ReadSavedProto(SavedProto proto, IReadOnlyList<SavedProto> workspace) =>
        proto.Reflection is { } reflection
            ? ReadReflectionProto(proto.Name, proto.SourcePath, reflection)
            : ParseProto(proto.Name, proto.SourcePath, proto.Content, workspace, proto.Imports);

    private static ProtoDocument ParseProto(string name, string? sourcePath, string content,
        IReadOnlyList<SavedProto>? workspace = null, IReadOnlyDictionary<string, string>? savedImports = null)
    {
        var useLocalFiles = !IsWorkspaceSource(sourcePath);
        var directory = (useLocalFiles ? Path.GetDirectoryName(sourcePath) : null) ?? Environment.CurrentDirectory;
        var snapshots = new ImportSnapshots(directory, workspace?.Where(file => file.Reflection is null).ToArray() ?? [],
            savedImports, useLocalFiles);
        var schema = new FileDescriptorSet { FileSystem = snapshots };
        schema.AddImportPath(directory);
        schema.Add(name, source: new StringReader(content));
        schema.Process();
        var error = schema.GetErrors().FirstOrDefault(e => e.IsError);
        if (error is not null)
        {
            var source = error.File == name ? content : snapshots.Sources.GetValueOrDefault(error.File.Replace('\\', '/'));
            var location = error.LineNumber > 0 ? $"{error.File}, line {error.LineNumber}, column {error.ColumnNumber}" : error.File;
            throw new SchemaException($"{location}: {error.Message}",
                source is null ? null : new(error.File, source, error.LineNumber, error.ColumnNumber));
        }

        var root = schema.Files.Single(file => file.Name == name);
        return BuildProtoDocument(name, sourcePath, content, root, schema.Files, snapshots.Sources);
    }

    private static ProtoDocument BuildProtoDocument(string name, string? sourcePath, string content, FileDescriptorProto root,
        IEnumerable<FileDescriptorProto> descriptors, Dictionary<string, string> imports, ReflectionSchema? reflection = null)
    {
        var messages = new Dictionary<string, ProtoMessage>(StringComparer.Ordinal);
        var enums = new Dictionary<string, ProtoEnum>(StringComparer.Ordinal);
        var files = descriptors.ToList();
        if (files.Any(file => file.Name == "google/protobuf/any.proto"))
        {
            // An Any payload can name a standard type without importing its definition.
            var standardTypes = new FileDescriptorSet();
            foreach (var builtin in new[] { "wrappers", "timestamp", "duration", "struct" })
            {
                var path = $"google/protobuf/{builtin}.proto";
                if (files.All(file => file.Name != path)) standardTypes.Add(path);
            }
            standardTypes.Process();
            files.AddRange(standardTypes.Files);
        }
        foreach (var file in files)
        {
            AddEnums(file.Package, file.EnumTypes, enums);
            foreach (var message in file.MessageTypes)
                AddMessage(file.Package, message, messages, enums);
        }
        var methods = root.Services.Where(service => reflection is null ||
                reflection.Services.Contains(GrpcReflectionTransport.ServiceName(root.Package, service.Name), StringComparer.Ordinal))
            .SelectMany(service => service.Methods.Select(method =>
            new ServiceMethod(service.Name, method.Name, method.InputType.TrimStart('.'), method.OutputType.TrimStart('.'),
                method.ClientStreaming, method.ServerStreaming, GoogleHttpAnnotation.ReadRoute(method.Options)))).ToList();
        return new(name, sourcePath, content, root.Package ?? "", messages, enums, methods, imports, reflection);
    }

    private sealed record ReflectionSchema(string Address, string RootName, string[] Services, Dictionary<string, string> Descriptors);

    private static IEnumerable<string> DescriptorClosure(string root, IReadOnlyDictionary<string, FileDescriptorProto> files)
    {
        var pending = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(root);
        while (pending.TryPop(out var name))
        {
            if (!seen.Add(name)) continue;
            if (!files.TryGetValue(name, out var file)) throw new InvalidDataException($"Missing reflection descriptor '{name}'.");
            yield return name;
            foreach (var dependency in file.Dependencies) pending.Push(dependency);
        }
    }

    private static ProtoDocument ReadReflectionProto(string name, string? sourcePath, ReflectionSchema schema)
    {
        if (string.IsNullOrWhiteSpace(schema.RootName) || string.IsNullOrWhiteSpace(schema.Address) ||
            schema.Services is not { Length: > 0 } || schema.Descriptors is null || string.IsNullOrWhiteSpace(sourcePath))
            throw new InvalidDataException("A saved reflection schema is incomplete.");
        return BuildReflectionProto(name, sourcePath, schema, DecodeReflectionDescriptors(schema));
    }

    private static Dictionary<string, FileDescriptorProto> DecodeReflectionDescriptors(ReflectionSchema schema) =>
        schema.Descriptors.ToDictionary(entry => entry.Key, entry =>
        {
            var file = GrpcReflectionTransport.DecodeDescriptor(entry.Value);
            if (file.Name != entry.Key) throw new InvalidDataException($"Reflection descriptor '{entry.Key}' has an unexpected file name.");
            return file;
        }, StringComparer.Ordinal);

    private static ProtoDocument BuildReflectionProto(string name, string sourcePath, ReflectionSchema schema,
        IReadOnlyDictionary<string, FileDescriptorProto> descriptors)
    {
        var files = DescriptorClosure(schema.RootName, descriptors).Select(file => descriptors[file]).ToArray();
        var root = files[0];
        var services = root.Services.Select(service => GrpcReflectionTransport.ServiceName(root.Package, service.Name))
            .ToHashSet(StringComparer.Ordinal);
        if (schema.Services.Any(service => !services.Contains(service)))
            throw new InvalidDataException($"Reflection schema '{root.Name}' is missing a selected service.");
        var document = BuildProtoDocument(name, sourcePath, "", root, files, new(StringComparer.Ordinal), schema);
        if (document.Methods.Any(method => !document.Messages.ContainsKey(method.Input) || !document.Messages.ContainsKey(method.Output)))
            throw new InvalidDataException($"Reflection schema '{root.Name}' is missing request or response types.");
        return document;
    }

    private static string QualifiedName(string? parent, string name) =>
        string.IsNullOrEmpty(parent) ? name : parent + "." + name;

    private static void AddEnums(string? parent, IEnumerable<EnumDescriptorProto> definitions, Dictionary<string, ProtoEnum> enums)
    {
        foreach (var definition in definitions)
        {
            var name = QualifiedName(parent, definition.Name);
            var values = new Dictionary<int, string>();
            foreach (var value in definition.Values) values.TryAdd(value.Number, value.Name);
            var numbers = definition.Values.ToDictionary(value => value.Name, value => value.Number, StringComparer.Ordinal);
            enums.Add(name, new(name, values, numbers));
        }
    }

    private static void AddMessage(string? parent, DescriptorProto descriptor, Dictionary<string, ProtoMessage> messages,
        Dictionary<string, ProtoEnum> enums)
    {
        var name = QualifiedName(parent, descriptor.Name);
        var maps = descriptor.NestedTypes.Where(type => type.Options?.MapEntry == true)
            .ToDictionary(type => QualifiedName(name, type.Name));
        var fields = new List<ProtoField>();
        foreach (var field in descriptor.Fields.OrderBy(field => field.Number))
        {
            var type = FieldType(field);
            if (maps.TryGetValue(type, out var entry))
                fields.Add(new(field.Number, field.Name, FieldType(entry.Fields[1]), false, MapKeyType: FieldType(entry.Fields[0])));
            else
                fields.Add(new(field.Number, field.Name, type, field.label == FieldDescriptorProto.Label.LabelRepeated,
                    field.ShouldSerializeOneofIndex() && !field.Proto3Optional ? descriptor.OneofDecls[field.OneofIndex].Name : null,
                    field.Proto3Optional));
        }
        messages.Add(name, new(name, fields));
        AddEnums(name, descriptor.EnumTypes, enums);
        foreach (var nested in descriptor.NestedTypes.Where(type => type.Options?.MapEntry != true))
            AddMessage(name, nested, messages, enums);
    }

    private static string FieldType(FieldDescriptorProto field) => string.IsNullOrEmpty(field.TypeName)
        ? field.type.ToString()["Type".Length..].ToLowerInvariant() : field.TypeName.TrimStart('.');
}
