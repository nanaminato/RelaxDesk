using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Smoke.Transfers;

internal static class MobileUploadSmoke
{
    sealed class Sources : IUploadSources
    {
        public Task<UploadSource> Open(TransferJob job, CancellationToken token) =>
            Task.FromResult(new UploadSource(File.OpenRead(job.Source)));
        public void Release(TransferJob job, bool releaseGrant) { }
    }

    public static async Task Run(SessionClient client, string root, string journal, CancellationToken token)
    {
        var identity = client.VerifiedFingerprint;
        var coordinator = new BandwidthCoordinator();
        await using var files = new FileTransferClient(client.Data!, token, supportsDurableUpload: true)
            { Bandwidth = coordinator };
        var jobs = new FileTransferManager(journal, new Sources());
        string source = Path.Combine(journal, "source.bin");
        string small = Path.Combine(journal, "small.bin");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(10 * 1024 * 1024), token);
        await File.WriteAllBytesAsync(small, [3, 4, 5], token);
        var first = jobs.Enqueue(identity, source, "first.bin");
        var second = jobs.Enqueue(identity, small, "second.bin");
        var third = jobs.Enqueue(identity, source, "cancel.bin");
        jobs.Pause(third);
        TransferJob Job(Guid id) => jobs.Snapshot().Single(job => job.Id == id);
        async Task Until(Guid id, Func<TransferJob, bool> condition)
        {
            while (!condition(Job(id)))
            {
                if (Job(id).State == TransferState.Failed) throw new IOException("Queue failure " + Job(id).Reason);
                await Task.Delay(20, token);
            }
        }

        jobs.Attach(identity, files);
        await Until(first, job => job.Confirmed >= 128 * 1024);
        jobs.Pause(first);
        await Until(second, job => job.State == TransferState.Completed);
        if (Job(first).State != TransferState.Paused || File.Exists(Path.Combine(root, "first.bin")))
            throw new IOException("Pause did not release the file stream");
        jobs.Resume(first);
        await Until(first, job => job.State == TransferState.Running);
        jobs.Resume(third);
        await Until(third, job => job.Confirmed >= 65536);
        if (Job(first).State == TransferState.Completed) throw new IOException("Second producer starved");
        jobs.Detach(files);
        await Until(third, job => job.State == TransferState.Waiting);
        jobs.Cancel(third);
        jobs = new FileTransferManager(journal, new Sources());
        if (Job(third).State != TransferState.Cancelling || Job(first).State != TransferState.Paused)
            throw new IOException("Journal restored an unsafe job state");
        jobs.Attach(identity, files);
        await Until(third, job => job.State == TransferState.Cancelled);
        jobs.Resume(first);
        await Until(first, job => job.State == TransferState.Completed);
        if (File.Exists(Path.Combine(root, "cancel.bin")) || Directory.GetFiles(root, "*.partial").Length != 0 ||
            !SHA256.HashData(File.ReadAllBytes(source)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "first.bin")))) ||
            File.ReadAllBytes(Path.Combine(root, "second.bin")) is not [3, 4, 5])
            throw new IOException("Mobile fixture integrity failed");
        Console.WriteLine($"PASS multi-upload, pause, fair turn, offline cancel and journal restore offset={coordinator.Snapshot.ResumeOffset}");
        jobs.Detach(files);
    }
}
