using RelaxDesk.Core.Connection;

namespace RelaxDesk.Windows.Connection;

// Current-user preference only. No identity trust, credentials or permissions persist.
public sealed class ConnectionHistoryStore(string file)
{
    private readonly string _path=Path.GetFullPath(file);
    private readonly SemaphoreSlim _operations=new(1);

    private void Guard()
    {
        if(Directory.Exists(_path))throw new IOException("History location is a directory");
        for(string? current=_path;current is not null;current=Path.GetDirectoryName(current))
        {
            try{if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new IOException("History path is redirected");}
            catch(FileNotFoundException){}catch(DirectoryNotFoundException){}
        }
    }

    private ConnectionEndpoint[] Read()
    {
        Guard();if(!File.Exists(_path))return [];
        using var input=new FileStream(_path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length>ConnectionHistory.MaximumBytes)throw new InvalidDataException("History file too large");
        byte[] bytes=new byte[(int)input.Length];input.ReadExactly(bytes);return ConnectionHistory.Decode(bytes);
    }

    private async Task<T> Run<T>(Func<T> work,CancellationToken ct)
    {
        await _operations.WaitAsync(ct);try{return await Task.Run(()=>{ct.ThrowIfCancellationRequested();return work();},ct);}finally{_operations.Release();}
    }
    public Task<ConnectionEndpoint[]> Load(CancellationToken ct=default)=>Run(Read,ct);
    public Task<ConnectionEndpoint[]> Remember(string address,int port,CancellationToken ct=default)=>Run(()=>
    {
        var entries=ConnectionHistory.Remember(Read(),address,port);Guard();Directory.CreateDirectory(Path.GetDirectoryName(_path)!);Guard();
        string temporary=Path.Combine(Path.GetDirectoryName(_path)!,"history-"+Guid.NewGuid().ToString("N")+".tmp");
        try{File.WriteAllBytes(temporary,ConnectionHistory.Encode(entries));Guard();ct.ThrowIfCancellationRequested();File.Move(temporary,_path,true);return entries;}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    },ct);
    // Explicit clear also removes malformed bounded documents; never follows links.
    public Task<bool> Clear(CancellationToken ct=default)=>Run(()=>{Guard();if(File.Exists(_path))File.Delete(_path);return true;},ct);
}
