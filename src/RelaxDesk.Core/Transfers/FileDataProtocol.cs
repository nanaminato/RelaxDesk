using System.Buffers.Binary;
using System.Text.Json;
using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Core.Transfers;

public sealed record TransferEntry(string Path, bool Directory, long Length);
public sealed record TransferMessage(string Kind, string Id, long Sequence = 0, string? Path = null, long Offset = 0,
    long Length = 0, byte[]? Data = null, string? Hash = null, bool Overwrite = false, TransferEntry[]? Entries = null, string? Error = null,
    bool Resumable = false, string? ResumeToken = null, bool Completed = false,ClipboardFiles? Clipboard=null)
{
    public override string ToString() => $"TransferMessage kind={Kind} id={Id} sequence={Sequence} (payload/path redacted)";
}

public static class FileDataProtocol
{
    // File wire v2. Control messages remain JSON. A binary chunk is tagged,
    // then carries the original 32 ASCII id bytes, sequence, offset and data.
    public const byte ChunkTag = 2;
    public const int ChunkHeaderBytes = 49;
    public const int EnvelopeLimit = 256 * 1024;
    public static void Validate(TransferMessage message)
    {
        if (message.Error is not null && message.Error is not ("exists" or "cancelled" or "invalid-data" or "access-denied" or "file-io" or "disk-full" or "busy" or "path-denied" or "resume-unavailable" or "source-changed" or "clipboard-changed")) throw new InvalidDataException("Unknown file error code");
        if(message.Clipboard is not null&&(message.Kind!="clipboard-set"||!ClipboardFiles.Valid(message.Clipboard)))throw new InvalidDataException("Invalid file clipboard payload");
        if (!Guid.TryParseExact(message.Id, "N", out _) || message.Id.Length != 32 || message.Sequence <= 0 || message.Offset < 0 || message.Length is < 0 or > TransferLimits.MaximumFileBytes ||
            message.Data is { Length: > TransferLimits.ChunkBytes } || message.Entries is { Length: > TransferLimits.ListPage } ||
            message.Hash is not null && (message.Hash.Length != 64 || !message.Hash.All(char.IsAsciiHexDigit)) || message.Error is { Length: > 64 }) throw new InvalidDataException("Invalid file data envelope");
        if (message.Path is not null) _ = TransferPaths.Relative(message.Path, message.Kind == "list");
        if (message.ResumeToken is not null && (message.ResumeToken.Length != 64 || !message.ResumeToken.All(char.IsAsciiHexDigit) || message.Kind is not ("upload" or "download" or "ready" or "forget")) ||
            message.Resumable && message.Kind is not ("upload" or "download") || message.Completed && (message.Kind != "ready" || message.ResumeToken is null) ||
            message.ResumeToken is not null && message.Kind is "upload" or "download" && !message.Resumable ||
            message.Kind == "ready" && message.ResumeToken is not null && (message.Hash is null || message.Offset > message.Length)) throw new InvalidDataException("Invalid resume envelope");
        if (message.Data is not null && message.Kind != "chunk" || message.Entries is not null && message.Kind != "entries" || message.Hash is not null && !(message.Kind == "complete" || message.Kind is "ready" or "download" && message.ResumeToken is not null) || message.Error is not null && message.Kind != "result" || message.Overwrite && message.Kind != "upload") throw new InvalidDataException("Unexpected file data fields");
        if (message.Entries is { } entries)
            foreach (var entry in entries)
                if (entry is null || TransferPaths.Relative(entry.Path).Length == 0 || entry.Length is < 0 or > TransferLimits.MaximumFileBytes) throw new InvalidDataException("Invalid directory entry");
        bool valid = message.Kind switch
        {
            "clipboard-get"=>message==new TransferMessage(message.Kind,message.Id,message.Sequence),
            "clipboard-version"=>message.Offset<=uint.MaxValue&&message==new TransferMessage(message.Kind,message.Id,message.Sequence,Offset:message.Offset),
            "clipboard-set"=>message.Clipboard is not null&&message.Offset<=uint.MaxValue&&message==new TransferMessage(message.Kind,message.Id,message.Sequence,Offset:message.Offset,Clipboard:message.Clipboard),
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
            byte[] prefix = new byte[4 + ChunkHeaderBytes];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, ChunkHeaderBytes + data.Length);
            prefix[4] = ChunkTag;
            System.Text.Encoding.ASCII.GetBytes(message.Id, prefix.AsSpan(5, 32));
            BinaryPrimitives.WriteInt64LittleEndian(prefix.AsSpan(37), message.Sequence);
            BinaryPrimitives.WriteInt64LittleEndian(prefix.AsSpan(45), message.Offset);
            await stream.WriteAsync(prefix, ct);
            await stream.WriteAsync(data, ct);
            return;
        }
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > EnvelopeLimit) throw new InvalidDataException("File data envelope too large");
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct); await stream.WriteAsync(payload, ct);
    }
    public static async Task<TransferMessage> Read(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4]; await stream.ReadExactlyAsync(header, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 2 or > EnvelopeLimit) throw new InvalidDataException("Invalid file data envelope size");
        byte[] payload = new byte[Math.Min(size, ChunkHeaderBytes)];
        await stream.ReadExactlyAsync(payload, ct);
        if (payload[0] == ChunkTag)
        {
            if (size <= ChunkHeaderBytes || size > ChunkHeaderBytes + TransferLimits.ChunkBytes)
                throw new InvalidDataException("Invalid binary chunk size");
            string id = System.Text.Encoding.ASCII.GetString(payload, 1, 32);
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(33));
            long offset = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(41));
            var chunk = new TransferMessage("chunk", id, sequence, Offset: offset, Data: new byte[size - ChunkHeaderBytes]);
            Validate(chunk);
            await stream.ReadExactlyAsync(chunk.Data!, ct);
            return chunk;
        }
        if (payload.Length < size)
        {
            Array.Resize(ref payload, size);
            await stream.ReadExactlyAsync(payload.AsMemory(ChunkHeaderBytes), ct);
        }
        var message = JsonSerializer.Deserialize<TransferMessage>(payload) ?? throw new InvalidDataException("Missing file operation");
        if (message.Kind == "chunk") throw new InvalidDataException("Binary chunk required");
        Validate(message); return message;
    }
}
