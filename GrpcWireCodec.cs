using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GrpcTester;

internal static class GrpcWireCodec
{
    public static byte[] Encode(JsonElement json, ProtoMessage message, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        if (message.Name == "Duration") return EncodeDuration(json);
        if (message.Name == "Any") return EncodeAny(json, messages, enums);
        if (message.Name == "Value") return EncodeValue(json, messages, enums);
        if (message.Name == "ListValue") return EncodeListValue(json, messages, enums);
        if (TryGetWrapperValueType(message.Name, out var wrapperValueType))
            return EncodeWrapper(json, wrapperValueType, messages, enums);
        return EncodeOrdinary(json, message, messages, enums);
    }

    private static byte[] EncodeOrdinary(JsonElement json, ProtoMessage message, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The JSON request root must be an object.");
        var activeOneofs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in message.Fields.Where(x => x.OneofGroup is not null))
        {
            if (!TryProperty(json, field.Name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            // Protobuf oneof allows only one value. When several are present in the editor JSON,
            // selecting by schema order gives a predictable "last declared option wins" behavior.
            activeOneofs[field.OneofGroup!] = field.Name;
        }
        using var output = new MemoryStream();
        foreach (var field in message.Fields)
        {
            if (!TryProperty(json, field.Name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (field.OneofGroup is { } group && activeOneofs[group] != field.Name) continue;
            if (field.MapKeyType is { } mapKeyType)
            {
                if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"Map field '{field.Name}' must be a JSON object.");
                foreach (var entry in value.EnumerateObject()) WriteMapEntry(output, field, mapKeyType, entry, messages, enums);
                continue;
            }
            if (field.Repeated)
            {
                if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Field '{field.Name}' must be an array.");
                foreach (var item in value.EnumerateArray()) WriteField(output, field, item, messages, enums);
            }
            else WriteField(output, field, value, messages, enums);
        }
        return output.ToArray();
    }

    public static object? Decode(ReadOnlySpan<byte> data, ProtoMessage message, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        if (message.Name == "Duration") return DecodeDuration(data);
        if (message.Name == "Any") return DecodeAny(data, messages, enums);
        if (message.Name == "Value") return DecodeValue(data, messages, enums);
        if (message.Name == "ListValue") return DecodeListValue(data, messages, enums);
        if (TryGetWrapperValueType(message.Name, out var wrapperType))
        {
            var fields = DecodeOrdinary(data, message, messages, enums);
            var value = fields.GetValueOrDefault("value") ?? DefaultWktScalar(wrapperType);
            return wrapperType is "int64" or "uint64" ? Convert.ToString(value, CultureInfo.InvariantCulture)! : value;
        }
        return DecodeOrdinary(data, message, messages, enums);
    }

    private static Dictionary<string, object?> DecodeOrdinary(ReadOnlySpan<byte> data, ProtoMessage message,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var result = new Dictionary<string, object?>();
        var repeated = new Dictionary<string, List<object?>>();
        var maps = new Dictionary<string, Dictionary<string, object?>>();
        var activeOneofs = new Dictionary<string, string>(StringComparer.Ordinal);
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var number = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (number == 0) throw new InvalidDataException("Invalid protobuf field number 0.");
            var field = message.Fields.FirstOrDefault(x => x.Number == number);
            if (field is null) { SkipField(data, ref offset, wireType); continue; }
            if (field.MapKeyType is { } mapKeyType)
            {
                if (wireType != 2) throw new InvalidDataException($"Map field '{field.Name}' must use the length-delimited wire type.");
                var entryData = ReadLengthDelimited(data, ref offset);
                var entryMessage = new ProtoMessage($"{field.Name}Entry", [
                    new ProtoField(1, "key", mapKeyType, false), new ProtoField(2, "value", field.Type, false)]);
                if (Decode(entryData, entryMessage, messages, enums) is not Dictionary<string, object?> entry)
                    throw new InvalidDataException($"Invalid map entry for field '{field.Name}'.");
                var key = entry.GetValueOrDefault("key") ?? DefaultValue(mapKeyType, messages, enums);
                var mapValue = entry.GetValueOrDefault("value") ?? DefaultValue(field.Type, messages, enums);
                if (!maps.TryGetValue(field.Name, out var map)) maps[field.Name] = map = new Dictionary<string, object?>();
                map[MapKeyToString(key)] = mapValue;
                continue;
            }
            var value = ReadValue(data, ref offset, field.Type, wireType, messages, enums);
            if (field.Repeated)
            {
                if (!repeated.TryGetValue(field.Name, out var list)) repeated[field.Name] = list = [];
                if (value is List<object?> packed) list.AddRange(packed); else list.Add(value);
            }
            else
            {
                if (field.OneofGroup is { } group)
                {
                    if (activeOneofs.TryGetValue(group, out var previousField)) result.Remove(previousField);
                    activeOneofs[group] = field.Name;
                }
                result[field.Name] = value;
                if (field.OneofGroup is { } groupName) result[groupName] = field.Name;
            }
        }
        foreach (var field in message.Fields.Where(x => x.Repeated)) result[field.Name] = repeated.GetValueOrDefault(field.Name) ?? [];
        foreach (var field in message.Fields.Where(x => x.MapKeyType is not null)) result[field.Name] = maps.GetValueOrDefault(field.Name) ?? new Dictionary<string, object?>();
        return result;
    }

    private static void WriteMapEntry(Stream output, ProtoField field, string keyType, JsonProperty entry,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var entryBytes = new MemoryStream();
        using var keyDocument = JsonDocument.Parse(JsonSerializer.Serialize(ParseMapKey(entry.Name, keyType)));
        WriteField(entryBytes, new ProtoField(1, "key", keyType, false), keyDocument.RootElement, messages, enums);
        WriteField(entryBytes, new ProtoField(2, "value", field.Type, false), entry.Value, messages, enums);
        WriteVarint(output, ((ulong)(uint)field.Number << 3) | 2);
        WriteLengthDelimited(output, entryBytes.ToArray());
    }

    private static byte[] EncodeWrapper(JsonElement json, string valueType,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var wrapper = new ProtoMessage("Wrapper", [new ProtoField(1, "value", valueType, false)]);
        var document = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, JsonElement> { ["value"] = json.Clone() }));
        using (document) return EncodeOrdinary(document.RootElement, wrapper, messages, enums);
    }

    private static object DefaultWktScalar(string type) => type switch
    {
        "string" or "bytes" => "", "bool" => false, "float" or "double" => 0d,
        "int32" => 0, "uint32" => 0u, "int64" or "uint64" => "0", _ => 0
    };

    internal static bool TryGetWrapperValueType(string messageName, out string valueType)
    {
        valueType = messageName switch
        {
            "DoubleValue" => "double", "FloatValue" => "float", "Int64Value" => "int64",
            "UInt64Value" => "uint64", "Int32Value" => "int32", "UInt32Value" => "uint32",
            "BoolValue" => "bool", "StringValue" => "string", "BytesValue" => "bytes", _ => ""
        };
        return valueType.Length > 0;
    }

    private static byte[] EncodeDuration(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.String) throw new InvalidDataException("Duration must use the protobuf JSON string form, for example '1.25s'.");
        var match = System.Text.RegularExpressions.Regex.Match(json.GetString()!, @"^(?<negative>-)?(?<seconds>\d+)(?:\.(?<fraction>\d{1,9}))?s$");
        if (!match.Success) throw new InvalidDataException("Invalid Duration. Use seconds with an optional fraction and trailing 's'.");
        var seconds = long.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture);
        var nanos = match.Groups["fraction"].Success
            ? int.Parse(match.Groups["fraction"].Value.PadRight(9, '0'), CultureInfo.InvariantCulture) : 0;
        if (match.Groups["negative"].Success) { seconds = -seconds; nanos = -nanos; }
        if (seconds < -315_576_000_000L || seconds > 315_576_000_000L || Math.Abs((long)nanos) >= 1_000_000_000)
            throw new InvalidDataException("Duration is outside the protobuf range.");
        var fields = new ProtoMessage("Duration", [new ProtoField(1, "seconds", "int64", false), new ProtoField(2, "nanos", "int32", false)]);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { seconds, nanos }));
        return EncodeOrdinary(document.RootElement, fields, new Dictionary<string, ProtoMessage>(), new Dictionary<string, ProtoEnum>());
    }

    private static string DecodeDuration(ReadOnlySpan<byte> data)
    {
        var fields = new ProtoMessage("Duration", [new ProtoField(1, "seconds", "int64", false), new ProtoField(2, "nanos", "int32", false)]);
        var decoded = DecodeOrdinary(data, fields, new Dictionary<string, ProtoMessage>(), new Dictionary<string, ProtoEnum>());
        var seconds = Convert.ToInt64(decoded.GetValueOrDefault("seconds") ?? 0L, CultureInfo.InvariantCulture);
        var nanos = Convert.ToInt32(decoded.GetValueOrDefault("nanos") ?? 0, CultureInfo.InvariantCulture);
        var negative = seconds < 0 || nanos < 0;
        var whole = Math.Abs(seconds);
        var fraction = Math.Abs(nanos);
        var text = fraction == 0 ? whole.ToString(CultureInfo.InvariantCulture) :
            $"{whole}.{fraction:D9}".TrimEnd('0');
        return (negative ? "-" : "") + text + "s";
    }

    private static byte[] EncodeAny(JsonElement json, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("@type", out var typeElement))
            throw new InvalidDataException("Any JSON must include an '@type' property.");
        var typeUrl = typeElement.GetString() ?? throw new InvalidDataException("Any '@type' must be a string.");
        var shortName = typeUrl.Split('/').Last().Split('.').Last();
        byte[] payload;
        if (!messages.TryGetValue(shortName, out var embeddedType))
        {
            if (json.TryGetProperty("value", out var rawValue) && rawValue.ValueKind == JsonValueKind.String)
            {
                try { payload = Convert.FromBase64String(rawValue.GetString()!); }
                catch (FormatException ex) { throw new InvalidDataException("Unknown Any types require 'value' to contain base64 bytes.", ex); }
            }
            else throw new InvalidDataException($"Any type '{typeUrl}' is not defined in the loaded .proto file.");
        }
        else
        {
            JsonElement embeddedJson;
            if (IsSpecialJsonWkt(shortName))
            {
                if (!json.TryGetProperty("value", out embeddedJson)) throw new InvalidDataException("Any values containing well-known types require a 'value' property.");
                if (shortName == "Timestamp") embeddedJson = TimestampJsonToMessage(embeddedJson);
            }
            else
            {
                var objectNode = JsonNode.Parse(json.GetRawText())!.AsObject();
                objectNode.Remove("@type");
                using var embeddedDocument = JsonDocument.Parse(objectNode.ToJsonString());
                embeddedJson = embeddedDocument.RootElement.Clone();
                payload = Encode(embeddedJson, embeddedType, messages, enums);
                goto Encoded;
            }
            payload = Encode(embeddedJson, embeddedType, messages, enums);
        }

    Encoded:
        using var output = new MemoryStream();
        WriteVarint(output, 0x0A); WriteLengthDelimited(output, Encoding.UTF8.GetBytes(typeUrl));
        WriteVarint(output, 0x12); WriteLengthDelimited(output, payload);
        return output.ToArray();
    }

    private static object DecodeAny(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        string typeUrl = ""; byte[] payload = [];
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            switch ((int)(tag >> 3))
            {
                case 1 when (tag & 7) == 2: typeUrl = Encoding.UTF8.GetString(ReadLengthDelimited(data, ref offset)); break;
                case 2 when (tag & 7) == 2: payload = ReadLengthDelimited(data, ref offset); break;
                default: SkipField(data, ref offset, (int)(tag & 7)); break;
            }
        }
        var shortName = typeUrl.Split('/').Last().Split('.').Last();
        if (!messages.TryGetValue(shortName, out var embeddedType))
            return new Dictionary<string, object?> { ["@type"] = typeUrl, ["value"] = Convert.ToBase64String(payload) };
        var decoded = Decode(payload, embeddedType, messages, enums);
        if (IsSpecialJsonWkt(shortName))
        {
            if (shortName == "Timestamp" && decoded is Dictionary<string, object?> timestamp)
                decoded = TimestampMessageToJson(timestamp);
            return new Dictionary<string, object?> { ["@type"] = typeUrl, ["value"] = decoded };
        }
        var result = new Dictionary<string, object?> { ["@type"] = typeUrl };
        if (decoded is Dictionary<string, object?> fields)
            foreach (var item in fields) result[item.Key] = item.Value;
        return result;
    }

    private static bool IsSpecialJsonWkt(string name) => name is "Timestamp" or "Duration" or "Struct" or "Value" or "ListValue" || TryGetWrapperValueType(name, out _);

    private static JsonElement TimestampJsonToMessage(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.String) throw new InvalidDataException("Timestamp inside Any must use the protobuf JSON timestamp string form.");
        var text = json.GetString()!;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"^(?<seconds>-?\d+)(?:\.(?<fraction>\d{1,9}))?Z$");
        if (!match.Success) throw new InvalidDataException("Invalid Timestamp JSON value.");
        var seconds = long.Parse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture);
        var nanos = match.Groups["fraction"].Success ? int.Parse(match.Groups["fraction"].Value.PadRight(9, '0'), CultureInfo.InvariantCulture) : 0;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { seconds, nanos }));
        return doc.RootElement.Clone();
    }

    private static string TimestampMessageToJson(Dictionary<string, object?> timestamp)
    {
        var seconds = Convert.ToInt64(timestamp.GetValueOrDefault("seconds") ?? 0L, CultureInfo.InvariantCulture);
        var nanos = Convert.ToInt32(timestamp.GetValueOrDefault("nanos") ?? 0, CultureInfo.InvariantCulture);
        var instant = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanos / 100);
        var fraction = nanos == 0 ? "" : $".{Math.Abs(nanos):D9}".TrimEnd('0');
        return instant.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + fraction + "Z";
    }

    private static byte[] EncodeValue(JsonElement json, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        using var output = new MemoryStream();
        switch (json.ValueKind)
        {
            case JsonValueKind.Null:
                WriteVarint(output, 0x08); WriteVarint(output, 0); break;
            case JsonValueKind.Number:
                WriteVarint(output, 0x11); WriteFixed64(output, BitConverter.DoubleToInt64Bits(json.GetDouble())); break;
            case JsonValueKind.String:
                WriteVarint(output, 0x1A); WriteLengthDelimited(output, Encoding.UTF8.GetBytes(json.GetString() ?? "")); break;
            case JsonValueKind.False: case JsonValueKind.True:
                WriteVarint(output, 0x20); WriteVarint(output, json.GetBoolean() ? 1UL : 0UL); break;
            case JsonValueKind.Object:
                WriteVarint(output, 0x2A); WriteLengthDelimited(output, Encode(json, messages["Struct"], messages, enums)); break;
            case JsonValueKind.Array:
                WriteVarint(output, 0x32); WriteLengthDelimited(output, EncodeListValue(json, messages, enums)); break;
            default: throw new InvalidDataException("Unsupported JSON value for google.protobuf.Value.");
        }
        return output.ToArray();
    }

    private static object? DecodeValue(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        object? result = null;
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            switch ((int)(tag >> 3))
            {
                case 1: _ = ReadVarint(data, ref offset); result = null; break;
                case 2: result = BitConverter.Int64BitsToDouble(ReadInt64(data, ref offset)); break;
                case 3: result = Encoding.UTF8.GetString(ReadLengthDelimited(data, ref offset)); break;
                case 4: result = ReadVarint(data, ref offset) != 0; break;
                case 5: result = Decode(ReadLengthDelimited(data, ref offset), messages["Struct"], messages, enums); break;
                case 6: result = DecodeListValue(ReadLengthDelimited(data, ref offset), messages, enums); break;
                default: SkipField(data, ref offset, (int)(tag & 7)); break;
            }
        }
        return result;
    }

    private static byte[] EncodeListValue(JsonElement json, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        if (json.ValueKind != JsonValueKind.Array) throw new InvalidDataException("google.protobuf.ListValue must be represented by a JSON array.");
        using var output = new MemoryStream();
        var valueField = new ProtoField(1, "values", "Value", true);
        foreach (var item in json.EnumerateArray()) WriteField(output, valueField, item, messages, enums);
        return output.ToArray();
    }

    private static object DecodeListValue(ReadOnlySpan<byte> data, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var values = new List<object?>(); var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            if ((tag >> 3) == 1) values.Add(DecodeValue(ReadLengthDelimited(data, ref offset), messages, enums));
            else SkipField(data, ref offset, (int)(tag & 7));
        }
        return values;
    }

    private static object ParseMapKey(string key, string rawType) => Normalize(rawType) switch
    {
        "string" => key,
        "bool" => bool.Parse(key),
        "int32" or "sint32" or "sfixed32" => int.Parse(key, CultureInfo.InvariantCulture),
        "uint32" or "fixed32" => uint.Parse(key, CultureInfo.InvariantCulture),
        "int64" or "sint64" or "sfixed64" => long.Parse(key, CultureInfo.InvariantCulture),
        "uint64" or "fixed64" => ulong.Parse(key, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Unsupported protobuf map key type '{rawType}'.")
    };

    private static string MapKeyToString(object? key) => key switch
    {
        null => "",
        bool value => value ? "true" : "false",
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        _ => key.ToString() ?? ""
    };

    private static object? DefaultValue(string rawType, IReadOnlyDictionary<string, ProtoMessage> messages,
        IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var type = Normalize(rawType);
        if (enums.TryGetValue(type, out var definition))
            return definition.Values.TryGetValue(0, out var name) ? name : 0;
        if (messages.ContainsKey(type)) return new Dictionary<string, object?>();
        return type switch
        {
            "string" => "", "bytes" => "", "bool" => false,
            "double" or "float" => 0d,
            "int32" or "sint32" or "sfixed32" => 0,
            "uint32" or "fixed32" => 0u,
            "int64" or "sint64" or "sfixed64" => 0L,
            "uint64" or "fixed64" => 0UL,
            _ => null
        };
    }

    private static void WriteField(Stream output, ProtoField field, JsonElement value,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var type = Normalize(field.Type);
        if (enums.TryGetValue(type, out var enumDefinition))
        {
            WriteVarint(output, ((ulong)(uint)field.Number << 3));
            WriteVarint(output, GetEnumNumber(value, enumDefinition));
            return;
        }
        WriteVarint(output, ((ulong)(uint)field.Number << 3) | (uint)WireType(type));
        switch (type)
        {
            case "string": WriteLengthDelimited(output, Encoding.UTF8.GetBytes(value.GetString() ?? "")); break;
            case "bytes": WriteLengthDelimited(output, Convert.FromBase64String(value.GetString() ?? "")); break;
            case "double": WriteFixed64(output, BitConverter.DoubleToInt64Bits(value.GetDouble())); break;
            case "float": WriteFixed32(output, BitConverter.SingleToInt32Bits(value.GetSingle())); break;
            case "bool": WriteVarint(output, value.GetBoolean() ? 1UL : 0UL); break;
            case "int32": case "int64": case "uint32": case "uint64": case "enum":
                WriteVarint(output, ToVarint(value)); break;
            case "sint32": case "sint64":
                var signed = value.GetInt64();
                WriteVarint(output, unchecked((ulong)((signed << 1) ^ (signed >> 63)))); break;
            case "fixed32": WriteFixed32(output, unchecked((int)value.GetUInt32())); break;
            case "sfixed32": WriteFixed32(output, value.GetInt32()); break;
            case "fixed64": WriteFixed64(output, unchecked((long)value.GetUInt64())); break;
            case "sfixed64": WriteFixed64(output, value.GetInt64()); break;
            default:
                if (!messages.TryGetValue(type, out var nested)) throw new InvalidDataException($"Unknown protobuf type: {field.Type}");
                WriteLengthDelimited(output, Encode(value, nested, messages, enums)); break;
        }
    }

    private static object? ReadValue(ReadOnlySpan<byte> data, ref int offset, string rawType, int wireType,
        IReadOnlyDictionary<string, ProtoMessage> messages, IReadOnlyDictionary<string, ProtoEnum> enums)
    {
        var type = Normalize(rawType);
        var isEnum = enums.TryGetValue(type, out var enumDefinition);
        var scalarType = isEnum ? "enum" : type;
        if (wireType == 2 && (isEnum || IsPackable(type)))
        {
            var packedData = ReadLengthDelimited(data, ref offset);
            var values = new List<object?>(); var packedOffset = 0;
            while (packedOffset < packedData.Length)
            {
                var packedValue = ReadScalar(packedData, ref packedOffset, scalarType, WireType(scalarType));
                values.Add(isEnum ? EnumName(Convert.ToInt32(packedValue), enumDefinition!) : packedValue);
            }
            return values;
        }
        if (wireType != WireType(scalarType)) throw new InvalidDataException($"Protobuf wire type does not match field type '{rawType}'.");
        var value = ReadScalar(data, ref offset, scalarType, wireType, messages, enums);
        return isEnum ? EnumName(Convert.ToInt32(value), enumDefinition!) : value;
    }

    private static object? ReadScalar(ReadOnlySpan<byte> data, ref int offset, string type, int wireType,
        IReadOnlyDictionary<string, ProtoMessage>? messages = null, IReadOnlyDictionary<string, ProtoEnum>? enums = null)
    {
        switch (type)
        {
            case "string": return Encoding.UTF8.GetString(ReadLengthDelimited(data, ref offset));
            case "bytes": return Convert.ToBase64String(ReadLengthDelimited(data, ref offset));
            case "double": return BitConverter.Int64BitsToDouble(ReadInt64(data, ref offset));
            case "float": return BitConverter.Int32BitsToSingle(ReadInt32(data, ref offset));
            case "bool": return ReadVarint(data, ref offset) != 0;
            case "int32": return unchecked((int)ReadVarint(data, ref offset));
            case "int64": return unchecked((long)ReadVarint(data, ref offset));
            case "uint32": return unchecked((uint)ReadVarint(data, ref offset));
            case "uint64": return ReadVarint(data, ref offset);
            case "sint32": return ZigZagDecode32(ReadVarint(data, ref offset));
            case "sint64": return ZigZagDecode64(ReadVarint(data, ref offset));
            case "fixed32": return ReadUInt32(data, ref offset);
            case "sfixed32": return ReadInt32(data, ref offset);
            case "fixed64": return ReadUInt64(data, ref offset);
            case "sfixed64": return ReadInt64(data, ref offset);
            case "enum": return unchecked((int)ReadVarint(data, ref offset));
            default:
                var bytes = ReadLengthDelimited(data, ref offset);
                if (messages is null || !messages.TryGetValue(type, out var nested)) return Convert.ToBase64String(bytes);
                return Decode(bytes, nested, messages, enums ?? new Dictionary<string, ProtoEnum>());
        }
    }

    private static ulong GetEnumNumber(JsonElement value, ProtoEnum enumDefinition)
    {
        if (value.ValueKind == JsonValueKind.Number) return unchecked((ulong)value.GetInt32());
        var name = value.GetString();
        var match = enumDefinition.Values.FirstOrDefault(x => string.Equals(x.Value, name, StringComparison.Ordinal));
        if (match.Value is not null) return unchecked((ulong)match.Key);
        throw new InvalidDataException($"Unknown value '{name}' for enum '{enumDefinition.Name}'.");
    }

    private static string EnumName(int number, ProtoEnum enumDefinition) =>
        enumDefinition.Values.TryGetValue(number, out var name) ? name : number.ToString(CultureInfo.InvariantCulture);

    private static int WireType(string type) => type switch
    {
        "double" or "fixed64" or "sfixed64" => 1,
        "string" or "bytes" => 2,
        "float" or "fixed32" or "sfixed32" => 5,
        _ when IsScalar(type) => 0,
        _ => 2
    };

    private static bool IsPackable(string type) => IsScalar(type) && type is not "string" and not "bytes";
    private static bool IsScalar(string type) => type is "double" or "float" or "int32" or "int64" or "uint32" or "uint64" or "sint32" or "sint64" or "fixed32" or "fixed64" or "sfixed32" or "sfixed64" or "bool" or "enum";
    private static string Normalize(string type) => type.TrimStart('.').Split('.').Last();

    private static bool TryProperty(JsonElement json, string name, out JsonElement value)
    {
        if (json.TryGetProperty(name, out value)) return true;
        var camel = RegexUnderscoreToCamel(name);
        return json.TryGetProperty(camel, out value);
    }

    private static string RegexUnderscoreToCamel(string name)
    {
        var sb = new StringBuilder(name.Length); var upper = false;
        foreach (var c in name) { if (c == '_') upper = true; else { sb.Append(upper ? char.ToUpperInvariant(c) : c); upper = false; } }
        return sb.ToString();
    }

    private static ulong ToVarint(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? ulong.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : unchecked((ulong)long.Parse(value.GetString()!, CultureInfo.InvariantCulture))
        : value.TryGetUInt64(out var unsigned) ? unsigned : unchecked((ulong)value.GetInt64());

    private static void WriteLengthDelimited(Stream output, byte[] bytes) { WriteVarint(output, (ulong)bytes.Length); output.Write(bytes); }
    private static void WriteVarint(Stream output, ulong value) { while (value >= 0x80) { output.WriteByte((byte)(value | 0x80)); value >>= 7; } output.WriteByte((byte)value); }
    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong value = 0; var shift = 0;
        while (offset < data.Length && shift < 70) { var b = data[offset++]; value |= (ulong)(b & 0x7f) << shift; if ((b & 0x80) == 0) return value; shift += 7; }
        throw new InvalidDataException("Invalid protobuf varint.");
    }
    private static void WriteFixed32(Stream output, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); output.Write(bytes); }
    private static void WriteFixed64(Stream output, long value) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); output.Write(bytes); }
    private static uint ReadUInt32(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 4); var v = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]); offset += 4; return v; }
    private static int ReadInt32(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 4); var v = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]); offset += 4; return v; }
    private static ulong ReadUInt64(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 8); var v = BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]); offset += 8; return v; }
    private static long ReadInt64(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 8); var v = BinaryPrimitives.ReadInt64LittleEndian(data[offset..]); offset += 8; return v; }
    private static byte[] ReadLengthDelimited(ReadOnlySpan<byte> data, ref int offset) { var length = checked((int)ReadVarint(data, ref offset)); Ensure(data, offset, length); var bytes = data.Slice(offset, length).ToArray(); offset += length; return bytes; }
    private static void Ensure(ReadOnlySpan<byte> data, int offset, int length) { if (length < 0 || offset > data.Length - length) throw new InvalidDataException("The protobuf message is truncated."); }
    private static void SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType) { case 0: _ = ReadVarint(data, ref offset); break; case 1: Ensure(data, offset, 8); offset += 8; break; case 2: _ = ReadLengthDelimited(data, ref offset); break; case 5: Ensure(data, offset, 4); offset += 4; break; default: throw new InvalidDataException($"Unsupported protobuf wire type {wireType}."); }
    }
    private static int ZigZagDecode32(ulong value) => unchecked((int)((value >> 1) ^ (ulong)-(long)(value & 1)));
    private static long ZigZagDecode64(ulong value) => unchecked((long)(value >> 1) ^ -((long)value & 1));
}

internal sealed record ProtoField(int Number, string Name, string Type, bool Repeated, string? OneofGroup = null,
    bool Optional = false, string? MapKeyType = null);
internal sealed record ProtoMessage(string Name, IReadOnlyList<ProtoField> Fields);
internal sealed record ProtoEnum(string Name, IReadOnlyDictionary<int, string> Values);
internal sealed record ServiceMethod(string Service, string Name, string Input, string Output, bool ClientStreaming, bool ServerStreaming);
