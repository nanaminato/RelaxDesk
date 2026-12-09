using System.Diagnostics;
using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Host;

internal sealed class TestAudioEndpoint:IAudioEndpoint
{
    readonly bool _fail;
    public TestAudioEndpoint(bool fail){this._fail=fail;HostSessionLog.Write("test_audio_open");}
    long _last,_sequence;bool _disposed;
    public bool IsDefaultDevice()=>!_disposed;
    public AudioFrame? Read()
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_fail)throw new IOException("Injected audio source failure");
        long now=Stopwatch.GetTimestamp();if((now-_last)/(double)Stopwatch.Frequency<0.02)return null;_last=now;
        return new(++_sequence,(long)(now*(10_000_000d/Stopwatch.Frequency)),_sequence==1,Enumerable.Repeat((byte)16,3840).ToArray());
    }
    public int Write(ReadOnlySpan<byte> samples)=>throw new InvalidOperationException();
    public void Flush()=>throw new InvalidOperationException();
    public void Dispose(){_disposed=true;HostSessionLog.Write("test_audio_disposed");}
}
