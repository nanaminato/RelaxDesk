using System.Text.Json;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Core.Clipboard;

public sealed record ClipboardFiles(string[] Paths)
{
    // A virtual list entry in the clipboard-only file scope, never a disk path.
    public const string LatestOfferPath="RelaxDesk-Offer-Latest";
    private const string OfferPrefix="RelaxDesk-Offer-";
    public static bool IsOfferId(string path)=>path.StartsWith(OfferPrefix,StringComparison.Ordinal)&&
        Guid.TryParseExact(path.AsSpan(OfferPrefix.Length),"N",out var id)&&path.AsSpan(OfferPrefix.Length).SequenceEqual(id.ToString("N"));

    public const int DefaultMaximumEntries=128,MaximumEntries=1024,MaximumBytes=256*1024;
    public static int NormalizeMaximumEntries(int value)=>Math.Clamp(value,DefaultMaximumEntries,MaximumEntries);
    public override string ToString()=>"ClipboardFiles (paths redacted)";
    public ClipboardFiles Own()=>new(Paths.ToArray());
    public static bool Valid(ClipboardFiles? files,int maxEntries=MaximumEntries)
    {
        int bound=Math.Clamp(maxEntries,1,MaximumEntries);
        if(files?.Paths is not {Length:>0}||files.Paths.Length>bound)return false;
        try
        {
            if(files.Paths.Any(path=>TransferPaths.Relative(path)!=path)||files.Paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Paths.Length)return false;
            var names=files.Paths.Select(path=>path.Split('/')[^1]).ToArray();
            if(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)return false;
            foreach(string path in files.Paths)if(files.Paths.Any(other=>other.Length>path.Length&&other.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase)))return false;
            return JsonSerializer.SerializeToUtf8Bytes(files.Paths).Length<=MaximumBytes;
        }
        catch(InvalidDataException){return false;}
    }
}
