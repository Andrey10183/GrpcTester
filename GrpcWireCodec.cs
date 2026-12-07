using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GrpcTester;

internal static class GrpcWireCodec
{
    public static byte[] Encode(JsonElement json, ProtoMessage message, IReadOnlyDictionary<string, ProtoMessage> messages)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Корень JSON-запроса должен быть объектом.");
        using var output = new MemoryStream();
        foreach (var field in message.Fields)
        {
            if (!TryProperty(json, field.Name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (field.Repeated)
            {
                if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Поле '{field.Name}' должно быть массивом.");
                foreach (var item in value.EnumerateArray()) WriteField(output, field, item, messages);
            }
            else WriteField(output, field, value, messages);
        }
        return output.ToArray();
    }

    public static object Decode(ReadOnlySpan<byte> data, ProtoMessage message, IReadOnlyDictionary<string, ProtoMessage> messages)
    {
        var result = new Dictionary<string, object?>();
        var repeated = new Dictionary<string, List<object?>>();
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var number = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (number == 0) throw new InvalidDataException("Некорректное protobuf поле (field number 0).");
            var field = message.Fields.FirstOrDefault(x => x.Number == number);
            if (field is null) { SkipField(data, ref offset, wireType); continue; }
            var value = ReadValue(data, ref offset, field.Type, wireType, messages);
            if (field.Repeated)
            {
                if (!repeated.TryGetValue(field.Name, out var list)) repeated[field.Name] = list = [];
                if (value is List<object?> packed) list.AddRange(packed); else list.Add(value);
            }
            else result[field.Name] = value;
        }
        foreach (var field in message.Fields.Where(x => x.Repeated)) result[field.Name] = repeated.GetValueOrDefault(field.Name) ?? [];
        return result;
    }

    private static void WriteField(Stream output, ProtoField field, JsonElement value, IReadOnlyDictionary<string, ProtoMessage> messages)
    {
        var type = Normalize(field.Type);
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
            case "fixed32": case "sfixed32": WriteFixed32(output, unchecked((int)value.GetUInt32())); break;
            case "fixed64": case "sfixed64": WriteFixed64(output, unchecked((long)value.GetUInt64())); break;
            default:
                if (!messages.TryGetValue(type, out var nested)) throw new InvalidDataException($"Неизвестный тип protobuf: {field.Type}");
                WriteLengthDelimited(output, Encode(value, nested, messages)); break;
        }
    }

    private static object? ReadValue(ReadOnlySpan<byte> data, ref int offset, string rawType, int wireType, IReadOnlyDictionary<string, ProtoMessage> messages)
    {
        var type = Normalize(rawType);
        if (wireType == 2 && IsPackable(type))
        {
            var packedData = ReadLengthDelimited(data, ref offset);
            var values = new List<object?>(); var packedOffset = 0;
            while (packedOffset < packedData.Length) values.Add(ReadScalar(packedData, ref packedOffset, type, WireType(type)));
            return values;
        }
        if (wireType != WireType(type)) throw new InvalidDataException($"Protobuf wire type не совпадает с типом '{rawType}'.");
        return ReadScalar(data, ref offset, type, wireType, messages);
    }

    private static object? ReadScalar(ReadOnlySpan<byte> data, ref int offset, string type, int wireType, IReadOnlyDictionary<string, ProtoMessage>? messages = null)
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
                return Decode(bytes, nested, messages);
        }
    }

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
        throw new InvalidDataException("Некорректное protobuf varint.");
    }
    private static void WriteFixed32(Stream output, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); output.Write(bytes); }
    private static void WriteFixed64(Stream output, long value) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); output.Write(bytes); }
    private static uint ReadUInt32(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 4); var v = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]); offset += 4; return v; }
    private static int ReadInt32(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 4); var v = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]); offset += 4; return v; }
    private static ulong ReadUInt64(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 8); var v = BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]); offset += 8; return v; }
    private static long ReadInt64(ReadOnlySpan<byte> data, ref int offset) { Ensure(data, offset, 8); var v = BinaryPrimitives.ReadInt64LittleEndian(data[offset..]); offset += 8; return v; }
    private static byte[] ReadLengthDelimited(ReadOnlySpan<byte> data, ref int offset) { var length = checked((int)ReadVarint(data, ref offset)); Ensure(data, offset, length); var bytes = data.Slice(offset, length).ToArray(); offset += length; return bytes; }
    private static void Ensure(ReadOnlySpan<byte> data, int offset, int length) { if (length < 0 || offset > data.Length - length) throw new InvalidDataException("Обрезано protobuf сообщение."); }
    private static void SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType) { case 0: _ = ReadVarint(data, ref offset); break; case 1: Ensure(data, offset, 8); offset += 8; break; case 2: _ = ReadLengthDelimited(data, ref offset); break; case 5: Ensure(data, offset, 4); offset += 4; break; default: throw new InvalidDataException($"Unsupported protobuf wire type {wireType}."); }
    }
    private static int ZigZagDecode32(ulong value) => unchecked((int)((value >> 1) ^ (ulong)-(long)(value & 1)));
    private static long ZigZagDecode64(ulong value) => unchecked((long)(value >> 1) ^ -((long)value & 1));
}

internal sealed record ProtoField(int Number, string Name, string Type, bool Repeated);
internal sealed record ProtoMessage(string Name, IReadOnlyList<ProtoField> Fields);
internal sealed record ServiceMethod(string Service, string Name, string Input, string Output, bool ClientStreaming, bool ServerStreaming);
