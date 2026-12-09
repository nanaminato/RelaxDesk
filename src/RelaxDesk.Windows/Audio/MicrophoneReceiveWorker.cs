using System.Diagnostics;
using System.Runtime.ExceptionServices;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Audio;

public delegate void MicrophoneSamples(ReadOnlySpan<short> samples);

/// <summary>Plays one independently bound microphone epoch into its owning sink.</summary>
public static class MicrophoneReceiveWorker
{
    internal static async Task Run(Stream stream, VirtualMicrophoneProducer producer, Func<bool> authorized, CancellationToken lifetime)
    {
        using (producer)
            await Run(stream, producer.Write, authorized, lifetime, producer.Dispose);
    }

    public static Task Run(Stream stream, MicrophoneSamples write, Func<bool> authorized, CancellationToken lifetime,
        Action? clear = null) => Run(stream, write, authorized, lifetime, clear, TimeSpan.FromSeconds(15));

    internal static async Task Run(Stream stream, MicrophoneSamples write, Func<bool> authorized, CancellationToken lifetime,
        Action? clear, TimeSpan idleTimeout)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(authorized);
        lifetime.ThrowIfCancellationRequested();
        if (!authorized()) throw new UnauthorizedAccessException("Microphone attachment is not authorized");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var buffer = new MicrophoneJitterBuffer();
        using var decoder = new MicrophoneOpusDecoder();
        var pcm = new short[MicrophoneProtocol.SamplesPerFrame];
        long lastAcceptedPacket = Stopwatch.GetTimestamp();
        Task input = Read();
        Task output = Play();
        ExceptionDispatchInfo? failure = null;
        try { await await Task.WhenAny(input, output); }
        catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }

        var cancellation = stop.CancelAsync();
        await Drain(output);
        Array.Clear(pcm);
        try
        {
            if (clear is not null) clear();
            else write(pcm);
        }
        catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
        await Drain(input);
        // A read that completed concurrently with cancellation can still have
        // published its last packet. Flush after the writer has stopped.
        buffer.Flush();
        await Drain(cancellation);
        failure?.Throw();

        async Task Drain(Task task)
        {
            try { await task; }
            catch (OperationCanceledException) when (task.IsCanceled) { }
            catch (Exception error) { failure ??= ExceptionDispatchInfo.Capture(error); }
        }

        async Task Read()
        {
            var header = new byte[MicrophoneProtocol.HeaderBytes];
            try
            {
                while (!stop.IsCancellationRequested)
                    if (buffer.PushOwned(await MicrophoneProtocol.Read(stream, header, stop.Token)))
                        Interlocked.Exchange(ref lastAcceptedPacket, Stopwatch.GetTimestamp());
            }
            catch (EndOfStreamException) { }
        }

        async Task Play()
        {
            long nextDecoderSequence = 0;
            int invalidPackets = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(MicrophoneProtocol.FrameDurationMs));
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                stop.Token.ThrowIfCancellationRequested();
                if (!authorized()) return;
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastAcceptedPacket)) >= idleTimeout)
                    throw new TimeoutException("Microphone attachment stopped delivering audio frames");
                var operation = buffer.Take(out var frame);
                switch (operation)
                {
                    case MicrophonePlayout.Decode:
                        try
                        {
                            if (nextDecoderSequence != 0 && (frame!.Discontinuity || frame.Sequence != nextDecoderSequence))
                                decoder.Reset();
                            decoder.Decode(frame!.Opus, pcm);
                            nextDecoderSequence = frame.Sequence + 1;
                            invalidPackets = 0;
                        }
                        catch (InvalidDataException) when (++invalidPackets <= 3)
                        {
                            decoder.Reset();
                            nextDecoderSequence = 0;
                            Array.Clear(pcm);
                        }
                        finally { Array.Clear(frame!.Opus); }
                        break;
                    case MicrophonePlayout.Conceal:
                        decoder.Decode([], pcm);
                        if (nextDecoderSequence != 0) nextDecoderSequence++;
                        break;
                    default:
                        if (nextDecoderSequence != 0)
                        {
                            decoder.Reset();
                            nextDecoderSequence = 0;
                        }
                        Array.Clear(pcm);
                        break;
                }
                stop.Token.ThrowIfCancellationRequested();
                if (!authorized()) return;
                write(pcm);
            }
        }
    }
}
