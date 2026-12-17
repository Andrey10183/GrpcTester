using Google.Protobuf.Reflection;
using ProtoBuf;

namespace GrpcTester;

internal static class GoogleHttpAnnotation
{
    private const int OptionNumber = 72295728;
    internal static readonly IReadOnlyList<ProtoField> BindingFields =
    [
        new(1, "selector", "string", false),
        new(2, "get", "string", false, "pattern"),
        new(3, "put", "string", false, "pattern"),
        new(4, "post", "string", false, "pattern"),
        new(5, "delete", "string", false, "pattern"),
        new(6, "patch", "string", false, "pattern"),
        new(8, "custom", "CustomHttpPattern", false, "pattern"),
        new(7, "body", "string", false),
        new(12, "response_body", "string", false)
    ];
    private static readonly ProtoMessage HttpRule =
        new("HttpRule", [.. BindingFields, new(11, "additional_bindings", "HttpBinding", true)]);
    private static readonly Dictionary<string, ProtoMessage> Types = new()
    {
        ["HttpBinding"] = new("HttpBinding", BindingFields),
        ["CustomHttpPattern"] = new("CustomHttpPattern", [new(1, "kind", "string", false), new(2, "path", "string", false)])
    };
    private static readonly Dictionary<string, ProtoEnum> Enums = [];

    public static Dictionary<string, object?>? Read(MethodOptions? options)
    {
        if (options is null) return null;
        // The serialized method options carry the annotation as a protobuf extension field.
        var data = Extensible.GetValue<byte[]>(FileDescriptorSet.Serializer, options, OptionNumber, DataFormat.Default);
        return data is null ? null : GrpcWireCodec.Decode(data, HttpRule, Types, Enums) as Dictionary<string, object?>;
    }

    public static (string Verb, string Path)? ReadRoute(MethodOptions? options)
    {
        Dictionary<string, object?>? rule;
        try { rule = Read(options); }
        catch (Exception ex) when (ex is ProtoException or InvalidDataException or OverflowException)
        {
            return null;
        }
        if (rule?.GetValueOrDefault("pattern") is not string pattern) return null;
        if (pattern == "custom")
            return rule.GetValueOrDefault("custom") is Dictionary<string, object?> custom &&
                custom.GetValueOrDefault("kind") is string { Length: > 0 } verb &&
                custom.GetValueOrDefault("path") is string { Length: > 0 } customPath
                ? (verb, customPath) : null;

        return rule.GetValueOrDefault(pattern) is string { Length: > 0 } path
            ? (pattern.ToUpperInvariant(), path) : null;
    }

    public static IEnumerable<Dictionary<string, object?>> AdditionalBindings(Dictionary<string, object?> rule) =>
        rule.GetValueOrDefault("additional_bindings") is List<object?> bindings
            ? bindings.OfType<Dictionary<string, object?>>()
            : [];
}
