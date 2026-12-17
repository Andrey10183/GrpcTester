using System.Globalization;
using System.Text;
using Google.Protobuf.Reflection;

namespace GrpcTester;

internal sealed class ReflectedProtoSource(string? syntax)
{
    private const int MaxFieldNumber = 536870911;
    private readonly StringBuilder _source = new();
    private readonly bool _proto2 = string.IsNullOrEmpty(syntax) || syntax == "proto2";
    private int _indent;

    public static string Render(FileDescriptorProto file)
    {
        var writer = new ReflectedProtoSource(file.Syntax);
        writer.WriteFile(file);
        return writer._source.ToString();
    }

    private void WriteFile(FileDescriptorProto file)
    {
        Line("// Reconstructed from gRPC reflection.");
        if (file.Syntax == "editions")
        {
            var year = file.Edition switch
            {
                Edition.Edition2023 => "2023",
                Edition.Edition2024 => "2024",
                Edition.Edition2026 => "2026",
                _ => throw new InvalidDataException("This descriptor does not specify a supported protobuf edition.")
            };
            Line($"edition = {Quote(year)};");
        }
        else Line($"syntax = {Quote(_proto2 ? "proto2" : file.Syntax)};");

        if (!string.IsNullOrEmpty(file.Package))
        {
            Line();
            Line($"package {file.Package};");
        }
        if (file.Dependencies.Count > 0) Line();
        for (var index = 0; index < file.Dependencies.Count; index++)
        {
            var visibility = file.PublicDependencies.Contains(index) ? "public " : file.WeakDependencies.Contains(index) ? "weak " : "";
            Line($"import {visibility}{Quote(file.Dependencies[index])};");
        }
        if (file.Options is { } options)
        {
            var names = new (string Name, string? Value)[]
            {
                ("csharp_namespace", options.CsharpNamespace),
                ("java_package", options.JavaPackage),
                ("java_outer_classname", options.JavaOuterClassname),
                ("go_package", options.GoPackage)
            };
            foreach (var (name, value) in names)
                if (!string.IsNullOrEmpty(value)) Line($"option {name} = {Quote(value)};");
            if (options.Deprecated) Line("option deprecated = true;");
        }

        var topLevelTypes = file.MessageTypes.ToDictionary(type => "." + Qualify(file.Package, type.Name), StringComparer.Ordinal);
        var extensionGroups = GroupTypes(file.Extensions);
        foreach (var declaration in file.EnumTypes) { Line(); WriteEnum(declaration); }
        foreach (var message in file.MessageTypes.Where(message => !extensionGroups.Contains("." + Qualify(file.Package, message.Name))))
        {
            Line();
            WriteMessage(message, Qualify(file.Package, message.Name));
        }
        foreach (var service in file.Services) { Line(); WriteService(service); }
        if (file.Extensions.Count > 0) { Line(); WriteExtensions(file.Extensions, topLevelTypes); }
    }

    private void WriteMessage(DescriptorProto message, string fullName) =>
        Block($"message {message.Name}", () => WriteMessageBody(message, fullName));

    private void WriteMessageBody(DescriptorProto message, string fullName)
    {
        if (message.Options?.Deprecated == true) Line("option deprecated = true;");
        WriteReserved(message.ReservedRanges.Select(range => Range(range.Start, range.End - 1, MaxFieldNumber)), message.ReservedNames);
        foreach (var range in message.ExtensionRanges)
            Line($"extensions {Range(range.Start, range.End - 1, MaxFieldNumber)};");

        var nestedTypes = message.NestedTypes.ToDictionary(type => "." + Qualify(fullName, type.Name), StringComparer.Ordinal);
        var groups = GroupTypes(message.Fields.Concat(message.Extensions));
        foreach (var nested in message.NestedTypes)
            if (nested.Options?.MapEntry != true && !groups.Contains("." + Qualify(fullName, nested.Name)))
                WriteMessage(nested, Qualify(fullName, nested.Name));
        foreach (var nested in message.EnumTypes) WriteEnum(nested);

        var oneofs = new HashSet<int>();
        foreach (var field in message.Fields)
        {
            if (!IsRealOneofMember(field))
            {
                WriteField(field, nestedTypes);
                continue;
            }
            if (!oneofs.Add(field.OneofIndex)) continue;
            var index = field.OneofIndex;
            Block($"oneof {message.OneofDecls[index].Name}", () =>
            {
                foreach (var choice in message.Fields.Where(choice => IsRealOneofMember(choice) && choice.OneofIndex == index))
                    WriteField(choice, nestedTypes, inOneof: true);
            });
        }
        WriteExtensions(message.Extensions, nestedTypes);
    }

    private void WriteExtensions(IEnumerable<FieldDescriptorProto> extensions, Dictionary<string, DescriptorProto> nestedTypes)
    {
        foreach (var group in extensions.GroupBy(field => field.Extendee))
            Block($"extend {group.Key}", () =>
            {
                foreach (var field in group) WriteField(field, nestedTypes);
            });
    }

    private void WriteField(FieldDescriptorProto field, Dictionary<string, DescriptorProto> nestedTypes, bool inOneof = false)
    {
        var type = FieldType(field);
        var label = inOneof ? "" : field.label switch
        {
            FieldDescriptorProto.Label.LabelRepeated => "repeated ",
            FieldDescriptorProto.Label.LabelRequired => "required ",
            _ when _proto2 || field.Proto3Optional => "optional ",
            _ => ""
        };
        if (nestedTypes.TryGetValue(type, out var nested))
        {
            if (nested.Options?.MapEntry == true)
            {
                var key = nested.Fields.Single(item => item.Number == 1);
                var value = nested.Fields.Single(item => item.Number == 2);
                type = $"map<{FieldType(key)}, {FieldType(value)}>";
                label = "";
            }
            else if (field.type == FieldDescriptorProto.Type.TypeGroup)
            {
                Block($"{label}group {nested.Name} = {Number(field.Number)}{FieldOptions(field)}",
                    () => WriteMessageBody(nested, type.TrimStart('.')));
                return;
            }
        }
        Line($"{label}{type} {field.Name} = {Number(field.Number)}{FieldOptions(field)};");
    }

    private static string FieldOptions(FieldDescriptorProto field)
    {
        var values = new List<string>();
        if (field.ShouldSerializeDefaultValue())
        {
            var value = field.type switch
            {
                FieldDescriptorProto.Type.TypeString => Quote(field.DefaultValue),
                FieldDescriptorProto.Type.TypeBytes => '"' + field.DefaultValue + '"',
                _ => field.DefaultValue
            };
            values.Add($"default = {value}");
        }
        if (!string.IsNullOrEmpty(field.JsonName) && field.JsonName != DefaultJsonName(field.Name))
            values.Add($"json_name = {Quote(field.JsonName)}");
        if (field.Options is { } options)
        {
            if (options.ShouldSerializePacked()) values.Add($"packed = {(options.Packed ? "true" : "false")}");
            if (options.Deprecated) values.Add("deprecated = true");
        }
        return values.Count == 0 ? "" : $" [{string.Join(", ", values)}]";
    }

    private void WriteEnum(EnumDescriptorProto declaration) => Block($"enum {declaration.Name}", () =>
    {
        if (declaration.Options?.AllowAlias == true) Line("option allow_alias = true;");
        if (declaration.Options?.Deprecated == true) Line("option deprecated = true;");
        WriteReserved(declaration.ReservedRanges.Select(range => Range(range.Start, range.End, int.MaxValue)), declaration.ReservedNames);
        foreach (var value in declaration.Values)
        {
            var options = value.Options?.Deprecated == true ? " [deprecated = true]" : "";
            Line($"{value.Name} = {Number(value.Number)}{options};");
        }
    });

    private void WriteService(ServiceDescriptorProto service) => Block($"service {service.Name}", () =>
    {
        if (service.Options?.Deprecated == true) Line("option deprecated = true;");
        foreach (var method in service.Methods)
        {
            var input = (method.ClientStreaming ? "stream " : "") + method.InputType;
            var output = (method.ServerStreaming ? "stream " : "") + method.OutputType;
            var signature = $"rpc {method.Name} ({input}) returns ({output})";
            var deprecated = method.Options?.Deprecated == true;
            var http = GoogleHttpAnnotation.Read(method.Options);
            if (!deprecated && http is null)
            {
                Line(signature + ";");
                continue;
            }
            Block(signature, () =>
            {
                if (deprecated) Line("option deprecated = true;");
                if (http is not null) Block("option (google.api.http) =", () => WriteHttpRule(http), ";");
            });
        }
    });

    private void WriteHttpRule(Dictionary<string, object?> rule)
    {
        foreach (var field in GoogleHttpAnnotation.BindingFields)
        {
            if (rule.GetValueOrDefault(field.Name) is string text) Line($"{field.Name}: {Quote(text)}");
            else if (field.Name == "custom" && rule.GetValueOrDefault("custom") is Dictionary<string, object?> custom)
                Block("custom:", () =>
                {
                    if (custom.GetValueOrDefault("kind") is string kind) Line($"kind: {Quote(kind)}");
                    if (custom.GetValueOrDefault("path") is string path) Line($"path: {Quote(path)}");
                });
        }

        foreach (var binding in GoogleHttpAnnotation.AdditionalBindings(rule))
            Block("additional_bindings:", () => WriteHttpRule(binding));
    }

    private void WriteReserved(IEnumerable<string> numbers, IEnumerable<string> names)
    {
        var ranges = string.Join(", ", numbers);
        var identifiers = string.Join(", ", names.Select(Quote));
        if (ranges.Length > 0) Line($"reserved {ranges};");
        if (identifiers.Length > 0) Line($"reserved {identifiers};");
    }

    private void Block(string header, Action body, string suffix = "")
    {
        Line(header + " {");
        _indent++;
        body();
        _indent--;
        Line("}" + suffix);
    }

    private void Line(string text = "")
    {
        if (text.Length > 0) _source.Append(' ', _indent * 2).Append(text);
        _source.Append('\n');
    }

    private static bool IsRealOneofMember(FieldDescriptorProto field) => field.ShouldSerializeOneofIndex() && !field.Proto3Optional;

    private static HashSet<string> GroupTypes(IEnumerable<FieldDescriptorProto> fields) =>
        fields.Where(field => field.type == FieldDescriptorProto.Type.TypeGroup).Select(field => field.TypeName).ToHashSet(StringComparer.Ordinal);

    private static string FieldType(FieldDescriptorProto field) => !string.IsNullOrEmpty(field.TypeName)
        ? field.TypeName : field.type.ToString()[4..].ToLowerInvariant();

    private static string DefaultJsonName(string name)
    {
        var result = new StringBuilder(name.Length);
        var capitalize = false;
        foreach (var character in name)
        {
            if (character == '_') capitalize = true;
            else
            {
                result.Append(capitalize ? char.ToUpperInvariant(character) : character);
                capitalize = false;
            }
        }
        return result.ToString();
    }

    private static string Qualify(string? parent, string name) => string.IsNullOrEmpty(parent) ? name : $"{parent}.{name}";
    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);
    private static string Range(int start, int end, int max) => start == end ? Number(start) : $"{Number(start)} to {(end == max ? "max" : Number(end))}";

    private static string Quote(string text)
    {
        var result = new StringBuilder(text.Length + 2).Append('"');
        foreach (var character in text)
        {
            if (character is '"' or '\\') result.Append('\\').Append(character);
            else if (character < ' ' || character == '\x7f') result.Append('\\').Append(Convert.ToString(character, 8).PadLeft(3, '0'));
            else result.Append(character);
        }
        return result.Append('"').ToString();
    }
}
