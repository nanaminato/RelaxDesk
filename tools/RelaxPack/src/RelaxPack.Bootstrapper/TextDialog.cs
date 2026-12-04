using System.ComponentModel;
using System.Runtime.InteropServices;
using RelaxPack.Core;

namespace RelaxPack.Bootstrapper;

internal static unsafe partial class TextDialog
{
    private const ushort AcceptId = 1;
    private const ushort DeclineId = 2;
    private const ushort SkipId = 3;
    private const ushort DocumentId = 100;
    private const ushort CaptionId = 101;
    private const int ChoiceResultBase = 1000;

    public static bool ShowLicense(string title, string text, string heading, string accept, string decline) =>
        Show(title, text.ReplaceLineEndings("\r\n"), heading, accept, decline, null, fitText: false) == AcceptId;

    public static bool ConfirmOperation(string title, string details, string heading, string action, string cancel) =>
        Show(title, details.ReplaceLineEndings("\r\n"), heading, action, cancel, null, focusDecline: true) == AcceptId;

    public static string? ChooseMaintenance(string title, string details, string heading, string repair, string reinstall, string cancel) =>
        Show(title, details.ReplaceLineEndings("\r\n"), heading, repair, cancel, null, skip: reinstall, focusDecline: true) switch
        {
            AcceptId => "repair",
            SkipId => "install",
            _ => null
        };

    public static bool OfferLaunch(string title, string details, string heading, string launch, string close) =>
        Show(title, details.ReplaceLineEndings("\r\n"), heading, launch, close, null, focusDecline: true) == AcceptId;

    public static void Notify(string title, string heading, string details, string close) =>
        Show(title, details.ReplaceLineEndings("\r\n"), heading, null, close, null, focusDecline: true);

    public static bool ChooseComponent(string title, string details, string heading, string include, string skip,
        string cancel, bool selected) => Show(title, details.ReplaceLineEndings("\r\n"), heading, include, cancel,
            null, skip: skip, includeByDefault: selected) switch
    {
        AcceptId => true,
        SkipId => false,
        _ => throw new OperationCanceledException()
    };

    public static string? ChooseDirectory(string title, string path, string heading, string accept, string decline, string browse)
    {
        var edited = new char[32768];
        return Show(title, path, heading, accept, decline, edited, skip: browse) == AcceptId
            ? new string(edited, 0, Array.IndexOf(edited, '\0')) : null;
    }

    public static int ChooseLanguage(string title, string heading, string accept, string decline, string[] options, int selected)
    {
        var choices = GCHandle.Alloc(options);
        try
        {
            nint result = Show(title, "", heading, accept, decline, null, GCHandle.ToIntPtr(choices), selected);
            return result >= ChoiceResultBase ? (int)result - ChoiceResultBase : -1;
        }
        finally { choices.Free(); }
    }

    private static nint Show(string title, string text, string heading, string? accept, string decline, char[]? edited,
        nint choices = 0, int selected = 0, string? skip = null, bool includeByDefault = false, bool focusDecline = false,
        bool fitText = true)
    {
        bool shortText = fitText && text.Length <= 320 && text.Count(character => character == '\n') <= 7;
        byte[] template = BuildTemplate(title, heading, accept, decline, editable: edited is not null, choose: choices != 0,
            skip, includeByDefault, focusDecline, shortText);
        fixed (char* content = text)
        fixed (char* destination = edited)
        fixed (byte* layout = template)
        {
            nint module = GetModuleHandle(0);
            const uint imageIcon = 1;
            const int smallIconWidth = 49, smallIconHeight = 50, iconWidth = 11, iconHeight = 12;
            nint smallIcon = LoadImage(module, Bundle.InstallerIconResourceId, imageIcon,
                GetSystemMetrics(smallIconWidth), GetSystemMetrics(smallIconHeight), 0);
            nint largeIcon = LoadImage(module, Bundle.InstallerIconResourceId, imageIcon,
                GetSystemMetrics(iconWidth), GetSystemMetrics(iconHeight), 0);
            try
            {
                var documentData = new DocumentData((nint)content, text.Length, (nint)destination, edited?.Length ?? 0,
                    choices, selected, smallIcon, largeIcon, 0);
                nint result = DialogBoxIndirectParam(module, layout, 0, &HandleMessage, (nint)(&documentData));
                if (result == -1)
                    throw new IOException("Could not open the installer dialog.", new Win32Exception(Marshal.GetLastPInvokeError()));
                if (result == -2)
                    throw new IOException("Could not read or display the complete installer dialog text.");
                return result;
            }
            finally
            {
                if (smallIcon != 0)
                    DestroyIcon(smallIcon);
                if (largeIcon != 0)
                    DestroyIcon(largeIcon);
            }
        }
    }

    private record struct DocumentData(nint Contents, int Length, nint Destination, int Capacity, nint Choices,
        int Selected, nint SmallIcon, nint LargeIcon, nint HeadingFont);

    private static byte[] BuildTemplate(string title, string heading, string? accept, string decline, bool editable, bool choose,
        string? skip, bool includeByDefault, bool focusDecline, bool shortText)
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
        const ushort comboBoxClass = 0x0085;
        const uint dropDownList = 0x00200003; // WS_VSCROLL | CBS_DROPDOWNLIST

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(dialogStyle | centerWithFont);
        writer.Write(0u);
        writer.Write((ushort)(3 + (accept is null ? 0 : 1) + (skip is null ? 0 : 1)));
        bool singleInput = editable || choose;
        short height = singleInput ? (short)96 : shortText ? (short)150 : (short)238;
        Bounds(0, 0, 348, height);
        writer.Write((ushort)0); // No menu, use the standard dialog class.
        writer.Write((ushort)0);
        WriteText(title);
        writer.Write((ushort)9);
        WriteText("Segoe UI");

        short buttonY = (short)(height - 30);
        uint declineStyle = control | tabStop | (!singleInput && skip is null ? 1u : 0);
        // Windows initially focuses the first enabled tab stop in template order.
        if (focusDecline)
            Item(declineStyle, 0, 242, buttonY, 90, 19, DeclineId, buttonClass, decline);
        Item(control | 0x80, 0, 16, 13, 316, 23, CaptionId, staticClass, heading); // SS_NOPREFIX
        if (choose)
            Item(control | tabStop | dropDownList, 0, 16, 39, 316, 100, DocumentId, comboBoxClass, "");
        else
            Item(control | tabStop | (editable ? autoHorizontalScroll : multilineReadOnlyEdit),
                editable || !shortText ? clientEdge : 0, 16, 39, 316,
                editable ? (short)17 : (short)(buttonY - 48), DocumentId, editClass, "");
        if (accept is not null)
            Item(control | tabStop | (singleInput || includeByDefault ? 1u : 0), 0, skip is null ? (short)144 : (short)46,
                buttonY, 90, 19, AcceptId, buttonClass, accept);
        if (skip is not null)
            Item(control | tabStop | (editable || includeByDefault ? 0u : 1), 0, 144, buttonY, 90, 19, SkipId, buttonClass, skip);
        if (!focusDecline)
            Item(declineStyle, 0, 242, buttonY, 90, 19, DeclineId, buttonClass, decline);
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
        const uint ncDestroy = 0x0082;
        const uint setFont = 0x0030;
        const uint setText = 0x000C;
        const uint getText = 0x000D;
        const uint getTextLength = 0x000E;
        const uint setTextLimit = 0x00C5;
        const uint addChoice = 0x0143;
        const uint getChoice = 0x0147;
        const uint setChoice = 0x014E;
        const uint setIcon = 0x0080;
        int dialogUser = 2 * sizeof(nint); // DWLP_USER
        if (message == initDialog)
        {
            var data = *(DocumentData*)lParam;
            SetWindowLongPtr(window, dialogUser, lParam);
            uint dpi = GetDpiForWindow(window);
            int headingHeight = -(int)((15 * Math.Max(dpi, 96u) + 36) / 72);
            nint headingFont = CreateFont(headingHeight, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            if (headingFont != 0)
            {
                ((DocumentData*)lParam)->HeadingFont = headingFont;
                SendDlgItemMessage(window, CaptionId, setFont, headingFont, 1);
            }
            if (data.SmallIcon != 0)
                SendMessage(window, setIcon, 0, data.SmallIcon);
            if (data.LargeIcon != 0)
                SendMessage(window, setIcon, 1, data.LargeIcon);
            if (data.Choices != 0)
            {
                var options = (string[])GCHandle.FromIntPtr(data.Choices).Target!;
                foreach (string option in options)
                    fixed (char* label = option)
                        if (SendDlgItemMessage(window, DocumentId, addChoice, 0, (nint)label) < 0)
                        {
                            EndDialog(window, -2);
                            return 1;
                        }
                if (SendDlgItemMessage(window, DocumentId, setChoice, data.Selected, 0) < 0)
                    EndDialog(window, -2);
                return 1;
            }
            if (data.Capacity != 0)
                SendDlgItemMessage(window, DocumentId, setTextLimit, data.Capacity - 1, 0);
            if (SendDlgItemMessage(window, DocumentId, setText, 0, data.Contents) == 0
                || SendDlgItemMessage(window, DocumentId, getTextLength, 0, 0) != data.Length)
                EndDialog(window, -2);
            return 1;
        }
        if (message == ncDestroy)
        {
            var data = (DocumentData*)GetWindowLongPtr(window, dialogUser);
            if (data is not null && data->HeadingFont != 0)
                DeleteObject(data->HeadingFont);
            return 0;
        }
        if (message == close)
        {
            EndDialog(window, DeclineId);
            return 1;
        }
        if (message == command && (wParam == AcceptId || wParam == DeclineId || wParam == SkipId))
        {
            var data = *(DocumentData*)GetWindowLongPtr(window, dialogUser);
            if (wParam == SkipId && data.Capacity != 0)
            {
                if (FolderPicker.TrySelect(window, (char*)data.Destination, (uint)data.Capacity))
                {
                    string original = new((char*)data.Contents, 0, data.Length);
                    string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(original));
                    string candidate = Path.Join(new string((char*)data.Destination), leaf);
                    if (candidate.Length < data.Capacity)
                        fixed (char* path = candidate)
                            SendDlgItemMessage(window, DocumentId, setText, 0, (nint)path);
                }
                return 1;
            }
            if (wParam == AcceptId)
            {
                if (data.Choices != 0)
                {
                    nint index = SendDlgItemMessage(window, DocumentId, getChoice, 0, 0);
                    wParam = index >= 0 ? ChoiceResultBase + index : -2;
                }
                else if (data.Capacity != 0)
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

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW")]
    private static partial nint LoadImage(nint module, nint name, uint type, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFont(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charset, uint outputPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string face);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(nint handle);

    [LibraryImport("user32.dll")]
    private static partial int DestroyIcon(nint icon);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);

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
