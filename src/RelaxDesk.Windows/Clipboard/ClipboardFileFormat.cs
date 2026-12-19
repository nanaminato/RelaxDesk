using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Windows.Clipboard;

public sealed record LocalClipboardFiles(long Version,string[] Paths)
{
    public override string ToString()=>"LocalClipboardFiles (paths redacted)";
}
public static class ClipboardFileFormat
{
    public const int MaximumBytes=1024*1024;
    private static readonly UnicodeEncoding Unicode=new(false,false,true);

    private static string[] Validate(string[] paths,int maxEntries)
    {
        int bound=Math.Clamp(maxEntries,1,ClipboardFiles.MaximumEntries);
        if(paths.Length==0||paths.Length>bound)throw new InvalidDataException("Clipboard file count exceeds bound");
        foreach(string path in paths)
        {
            if(path.Length is 0 or >32767||path.Any(c=>c<32||"<>\"|?*".Contains(c))||path.StartsWith("\\",StringComparison.Ordinal)||!Path.IsPathFullyQualified(path)||path.AsSpan(2).Contains(':')||Path.GetFullPath(path)!=path||Path.GetDirectoryName(path) is null)throw new InvalidDataException("Unsupported local clipboard path");
            try{_=Unicode.GetByteCount(path);}catch(EncoderFallbackException){throw new InvalidDataException("Invalid file-drop Unicode");}
        }
        if(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=paths.Length||paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=paths.Length)throw new InvalidDataException("Duplicate clipboard file names");
        return paths;
    }
    public static byte[] Encode(string[] paths,int maxEntries=ClipboardFiles.MaximumEntries)
    {
        paths=Validate(paths,maxEntries);byte[] names=Unicode.GetBytes(string.Join('\0',paths)+"\0\0");
        if(names.Length>MaximumBytes-20)throw new InvalidDataException("Clipboard file list exceeds bound");
        byte[] result=new byte[names.Length+20];BinaryPrimitives.WriteInt32LittleEndian(result,20);BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16),1);names.CopyTo(result,20);return result;
    }
    public static string[] Decode(byte[] bytes,int maxEntries=ClipboardFiles.MaximumEntries)
    {
        int bound=Math.Clamp(maxEntries,1,ClipboardFiles.MaximumEntries);
        if(bytes.Length is <24 or >MaximumBytes)throw new InvalidDataException("Invalid file-drop allocation");
        int offset=BinaryPrimitives.ReadInt32LittleEndian(bytes);if(offset<20||offset>bytes.Length-4||offset%2!=0||(bytes.Length-offset)%2!=0||BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16))==0)throw new InvalidDataException("Unsupported file-drop header");
        var chars=MemoryMarshal.Cast<byte,char>(bytes.AsSpan(offset));var paths=new List<string>();int position=0;
        while(position<chars.Length)
        {
            int length=chars[position..].IndexOf('\0');if(length<0)break;
            if(length==0){if(chars[position..].ContainsAnyExcept('\0'))break;return Validate(paths.ToArray(),bound);}
            if(paths.Count==bound)break;
            string path=new(chars.Slice(position,length));try{_=Unicode.GetByteCount(path);}catch(EncoderFallbackException){throw new InvalidDataException("Invalid file-drop Unicode");}paths.Add(path);position+=length+1;
        }
        throw new InvalidDataException("Unterminated file-drop list");
    }

    public static bool TryCountEntries(byte[] bytes,out int count)
    {
        count=0;
        if(bytes.Length is <24 or >MaximumBytes)return false;
        int offset=BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if(offset<20||offset>bytes.Length-4||offset%2!=0||(bytes.Length-offset)%2!=0||BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16))==0)return false;
        var chars=MemoryMarshal.Cast<byte,char>(bytes.AsSpan(offset));
        int position=0;
        while(position<chars.Length)
        {
            int length=chars[position..].IndexOf('\0');if(length<0)return false;
            if(length==0)return count>0;
            count++;position+=length+1;
        }
        return false;
    }
}
