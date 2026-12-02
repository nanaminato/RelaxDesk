using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RelaxPack.Bootstrapper;

internal static unsafe partial class TextDialog
{
    private const ushort AcceptId = 1;
    private const ushort DeclineId = 2;
    private const ushort DocumentId = 100;
    private const ushort CaptionId = 101;

    public static bool ShowLicense(string title, string text, string heading, string accept, string decline) =>
        Show(title, text.ReplaceLineEndings("\r\n"), heading, accept, decline, null);

    public static string? ChooseDirectory(string title, string path, string heading, string accept, string decline)
    {
        var edited = new char[32768];
        return Show(title, path, heading, accept, decline, edited) ? new string(edited, 0, Array.IndexOf(edited, '\0')) : null;
    }

    private static bool Show(string title, string text, string heading, string accept, string decline, char[]? edited)
    {
        byte[] template = BuildTemplate(title, heading, accept, decline, editable: edited is not null);
        fixed (char* content = text)
        fixed (char* destination = edited)
        fixed (byte* layout = template)
        {
            var documentData = new DocumentData((nint)content, text.Length, (nint)destination, edited?.Length ?? 0);
            nint result = DialogBoxIndirectParam(GetModuleHandle(0), layout, 0, &HandleMessage, (nint)(&documentData));
            if (result == -1)
                throw new IOException("Could not open the installer dialog.", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (result == -2)
                throw new IOException("Could not read or display the complete installer dialog text.");
            return result == AcceptId;
        }
    }

    private readonly record struct DocumentData(nint Contents, int Length, nint Destination, int Capacity);

    private static byte[] BuildTemplate(string title, string heading, string accept, string decline, bool editable)
    {
        const uint dialogStyle = 0x80C80000; // WS_POPUP | WS_CAPTION | WS_SYSMENU
        const uint centerWithFont = 0x0840; // DS_CENTER | DS_SETFONT
        const uint control = 0x50000000; // WS_CHILD | WS_VISIBLE
        const uint tabStop = 0x00010000;
        const uint multilineReadOnlyEdit = 0x00200844; // WS_VSCROLL | ES_READONLY | ES_AUTOVSCROLL | ES_MULTILINE
        const uint autoHorizontalScroll = 0x80; // ES_AUTOHSCROLL
        const uint clientEdge = 0x00000200;
        const ushort staticClass = 0x0082;
        const ushort editClass = 0x0081;
        const ushort buttonClass = 0x0080;

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(dialogStyle | centerWithFont);
        writer.Write(0u);
        writer.Write((ushort)4);
        Bounds(0, 0, 330, editable ? (short)80 : (short)235);
        writer.Write((ushort)0); // No menu, use the standard dialog class.
        writer.Write((ushort)0);
        WriteText(title);
        writer.Write((ushort)9);
        WriteText("Segoe UI");

        Item(control | 0x80, 0, 10, 10, 310, 18, CaptionId, staticClass, heading); // SS_NOPREFIX
        Item(control | tabStop | (editable ? autoHorizontalScroll : multilineReadOnlyEdit),
            clientEdge, 10, 29, 310, editable ? (short)14 : (short)175, DocumentId, editClass, "");
        short buttonY = editable ? (short)55 : (short)213;
        Item(control | tabStop | (editable ? 1u : 0), 0, 150, buttonY, 80, 14, AcceptId, buttonClass, accept);
        Item(control | tabStop | (editable ? 0u : 1), 0, 240, buttonY, 80, 14, DeclineId, buttonClass, decline);
        return buffer.ToArray();

        void Bounds(short x, short y, short width, short height)
        {
            writer.Write(x);
            writer.Write(y);
            writer.Write(width);
            writer.Write(height);
        }

        void WriteText(string value)
        {
            foreach (char character in value)
                writer.Write((ushort)character);
            writer.Write((ushort)0);
        }

        void Item(uint style, uint extended, short x, short y, short width, short height, ushort id, ushort windowClass, string text)
        {
            while (buffer.Position % 4 != 0)
                writer.Write((byte)0);
            writer.Write(style);
            writer.Write(extended);
            Bounds(x, y, width, height);
            writer.Write(id);
            writer.Write(ushort.MaxValue);
            writer.Write(windowClass);
            WriteText(text);
            writer.Write((ushort)0); // No creation data.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint HandleMessage(nint window, uint message, nint wParam, nint lParam)
    {
        const uint initDialog = 0x0110;
        const uint command = 0x0111;
        const uint close = 0x0010;
        const uint setText = 0x000C;
        const uint getText = 0x000D;
        const uint getTextLength = 0x000E;
        const uint setTextLimit = 0x00C5;
        int dialogUser = 2 * sizeof(nint); // DWLP_USER
        if (message == initDialog)
        {
            var data = *(DocumentData*)lParam;
            SetWindowLongPtr(window, dialogUser, lParam);
            if (data.Capacity != 0)
                SendDlgItemMessage(window, DocumentId, setTextLimit, data.Capacity - 1, 0);
            if (SendDlgItemMessage(window, DocumentId, setText, 0, data.Contents) == 0
                || SendDlgItemMessage(window, DocumentId, getTextLength, 0, 0) != data.Length)
                EndDialog(window, -2);
            return 1;
        }
        if (message == close)
        {
            EndDialog(window, DeclineId);
            return 1;
        }
        if (message == command && (wParam == AcceptId || wParam == DeclineId))
        {
            if (wParam == AcceptId)
            {
                var data = *(DocumentData*)GetWindowLongPtr(window, dialogUser);
                if (data.Capacity != 0)
                {
                    nint length = SendDlgItemMessage(window, DocumentId, getTextLength, 0, 0);
                    if (length >= data.Capacity || SendDlgItemMessage(window, DocumentId, getText, data.Capacity, data.Destination) != length)
                        wParam = -2;
                }
            }
            EndDialog(window, wParam);
            return 1;
        }
        return 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandle(nint moduleName);

    [LibraryImport("user32.dll", EntryPoint = "DialogBoxIndirectParamW", SetLastError = true)]
    private static partial nint DialogBoxIndirectParam(nint module, byte* layout, nint owner,
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> handler, nint parameter);

    [LibraryImport("user32.dll", EntryPoint = "SendDlgItemMessageW")]
    private static partial nint SendDlgItemMessage(nint window, int controlId, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint window, int index, nint value);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint window, int index);

    [LibraryImport("user32.dll")]
    private static partial int EndDialog(nint window, nint result);
}
