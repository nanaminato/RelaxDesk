using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public delegate void MicrophoneSamples(ReadOnlySpan<short> samples);

/// <summary>Plays one independently bound microphone epoch into its owning sink.</summary>
public static class MicrophoneReceiveWorker
{
    public static async Task Run(Stream stream, MicrophoneSamples write, Func<bool> authorized, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(authorized);
        if (!authorized()) throw new UnauthorizedAccessException("Microphone attachment is not authorized");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var buffer = new MicrophoneJitterBuffer();
        using var decoder = new MicrophoneOpusDecoder();
        Task input = Read();
        Task output = Play();
        try { await await Task.WhenAny(input, output); }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(input, output); }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException) { }
            buffer.Flush();
            write(new short[MicrophoneProtocol.SamplesPerFrame]);
        }

        async Task Read()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                    buffer.Push(await MicrophoneProtocol.Read(stream, stop.Token));
            }
            catch (EndOfStreamException) { }
        }

        async Task Play()
        {
            var pcm = new short[MicrophoneProtocol.SamplesPerFrame];
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(MicrophoneProtocol.FrameDurationMs));
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                stop.Token.ThrowIfCancellationRequested();
                if (!authorized()) return;
                var operation = buffer.Take(out var frame);
                switch (operation)
                {
                    case MicrophonePlayout.Decode: decoder.Decode(frame!.Opus, pcm); break;
                    case MicrophonePlayout.Conceal: decoder.Decode([], pcm); break;
                    default: Array.Clear(pcm); break;
                }
                stop.Token.ThrowIfCancellationRequested();
                if (!authorized()) return;
                write(pcm);
            }
        }
    }
}
