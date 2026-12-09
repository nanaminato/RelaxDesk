using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Clipboard;

[ComVisible(true), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDataObjectAsyncCapability
{
    void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool enabled);
    void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    void StartOperation(nint reserved);
    void InOperation([MarshalAs(UnmanagedType.Bool)] out bool active);
    void EndOperation(int result, nint reserved, uint effect);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class VirtualFileClipboard : IDataObject, IDataObjectAsyncCapability
{
    private const int InvalidFormat = unchecked((int)0x80040064);
    private const int InvalidIndex = unchecked((int)0x80040068);
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int AdvisoryUnsupported = unchecked((int)0x80040003);
    private const int ReadFailure = unchecked((int)0x8003001E);

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] internal static extern void OleUninitialize();
    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject? data);
    [DllImport("ole32.dll")]
    private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject data);
    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    private readonly ClipboardFilePull _pull;
    private readonly ClipboardFiles _selection;
    private readonly short _descriptor = Register("FileGroupDescriptorW");
    private readonly short _contents = Register("FileContents");
    private readonly short _effect = Register("Preferred DropEffect");
    private readonly object _manifestLock = new();
    private ClipboardFilePull.Item[]? _manifest;
    private int _asyncMode = 1, _operation;
    private int _valid = 1;

    internal VirtualFileClipboard(ClipboardFilePull pull, ClipboardFiles selection)
    {
        this._pull = pull;
        this._selection = selection.Own();
    }

    internal static void Initialize() => Marshal.ThrowExceptionForHR(OleInitialize(0));
    internal void Publish() => Marshal.ThrowExceptionForHR(OleSetClipboard(this));
    internal bool Current => OleIsCurrentClipboard(this) == 0;
    internal ClipboardFiles CopySelection() => _selection.Own();
    internal void Invalidate()
    {
        Volatile.Write(ref _valid, 0);
        if (Current) Marshal.ThrowExceptionForHR(OleSetClipboard(null));
    }

    private void Check()
    {
        if (Volatile.Read(ref _valid) == 0) throw new IOException("Clipboard selection was replaced");
        _pull.Check();
    }

    private static short Register(string format)
    {
        ushort id = RegisterClipboardFormat(format);
        if (id == 0) throw new IOException("Virtual clipboard format unavailable");
        return unchecked((short)id);
    }

    private FORMATETC Format(short id, TYMED medium, int index = -1)
        => new() { cfFormat = id, tymed = medium, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index };

    public int QueryGetData(ref FORMATETC format)
    {
        if (Volatile.Read(ref _valid) == 0 || format.dwAspect != DVASPECT.DVASPECT_CONTENT)
            return InvalidFormat;
        if (format.cfFormat == _contents && (format.tymed & TYMED.TYMED_ISTREAM) != 0)
            return format.lindex >= -1 ? 0 : InvalidIndex;
        if ((format.cfFormat == _descriptor || format.cfFormat == _effect) &&
            (format.tymed & TYMED.TYMED_HGLOBAL) != 0 && format.lindex == -1) return 0;
        return InvalidFormat;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Marshal.ThrowExceptionForHR(QueryGetData(ref format));
        try
        {
            Check();
            if (format.cfFormat == _effect) { medium = GlobalData([1, 0, 0, 0]); return; }
            ClipboardFilePull.Item[] items;
            lock (_manifestLock) items = _manifest ??= _pull.Describe(_selection).GetAwaiter().GetResult();
            if (format.cfFormat == _descriptor) { medium = GlobalData(Descriptors(items)); return; }
            int index = format.lindex;
            if ((uint)index >= (uint)items.Length || items[index].Entry.Directory)
                throw new COMException("Invalid virtual file index", InvalidIndex);
            medium = new STGMEDIUM
            {
                tymed = TYMED.TYMED_ISTREAM,
                unionmember = Marshal.GetComInterfaceForObject(new ContentStream(_pull, items[index], Check), typeof(IStream))
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException)
        {
            throw new COMException("Clipboard file unavailable", ReadFailure);
        }
    }

    private static byte[] Descriptors(ClipboardFilePull.Item[] items)
    {
        const int descriptorSize = 592;
        byte[] bytes = new byte[4 + items.Length * descriptorSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, items.Length);
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index];
            var descriptor = bytes.AsSpan(4 + index * descriptorSize, descriptorSize);
            const uint attributes = 4, fileSize = 0x40, unicode = 0x80000000;
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, attributes | unicode | (item.Entry.Directory ? 0 : fileSize));
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[36..], item.Entry.Directory ? 0x10u : 0x80u);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[64..], (uint)(item.Entry.Length >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[68..], (uint)item.Entry.Length);
            Encoding.Unicode.GetBytes(item.Name, descriptor[72..]);
        }
        return bytes;
    }

    private static STGMEDIUM GlobalData(byte[] bytes)
    {
        nint memory = GlobalAlloc(0x42, (nuint)bytes.Length);
        if (memory == 0) throw new OutOfMemoryException();
        nint pointer = GlobalLock(memory);
        if (pointer == 0) { GlobalFree(memory); throw new IOException("Clipboard allocation unavailable"); }
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
        finally { GlobalUnlock(memory); }
        return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new COMException("Write formats unavailable", NotImplemented);
        FORMATETC[] formats = [Format(_descriptor, TYMED.TYMED_HGLOBAL), Format(_contents, TYMED.TYMED_ISTREAM, 0), Format(_effect, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var result));
        return result;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException("Caller medium unsupported", NotImplemented);
    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output)
    {
        output = input;
        output.ptd = 0;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }
    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw new COMException("Clipboard is read-only", NotImplemented);
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
    {
        connection = 0;
        return AdvisoryUnsupported;
    }
    public void DUnadvise(int connection) => throw new COMException("Clipboard notifications unsupported", AdvisoryUnsupported);
    public int EnumDAdvise(out IEnumSTATDATA? result) { result = null; return AdvisoryUnsupported; }

    public void SetAsyncMode(bool enabled) => Volatile.Write(ref _asyncMode, enabled ? 1 : 0);
    public void GetAsyncMode(out bool enabled) => enabled = Volatile.Read(ref _asyncMode) != 0;
    public void StartOperation(nint reserved) => Interlocked.Increment(ref _operation);
    public void InOperation(out bool active) => active = Volatile.Read(ref _operation) > 0;
    public void EndOperation(int result, nint reserved, uint effect)
    {
        int current;
        do { current = Volatile.Read(ref _operation); }
        while (current > 0 && Interlocked.CompareExchange(ref _operation, current - 1, current) != current);
    }

    // COM consumers can inspect length, request a medium or seek without
    // triggering a download. The first non-empty read starts the spool.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class ContentStream(ClipboardFilePull pull, ClipboardFilePull.Item item, Action check) : IStream
    {
        private ClipboardReadSpool? _file;
        private long _position;

        public void Read(byte[] buffer, int count, nint read)
        {
            int length = (int)Math.Min(count, Math.Max(0, item.Entry.Length - _position));
            int actual = 0;
            if (length > 0 || (count > 0 && _file is not null))
            {
                try
                {
                    if (_file is null) check();
                    pull.Check();
                    _file ??= pull.Open(item);
                    actual = _file.Read(_position, buffer, length);
                    _position += actual;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException)
                {
                    throw new COMException("Clipboard file read failed", ReadFailure);
                }
            }
            if (read != 0) Marshal.WriteInt32(read, actual);
        }

        public void Seek(long displacement, int origin, nint result)
        {
            long offset = origin switch { 0 => 0, 1 => _position, 2 => item.Entry.Length, _ => -1 };
            if (offset < 0 || displacement < -offset || displacement > long.MaxValue - offset)
                throw new COMException("Invalid clipboard stream offset", unchecked((int)0x80030001));
            _position = offset + displacement;
            if (result != 0) Marshal.WriteInt64(result, _position);
        }

        public void CopyTo(IStream target, long count, nint read, nint written)
        {
            byte[] buffer = new byte[TransferLimits.ChunkBytes];
            long transferred = 0;
            nint size = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                while (transferred < count)
                {
                    Read(buffer, (int)Math.Min(count - transferred, buffer.Length), size);
                    int length = Marshal.ReadInt32(size);
                    if (length == 0) break;
                    target.Write(buffer, length, size);
                    if (Marshal.ReadInt32(size) != length) throw new COMException("Short clipboard stream write", unchecked((int)0x8003001D));
                    transferred += length;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(size);
                if (read != 0) Marshal.WriteInt64(read, transferred);
                if (written != 0) Marshal.WriteInt64(written, transferred);
            }
        }

        public void Stat(out STATSTG stat, int flags)
            => stat = new STATSTG { type = 2, cbSize = item.Entry.Length, pwcsName = (flags & 1) != 0 ? null! : item.Name };
        public void Clone(out IStream stream) => throw new COMException("Stream cloning unsupported", NotImplemented);
        public void Write(byte[] buffer, int count, nint written) => throw new COMException("Stream is read-only", NotImplemented);
        public void SetSize(long size) => throw new COMException("Stream is read-only", NotImplemented);
        public void Commit(int flags) { }
        public void Revert() => throw new COMException("Stream is read-only", NotImplemented);
        public void LockRegion(long offset, long count, int type) => throw new COMException("Stream locking unsupported", NotImplemented);
        public void UnlockRegion(long offset, long count, int type) => throw new COMException("Stream locking unsupported", NotImplemented);
    }
}
