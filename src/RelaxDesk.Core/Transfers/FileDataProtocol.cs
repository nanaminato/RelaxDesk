using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transfers;

public sealed record TransferEntry(string Path, bool Directory, long Length);

public sealed record TransferMessage(string Kind, string Id, long Sequence = 0, string? Path = null, long Offset = 0,
    long Length = 0, byte[]? Data = null, string? Hash = null, bool Overwrite = false, TransferEntry[]? Entries = null, string? Error = null,
    bool Resumable = false, string? ResumeToken = null, bool Completed = false, ClipboardFiles? Clipboard = null)
{
    public override string ToString() => $"TransferMessage kind={Kind} id={Id} sequence={Sequence} (payload/path redacted)";
}

[JsonSerializable(typeof(TransferMessage))]
internal sealed partial class TransferMessageJsonContext : JsonSerializerContext;

public static class FileDataProtocol
{
    // File wire v2. Control messages remain JSON. A binary chunk is tagged,
    // then carries the original 32 ASCII id bytes, sequence, offset and data.
    public const string BrowseCapability = "transfer-browse-v1";
    public const string DownloadCapability = "clipboard-download-v1";
    public const string DurableCapability = "durable-upload-v1";
    public const byte ChunkTag = 2;
    public const int ChunkHeaderBytes = 49;
    public const int EnvelopeLimit = 384 * 1024;

    private static bool IsAsciiHex64(string value)
    {
        if (value.Length != 64) return false;
        for (int i = 0; i < value.Length; i++)
            if (!char.IsAsciiHexDigit(value[i])) return false;
        return true;
    }

    private static bool HasOnlyClipboardFields(TransferMessage m, bool allowOffset, bool allowClipboard) =>
        m.Path is null && (allowOffset || m.Offset == 0) && m.Length == 0 && m.Data is null && m.Hash is null
        && !m.Overwrite && m.Entries is null && m.Error is null && !m.Resumable && m.ResumeToken is null
        && !m.Completed && (allowClipboard ? m.Clipboard is not null : m.Clipboard is null);

    public static void Validate(TransferMessage message)
    {
        if (message.Error is not null && message.Error is not ("exists" or "cancelled" or "invalid-data" or "access-denied" or "file-io" or "disk-full" or "busy" or "path-denied" or "resume-unavailable" or "source-changed" or "clipboard-changed"))
            throw new InvalidDataException("Unknown file error code");
        if (message.Clipboard is not null && (message.Kind != "clipboard-set" || !ClipboardFiles.Valid(message.Clipboard)))
            throw new InvalidDataException("Invalid file clipboard payload");
        if (!Guid.TryParseExact(message.Id, "N", out _) || message.Id.Length != 32 || message.Sequence <= 0 || message.Offset < 0 || message.Length is < 0 or > TransferLimits.MaximumFileBytes ||
            message.Data is { Length: > TransferLimits.ChunkBytes } || message.Entries is { Length: > TransferLimits.ListPage } ||
            message.Hash is not null && !IsAsciiHex64(message.Hash) || message.Error is { Length: > 64 })
            throw new InvalidDataException("Invalid file data envelope");
        if (message.Path is not null) _ = TransferPaths.Relative(message.Path, message.Kind is "list" or "browse-list");
        if (message.ResumeToken is not null && (!IsAsciiHex64(message.ResumeToken) || message.Kind is not ("upload" or "download" or "ready" or "forget" or "upload-open" or "upload-status" or "upload-cancel" or "browse-pin" or "download-pin" or "download-page" or "download-open" or "download-release")) ||
            message.Resumable && message.Kind is not ("upload" or "download") || message.Completed && (message.Kind != "ready" || message.ResumeToken is null) ||
            message.ResumeToken is not null && message.Kind is "upload" or "download" && !message.Resumable ||
            message.Kind == "ready" && message.ResumeToken is not null && (message.Hash is null || message.Offset > message.Length))
            throw new InvalidDataException("Invalid resume envelope");
        if (message.Data is not null && message.Kind != "chunk" || message.Entries is not null && message.Kind != "entries" || message.Hash is not null && !(message.Kind is "complete" or "upload-open" or "download-open" || message.Kind is "ready" or "download" && message.ResumeToken is not null) || message.Error is not null && message.Kind != "result" || message.Overwrite && message.Kind != "upload")
            throw new InvalidDataException("Unexpected file data fields");
        if (message.Entries is { } entries)
            foreach (var entry in entries)
                if (entry is null || TransferPaths.Relative(entry.Path).Length == 0 || entry.Length is < 0 or > TransferLimits.MaximumFileBytes)
                    throw new InvalidDataException("Invalid directory entry");
        bool valid = message.Kind switch
        {
            "clipboard-get" => HasOnlyClipboardFields(message, allowOffset: false, allowClipboard: false),
            "clipboard-version" => message.Offset <= uint.MaxValue && HasOnlyClipboardFields(message, allowOffset: true, allowClipboard: false),
            "clipboard-set" => message.Offset <= uint.MaxValue && HasOnlyClipboardFields(message, allowOffset: true, allowClipboard: true),
            "browse-list" => message.Path != null && TransferPaths.Relative(message.Path, true) == message.Path &&
                message.Length == 0 && message.Offset <= TransferPaths.MaximumEntries,
            "browse-pin" => message.Path != null && TransferPaths.Relative(message.Path) == message.Path &&
                message.Length == 0 && message.Offset == 0 && message.ResumeToken != null,
            "download-pin" or "download-open" or "download-page" or "download-release" =>
                message.ResumeToken != null && message.Length == 0 && !message.Completed && !message.Overwrite &&
                (message.Kind switch
                {
                    "download-pin" => message.Path != null && message.Offset == 0,
                    "download-open" => message.Path != null && message.Hash != null && message.Offset <= TransferLimits.MaximumFileBytes,
                    "download-page" => message.Path == null && message.Offset is > 0 and <= TransferPaths.MaximumEntries,
                    _ => message.Path == null && message.Offset == 0
                }),
            "upload-open" => message.Path is not null && !message.Path.Contains('/') && !message.Path.Contains('\\') &&
                message.Hash is not null && message.ResumeToken is not null && message.Offset == 0,
            "upload-status" or "upload-cancel" => message.ResumeToken is not null && message.Path is null &&
                message.Offset == 0 && message.Length == 0,
            "suspend" => message.Path is null && message.Offset == 0 && message.Length == 0,
            "upload" => message.Path is not null && message.Data is null && message.Hash is null && message.Offset == 0,
            "download" => message.Path is not null && message.Data is null && (message.ResumeToken is null ? message.Hash is null && message.Offset == 0 : message.Hash is not null),
            "mkdir" => message.Path is not null && message.Data is null,
            "list" => message.Path is not null && message.Data is null && message.Offset <= TransferPaths.MaximumEntries,
            "chunk" => message.Data is { Length: > 0 } && message.Path is null && message.Hash is null && message.Length == 0,
            "complete" => message.Hash is not null && message.Data is null && message.Path is null,
            "committed" => message.Data is null && message.Path is null && message.Offset == 0 && message.Length == 0,
            "forget" => message.ResumeToken is not null && message.Data is null && message.Path is null && message.Offset == 0 && message.Length == 0,
            "ready" or "progress" or "result" or "cancel" or "ping" or "pong" => message.Data is null && message.Path is null,
            "entries" => message.Entries is not null && message.Data is null && message.Path is null,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Invalid file data operation");
    }

    public static async Task Write(Stream stream, TransferMessage message, CancellationToken ct)
    {
        Validate(message);
        if (message.Kind == "chunk")
        {
            var data = message.Data!;
            int total = 4 + ChunkHeaderBytes + data.Length;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, ChunkHeaderBytes + data.Length);
                buffer[4] = ChunkTag;
                Encoding.ASCII.GetBytes(message.Id, buffer.AsSpan(5, 32));
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(37), message.Sequence);
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(45), message.Offset);
                data.CopyTo(buffer, 4 + ChunkHeaderBytes);
                await stream.WriteAsync(buffer.AsMemory(0, total), ct);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return;
        }
        using var framed = new PooledFramedBufferWriter();
        using (var writer = new Utf8JsonWriter(framed))
            JsonSerializer.Serialize(writer, message, TransferMessageJsonContext.Default.TransferMessage);
        if (framed.BodyLength > EnvelopeLimit) throw new InvalidDataException("File data envelope too large");
        await stream.WriteAsync(framed.WrittenFramedMemory(), ct);
    }

    public static async Task<TransferMessage> Read(Stream stream, CancellationToken ct)
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(Math.Max(4, ChunkHeaderBytes));
        int size;
        int initialRead;
        try
        {
            await stream.ReadExactlyAsync(prefix.AsMemory(0, 4), ct);
            size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (size is < 2 or > EnvelopeLimit) throw new InvalidDataException("Invalid file data envelope size");
            initialRead = Math.Min(size, ChunkHeaderBytes);
            await stream.ReadExactlyAsync(prefix.AsMemory(0, initialRead), ct);
            if (prefix[0] == ChunkTag)
            {
                if (size <= ChunkHeaderBytes || size > ChunkHeaderBytes + TransferLimits.ChunkBytes)
                    throw new InvalidDataException("Invalid binary chunk size");
                string id = Encoding.ASCII.GetString(prefix, 1, 32);
                long sequence = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(33));
                long offset = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(41));
                var chunk = new TransferMessage("chunk", id, sequence, Offset: offset, Data: new byte[size - ChunkHeaderBytes]);
                Validate(chunk);
                await stream.ReadExactlyAsync(chunk.Data!, ct);
                return chunk;
            }
            if (initialRead == size)
            {
                var small = JsonSerializer.Deserialize(prefix.AsSpan(0, size), TransferMessageJsonContext.Default.TransferMessage)
                    ?? throw new InvalidDataException("Missing file operation");
                if (small.Kind == "chunk") throw new InvalidDataException("Binary chunk required");
                Validate(small);
                return small;
            }
            byte[] payload = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                prefix.AsSpan(0, initialRead).CopyTo(payload);
                await stream.ReadExactlyAsync(payload.AsMemory(initialRead, size - initialRead), ct);
                var message = JsonSerializer.Deserialize(payload.AsSpan(0, size), TransferMessageJsonContext.Default.TransferMessage)
                    ?? throw new InvalidDataException("Missing file operation");
                if (message.Kind == "chunk") throw new InvalidDataException("Binary chunk required");
                Validate(message);
                return message;
            }
            finally { ArrayPool<byte>.Shared.Return(payload); }
        }
        finally { ArrayPool<byte>.Shared.Return(prefix); }
    }
}
