using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace RelaxPack.Core;

public static class Bundle
{
    private static ReadOnlySpan<byte> Magic => "RelaxPack-v1!!!!"u8;
    private const int FooterSize = 56;
    public const int SolidFormat = 2;
    public const int DeduplicatedSolidFormat = 3;
    public const string ManifestName = "manifest.json";
    public const ushort InstallerIconResourceId = 1;

    public static void Append(FileStream output, Stream zip)
    {
        // Leave the footer immediately before the certificate table when SignTool appends it.
        int padding = (int)((8 - (output.Position + zip.Length + FooterSize) % 8) % 8);
        output.Write(new byte[padding]);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long start = output.Position;
        int read;
        while ((read = zip.Read(buffer)) != 0)
        {
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }

        Span<byte> footer = stackalloc byte[FooterSize];
        BinaryPrimitives.WriteInt64LittleEndian(footer, output.Position - start);
        hash.GetHashAndReset().CopyTo(footer[8..]);
        Magic.CopyTo(footer[40..]);
        output.Write(footer);
    }

    public static ZipArchive Open(FileStream input) => Open(input, GetPayloadEnd(input), out _);

    // Both views share the input handle. Use them sequentially and keep the handle open.
    public static ZipArchive Open(FileStream input, out Stream uninstallerImage)
    {
        long end = GetPayloadEnd(input);
        var archive = Open(input, end, out long payloadOffset);
        // Signed packages must retain the complete image to preserve Authenticode.
        uninstallerImage = new PayloadStream(input, 0, end == input.Length ? payloadOffset : input.Length);
        return archive;
    }

    private static ZipArchive Open(FileStream input, long end, out long payloadOffset)
    {
        Span<byte> footer = stackalloc byte[FooterSize];
        if (end <= FooterSize)
            throw new InvalidDataException("Package footer is missing.");
        input.Position = end - FooterSize;
        input.ReadExactly(footer);
        long length = BinaryPrimitives.ReadInt64LittleEndian(footer);
        if (!footer[40..].SequenceEqual(Magic) || length <= 0 || length > end - FooterSize)
            throw new InvalidDataException("Package footer is invalid.");
        payloadOffset = end - FooterSize - length;
        using var view = new PayloadStream(input, payloadOffset, length);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(view), footer[8..40]))
            throw new InvalidDataException("Package checksum mismatch.");
        return new ZipArchive(new PayloadStream(input, payloadOffset, length));
    }

    public static void CopyUnsignedEngine(FileStream setup, Stream destination)
    {
        long end = GetPayloadEnd(setup);
        if (end != setup.Length)
            throw new InvalidDataException("Extracting an engine prefix would invalidate the Setup signature.");
        using var archive = Open(setup, end, out long payloadOffset);
        ReadManifest(archive);
        using var engine = new PayloadStream(setup, 0, payloadOffset);
        engine.CopyTo(destination);
    }

    public static long GetPayloadEnd(FileStream input) => GetPayloadEnd(input, out _);

    public static long GetPayloadEnd(FileStream input, out Machine machine)
    {
        input.Position = 0;
        using var reader = new PEReader(input, PEStreamOptions.LeaveOpen);
        DirectoryEntry certificate;
        try
        {
            var header = reader.PEHeaders.PEHeader ?? throw new BadImageFormatException();
            certificate = header.CertificateTableDirectory;
            machine = reader.PEHeaders.CoffHeader.Machine;
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("Invalid Windows PE header.", error);
        }
        if (certificate.RelativeVirtualAddress == 0 && certificate.Size == 0)
            return input.Length;
        long offset = (uint)certificate.RelativeVirtualAddress;
        long size = (uint)certificate.Size;
        if (offset <= FooterSize || (offset & 7) != 0 || size < 8 || offset + size != input.Length)
            throw new InvalidDataException("The PE certificate table has an invalid location or size.");
        return offset;
    }

    public static Manifest ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("Package manifest is missing.");
        if (entry.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Package manifest exceeds the supported size.");
        using var stream = entry.Open();
        var manifest = JsonSerializer.Deserialize(stream, PackJson.Default.Manifest)
            ?? throw new InvalidDataException("Package manifest is empty.");
        if (manifest.Format is not (1 or SolidFormat or DeduplicatedSolidFormat) || manifest.Product is null || !Paths.IsProductId(manifest.Product.Id)
            || !Paths.IsVersion(manifest.Product.Version) || manifest.Files is null || manifest.Files.Length == 0
            || (manifest.Format == 1 && zip.Entries.Count != manifest.Files.Length + 1))
            throw new InvalidDataException("Invalid package manifest.");
        LicenseText.Validate(manifest.Licenses);
        InstallerBranding.Validate(manifest.Branding);
        InstallerCatalog.Validate(manifest.InstallerCatalogs);
        var components = Project.ValidateComponents(manifest.Components);
        InstallDriver.Validate(manifest.Drivers, manifest.Scope, components);
        InstallDriver.ValidateManifestMode(manifest);
        RuntimeRequirement.Validate(manifest.RuntimeRequirements, components);
        Project.ValidateComponentTranslations(manifest.ComponentTranslations, components);
        InstallDirectory.ValidateScope(manifest.Scope, manifest.InstallDirectory, manifest.Product.Id,
            manifest.Shortcuts is { Length: > 0 } || manifest.Registry is { Length: > 0 }
            || manifest.EnvironmentVariables is { Length: > 0 } || manifest.Actions is { Length: > 0 });
        Shortcut.Validate(manifest.Shortcuts, components);
        Project.ValidateInstalledAppIcon(manifest.InstalledAppIcon, manifest.RegisterInstalledApp);
        Project.ValidateLaunchAfterInstall(manifest.LaunchAfterInstall, manifest.Scope);
        RegistryString.Validate(manifest.Registry);
        UserEnvironmentVariable.Validate(manifest.EnvironmentVariables);
        InstallAction.Validate(manifest.Actions);
        InstallService.Validate(manifest.Services, manifest.Product.Id, manifest.Scope);
        if (manifest.SelectedComponents is not null || manifest.OwnedShortcuts is not null || manifest.OwnedRegistry is not null
            || manifest.DriverDeviceInstances is not null)
            throw new InvalidDataException("Packages cannot specify installed ownership state.");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null)
                throw new InvalidDataException("Missing file record.");
            Paths.ValidatePayloadPath(file.Path);
            if ((file.Component is not null && !components.Contains(file.Component))
                || !paths.Add(file.Path) || file.Bytes < 0 || file.Sha256 is not { Length: 64 }
                || !file.Sha256.All(Uri.IsHexDigit)
                || (manifest.Format == 1 && zip.GetEntry("files/" + file.Path)?.Length != file.Bytes))
                throw new InvalidDataException($"Invalid file record: {file.Path}");
        }
        if (manifest.Format is SolidFormat or DeduplicatedSolidFormat)
        {
            var groups = manifest.Files.Select(file => SolidEntryName(file.Component)).Distinct(StringComparer.Ordinal).ToArray();
            if (zip.Entries.Count != groups.Length + 1 || groups.Any(name => zip.GetEntry(name) is not { Length: > 0 }))
                throw new InvalidDataException("Invalid solid payload groups.");
        }
        if (!manifest.Files.Any(file => file.Component is null))
            throw new InvalidDataException("Package has no base installation files.");
        if (manifest.InstalledAppIcon is { } icon && !manifest.Files.Any(file => file.Component is null && file.Path == icon))
            throw new InvalidDataException("Installed Apps icon must be in the required base files.");
        if (manifest.LaunchAfterInstall is { } launch && !manifest.Files.Any(file => file.Component is null && file.Path == launch))
            throw new InvalidDataException("Launch target must be in the required base files.");
        foreach (var shortcut in manifest.Shortcuts ?? [])
            if (!paths.Contains(shortcut.Target))
                throw new InvalidDataException($"Shortcut target is missing from the package: {shortcut.Target}");
        foreach (var action in manifest.Actions ?? [])
            if (!manifest.Files.Any(file => file.Component is null && file.Path.Equals(action.Executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Action executable must be in the required base files: {action.Executable}");
        foreach (var service in manifest.Services ?? [])
            if (!manifest.Files.Any(file => file.Component is null && file.Path.Equals(service.Executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Service executable must be in the required base files: {service.Executable}");
        if (manifest.Drivers is { Length: > 0 } drivers)
        {
            var payloadByPath = manifest.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < drivers.Length; index++)
                foreach (var (path, field) in drivers[index].PayloadPaths(index))
                    if (!payloadByPath.TryGetValue(path, out var file)
                        || !string.Equals(file.Component, drivers[index].Component, StringComparison.OrdinalIgnoreCase))
                        throw ProjectValidation.Error(field, $"Driver file must be mapped to the same component as its declaration: {path}.");
        }
        foreach (string path in paths)
            for (int index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
                if (paths.Contains(path[..index]))
                    throw new InvalidDataException($"A package path is both a file and directory: {path[..index]}");
        return manifest;
    }

    public static string SolidEntryName(string? component) =>
        component is null ? "solid/base.br" : "solid/components/" + component.ToLowerInvariant() + ".br";

    public static (long Bytes, string Sha256) ContentKey(PayloadFile file) =>
        (file.Bytes, file.Sha256.ToLowerInvariant());

    // Supply complete groups in manifest order. The callback consumes exactly file.Bytes bytes.
    public static void ReadFiles(ZipArchive zip, int format, PayloadFile[] files, Action<PayloadFile, Stream> read,
        Action<PayloadFile, PayloadFile> reuse)
    {
        if (format is SolidFormat or DeduplicatedSolidFormat)
        {
            foreach (var group in files.GroupBy(file => SolidEntryName(file.Component), StringComparer.Ordinal))
            {
                using var input = new BrotliStream(zip.GetEntry(group.Key)!.Open(), CompressionMode.Decompress);
                var owners = format == DeduplicatedSolidFormat ? new Dictionary<(long, string), PayloadFile>() : null;
                foreach (var file in group)
                {
                    if (owners is not null)
                    {
                        var key = ContentKey(file);
                        if (owners.TryGetValue(key, out var owner))
                        {
                            reuse(file, owner);
                            continue;
                        }
                        owners.Add(key, file);
                    }
                    read(file, input);
                }
                VerifyEnd(input);
            }
            return;
        }

        foreach (var file in files)
        {
            using var input = zip.GetEntry("files/" + file.Path)!.Open();
            read(file, input);
            VerifyEnd(input);
        }
    }

    private static void VerifyEnd(Stream input)
    {
        Span<byte> extra = stackalloc byte[1];
        if (ReadPayload(input, extra) != 0)
            throw new InvalidDataException("Package entry was longer than its manifest.");
    }

    public static int ReadPayload(Stream input, Span<byte> buffer)
    {
        try { return input.Read(buffer); }
        catch (InvalidOperationException error) when (input is BrotliStream)
        {
            throw new InvalidDataException("Invalid Brotli payload.", error);
        }
    }

    private sealed class PayloadStream(FileStream file, long offset, long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

        public override int Read(Span<byte> buffer)
        {
            file.Position = offset + position;
            int read = file.Read(buffer[..(int)Math.Min(buffer.Length, length - position)]);
            position += read;
            return read;
        }

        public override long Seek(long value, SeekOrigin origin)
        {
            long target = checked(value + (origin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => position,
                SeekOrigin.End => length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            }));
            if (target < 0 || target > length)
                throw new IOException("Seek outside package.");
            return position = target;
        }

        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int index, int count) => throw new NotSupportedException();
    }
}
