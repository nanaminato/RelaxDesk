using System.Buffers.Binary;
using RelaxDesk.Core;
using RelaxDesk.Session;
using RelaxDesk.Windows;

internal static class VirtualMicrophoneProducerChecks
{
    public static void Run()
    {
        if (!BrokerMicrophoneGrant.ReaderIsolationVerified)
        {
            try
            {
                using var grant = BrokerMicrophoneConnection.Open(Guid.NewGuid(), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                throw new InvalidOperationException("The production microphone grant was enabled before reader isolation verification");
            }
            catch (UnauthorizedAccessException) { }
        }
        var preferencesFolder = Directory.CreateTempSubdirectory("relaxdesk-microphone-preferences-");
        string preferencesFile = Path.Combine(preferencesFolder.FullName, "viewer.json");
        try
        {
            var store = new ViewerPreferencesStore(preferencesFile);
            File.WriteAllText(preferencesFile, """{"Format":2,"FramesPerSecond":60}""");
            var old = store.Load();
            Check(old.MicrophoneDeviceId is null && old.MicrophoneGain == 1 && !old.MicrophoneMuted);
            store.Save(old with { MicrophoneDeviceId = "{fixture-input}", MicrophoneGain = 0.25, MicrophoneMuted = true });
            var restored = new ViewerPreferencesStore(preferencesFile).Load();
            Check(restored.MicrophoneDeviceId == "{fixture-input}" && restored.MicrophoneGain == 0.25 &&
                restored.MicrophoneMuted && restored.FramesPerSecond == 60);
            try
            {
                store.Save(restored with { MicrophoneGain = double.NaN });
                throw new InvalidOperationException("Invalid microphone gain was persisted");
            }
            catch (InvalidDataException) { Check(store.Load().MicrophoneGain == 0.25); }
        }
        finally
        {
            File.Delete(preferencesFile);
            preferencesFolder.Delete();
        }
        Version version = new(2, 0, 0, 0);
        Check(VirtualMicrophoneDevice.IsPublishedInf("OEM42.INF"));
        Check(!VirtualMicrophoneDevice.IsPublishedInf("oem.inf"));
        Check(!VirtualMicrophoneDevice.IsPublishedInf("oem1/2.inf"));
        Check(VirtualMicrophoneDevice.MatchHardwareIds("ROOT\\OTHER\0root\\relaxdeskvirtualmicrophone\0\0") == true);
        Check(VirtualMicrophoneDevice.MatchHardwareIds("ROOT\\RELAXDESKVIRTUALMICROPHONE2\0\0") == false);
        Check(VirtualMicrophoneDevice.MatchHardwareIds("\0\0") == false);
        Check(VirtualMicrophoneDevice.MatchHardwareIds("ROOT\\RELAXDESKVIRTUALMICROPHONE\0") is null);
        Check(VirtualMicrophoneDevice.MatchHardwareIds("ROOT\\RELAXDESKVIRTUALMICROPHONE\0\0ROOT\\OTHER\0\0") is null);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.NotPresent, null) == VirtualMicrophoneDriverAction.Install);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.Started, version) == VirtualMicrophoneDriverAction.AlreadyCurrent);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.Started, new(1, 0, 0, 0)) == VirtualMicrophoneDriverAction.Upgrade);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.NotStarted, new(3, 0, 0, 0)) == VirtualMicrophoneDriverAction.NewerInstalled);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.NotStarted, version) == VirtualMicrophoneDriverAction.Repair);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.MultipleInstances, version) == VirtualMicrophoneDriverAction.Unavailable);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.Unknown, version) == VirtualMicrophoneDriverAction.Unavailable);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.NotStarted, null) == VirtualMicrophoneDriverAction.Unavailable);
        Check(VirtualMicrophoneDevice.SelectAction(version, VirtualMicrophoneDeviceState.Started, null) == VirtualMicrophoneDriverAction.Unavailable);
        Check(VirtualMicrophoneProducer.SubmitControlCode == ((0x22u << 16) | (2u << 14) | (0x840u << 2)));
        var operations = new List<byte[]>();
        var owner = new Handle();
        const ulong epoch = 0x0102030405060708;
        using (var producer = new VirtualMicrophoneProducer(bytes => operations.Add(bytes.ToArray()), owner, epoch))
        {
            var samples = new short[MicrophoneProtocol.SamplesPerFrame];
            samples[0] = -2;
            producer.Write(samples);
        }
        Check(owner.Closed && operations.Count == 3);
        Check(operations.Select(bytes => bytes[4]).SequenceEqual(new byte[] { 1, 2, 3 }));
        Check(operations.All(bytes => bytes.AsSpan(0, 4).SequenceEqual("RMC1"u8) &&
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)) == epoch));
        Check(operations[0].Length == 16 && operations[2].Length == 16 &&
            operations[1].Length == 1936 && operations[1][16] == 0xfe && operations[1][17] == 0xff);

        var rejected = new Handle();
        try { using var unused = new VirtualMicrophoneProducer(_ => throw new IOException("Bind rejected"), rejected, 1); }
        catch (IOException) when (rejected.Closed) { }
        Check(rejected.Closed);
        var revokeFailure = new Handle();
        var broken = new VirtualMicrophoneProducer(bytes =>
        {
            if (bytes[4] == 3) throw new IOException("Revoke rejected");
        }, revokeFailure, 2);
        try { broken.Dispose(); }
        catch (IOException) { Check(revokeFailure.Closed); }
        Check(revokeFailure.Closed);
        broken.Dispose();
        var invalidated = new Handle();
        var invalidatedOperations = new List<byte>();
        var writeFailure = new IOException("Driver rejected the expired grant");
        using var inactive = new VirtualMicrophoneProducer(bytes =>
        {
            invalidatedOperations.Add(bytes[4]);
            if (bytes[4] == 2) throw writeFailure;
        }, invalidated, 3);
        try { inactive.Write(new short[MicrophoneProtocol.SamplesPerFrame]); }
        catch (IOException error) when (ReferenceEquals(error, writeFailure)) { }
        Check(invalidated.Closed);
        try
        {
            inactive.Write(new short[MicrophoneProtocol.SamplesPerFrame]);
            throw new InvalidOperationException("Rejected microphone producer accepted another write");
        }
        catch (ObjectDisposedException) { }
        inactive.Dispose();
        Check(invalidatedOperations.SequenceEqual(new byte[] { 1, 2 }));
        using var writing = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var concurrentOwner = new Handle();
        byte writtenOperation = 0;
        using var concurrent = new VirtualMicrophoneProducer(bytes =>
        {
            if (bytes[4] != 2) return;
            writing.Set();
            if (!finish.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            writtenOperation = bytes[4];
        }, concurrentOwner, 3);
        var write = Task.Run(() => concurrent.Write(new short[MicrophoneProtocol.SamplesPerFrame]));
        Check(writing.Wait(TimeSpan.FromSeconds(5)));
        using var closing = new ManualResetEventSlim();
        var close = Task.Run(() => { closing.Set(); concurrent.Dispose(); });
        try
        {
            Check(closing.Wait(TimeSpan.FromSeconds(5)));
            Check(!close.Wait(TimeSpan.FromMilliseconds(50)));
        }
        finally { finish.Set(); }
        Check(Task.WaitAll([write, close], TimeSpan.FromSeconds(5)));
        Check(writtenOperation == 2 && concurrentOwner.Closed);
        using var malformed = new MemoryStream(new byte[MicrophoneProtocol.HeaderBytes]);
        bool cleanupAttempted = false;
        try
        {
            MicrophoneReceiveWorker.Run(malformed, _ => { }, () => true, default, () =>
            {
                cleanupAttempted = true;
                throw new IOException("Revoke failed after malformed input");
            }).GetAwaiter().GetResult();
            throw new InvalidOperationException("Malformed microphone input was accepted");
        }
        catch (InvalidDataException) { Check(cleanupAttempted); }

        using var canceledInput = new MemoryStream(new byte[MicrophoneProtocol.HeaderBytes]);
        var canceled = new CancellationToken(canceled: true);
        try
        {
            MicrophoneReceiveWorker.Run(canceledInput,
                _ => throw new InvalidOperationException("Canceled microphone wrote PCM"),
                () => throw new InvalidOperationException("Canceled microphone checked authorization"),
                canceled, () => throw new InvalidOperationException("Canceled microphone cleared an uninitialized sink"))
                .GetAwaiter().GetResult();
            throw new InvalidOperationException("Canceled microphone attachment unexpectedly completed");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == canceled)
        {
            Check(canceledInput.Position == 0);
        }
        Console.WriteLine("PASS microphone producer bind, PCM ABI, revoke and handle cleanup");

        static void Check(bool result)
        {
            if (!result) throw new InvalidOperationException("Virtual microphone producer contract failed");
        }
    }

    sealed class Handle : IDisposable
    {
        public bool Closed { get; private set; }
        public void Dispose() => Closed = true;
    }
}
