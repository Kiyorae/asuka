using System.Text;

namespace Asuka.Protocols;

// Feishu's proto2 Frame has four required varints, repeated Header messages (field 5)
// and an optional bytes payload (field 8). Only control frames and SDK ACKs come in.
internal static class FeishuFrame
{
    internal const int MaxInboundBytes = 64 * 1024;
    internal const int MaxOutboundBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(ulong sequence, string type, ReadOnlySpan<byte> payload, string? eventId = null)
    {
        if (payload.Length > MaxOutboundBytes || eventId is { Length: > 256 })
            throw new InvalidDataException("Feishu event exceeds the gateway frame limit.");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        writer.Write((byte)8);
        writer.Write7BitEncodedInt64(unchecked((long)sequence));
        writer.Write((byte)16);
        writer.Write((byte)0); // log_id
        writer.Write((byte)24);
        writer.Write((byte)1); // service_id from the bootstrap URL
        writer.Write((byte)32);
        writer.Write((byte)(eventId is null ? 0 : 1)); // control or data
        WriteHeader(writer, "type", type);
        if (eventId is not null)
        {
            WriteHeader(writer, "message_id", eventId);
            WriteHeader(writer, "sum", "1");
            WriteHeader(writer, "seq", "0");
            WriteHeader(writer, "trace_id", eventId);
        }
        writer.Write((byte)66);
        writer.Write7BitEncodedInt(payload.Length);
        writer.Write(payload);
        if (buffer.Length > MaxOutboundBytes) throw new InvalidDataException("Feishu event exceeds the gateway frame limit.");
        return buffer.ToArray();
    }

    private static void WriteHeader(BinaryWriter writer, string key, string value)
    {
        using var buffer = new MemoryStream();
        using var header = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        header.Write((byte)10);
        header.Write(key); // BinaryWriter prefixes UTF-8 strings with a varint byte count.
        header.Write((byte)18);
        header.Write(value);
        writer.Write((byte)42);
        writer.Write7BitEncodedInt((int)buffer.Length);
        writer.Write(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    internal static (ulong Sequence, ulong Method, string? Type) Decode(ReadOnlySpan<byte> bytes)
    {
        var reader = new WireReader(bytes);
        ulong sequence = 0, method = 0, service = 0;
        var required = 0;
        var headers = 0;
        string? type = null;
        while (reader.HasData)
        {
            var tag = reader.Tag();
            switch (tag)
            {
                case 8: sequence = reader.Varint(); required |= 1; break;
                case 16: _ = reader.Varint(); required |= 2; break;
                case 24: service = reader.Varint(); required |= 4; break;
                case 32: method = reader.Varint(); required |= 8; break;
                case 42:
                    if (++headers > 64) throw Malformed();
                    var (key, value) = ReadHeader(reader.Bytes());
                    if (key == "type") type = value;
                    break;
                default: reader.Skip(tag); break;
            }
        }
        if (required != 15 || service != 1) throw Malformed();
        return (sequence, method, type);
    }

    private static (string Key, string Value) ReadHeader(ReadOnlySpan<byte> bytes)
    {
        var reader = new WireReader(bytes);
        string? key = null, value = null;
        while (reader.HasData)
        {
            var tag = reader.Tag();
            switch (tag)
            {
                case 10: key = Utf8.GetString(reader.Bytes()); break;
                case 18: value = Utf8.GetString(reader.Bytes()); break;
                default: reader.Skip(tag); break;
            }
        }
        return (key ?? throw Malformed(), value ?? throw Malformed());
    }

    private ref struct WireReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _rest = data;
        internal readonly bool HasData => !_rest.IsEmpty;

        internal ulong Varint()
        {
            ulong result = 0;
            for (var shift = 0; shift <= 63; shift += 7)
            {
                if (_rest.IsEmpty) throw Malformed();
                var b = _rest[0];
                _rest = _rest[1..];
                if (shift == 63 && b > 1) throw Malformed();
                result |= (ulong)(b & 127) << shift;
                if (b < 128) return result;
            }
            throw Malformed();
        }

        internal uint Tag()
        {
            var tag = Varint();
            return tag is >= 8 and <= uint.MaxValue ? (uint)tag : throw Malformed();
        }

        internal ReadOnlySpan<byte> Bytes() => Take(Varint());

        private ReadOnlySpan<byte> Take(ulong length)
        {
            if (length > (uint)_rest.Length) throw Malformed();
            var bytes = _rest[..(int)length];
            _rest = _rest[(int)length..];
            return bytes;
        }

        internal void Skip(uint tag)
        {
            switch (tag & 7)
            {
                case 0: _ = Varint(); break;
                case 1: _ = Take(8); break;
                case 2: _ = Bytes(); break;
                case 5: _ = Take(4); break;
                default: throw Malformed();
            }
        }
    }

    private static InvalidDataException Malformed() => new("Invalid Feishu protobuf frame.");
}
