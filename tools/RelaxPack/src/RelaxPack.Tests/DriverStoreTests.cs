using RelaxPack.Windows;

internal static class DriverStoreTests
{
    public static void Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var identity = new DriverStoreIdentity(new string('a', 64), "1.2.3.4", "x64");
        var published = new DriverStoreEntry(identity, "oem42.inf");
        var store = new FakeStore(published);
        string journal = Path.Combine(directory, "driver-store.json");
        DriverDeployment Open() => new(store, journal);

        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.Success && store.StageCalls == 1,
            "Staging did not publish a new identity.");
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled && store.StageCalls == 1,
            "A retry repeated staging.");
        Check(Open().Install(identity with { Version = "2.0.0.0" }, "verified.inf") == DriverDeploymentResult.RecoveryRequired,
            "A different identity overwrote an owned receipt.");
        store.Current = published with { PublishedInf = "oem43.inf" };
        Check(Open().Uninstall() == DriverDeploymentResult.RecoveryRequired && store.RemoveCalls == 0,
            "Uninstall accepted a different published INF.");
        store.Current = published;
        store.RemoveResult = DriverDeploymentResult.Failed;
        Check(Open().Uninstall() == DriverDeploymentResult.Failed && File.Exists(journal),
            "A failed uninstall lost its receipt.");
        store.RemoveResult = DriverDeploymentResult.RebootRequired;
        Check(Open().Uninstall() == DriverDeploymentResult.RebootRequired && store.RemoveCalls == 2,
            "Removal did not record a pending reboot.");
        store.Current = null;
        Check(Open().Uninstall() == DriverDeploymentResult.RebootRequired && File.Exists(journal) && store.RemoveCalls == 2,
            "An absent entry prematurely confirmed removal before reboot.");
        store.Rebooted = true;
        Check(Open().Uninstall() == DriverDeploymentResult.Success && !File.Exists(journal),
            "Post-reboot confirmation did not finish removal.");

        store.Current = published;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled
            && Open().Uninstall() == DriverDeploymentResult.Success && store.RemoveCalls == 2,
            "A pre-existing entry was adopted for removal.");
        store.Current = null;
        store.StageResult = DriverDeploymentResult.Failed;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.Failed && !File.Exists(journal),
            "A confirmed failure retained stale staging intent.");
        store.StageResult = DriverDeploymentResult.RebootRequired;
        store.Rebooted = false;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.RebootRequired
            && Open().Install(identity, "verified.inf") == DriverDeploymentResult.RebootRequired && File.Exists(journal),
            "A staging reboot was not recorded across retries.");
        store.Rebooted = true;
        store.RemoveResult = DriverDeploymentResult.Success;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled
            && Open().Uninstall() == DriverDeploymentResult.Success && !File.Exists(journal),
            "The owned package could not finish staging and then uninstall.");

        store.DenyAfterStage = true;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.RecoveryRequired,
            "An ambiguous staging exception was not reported as recovery.");
        int removals = store.RemoveCalls;
        Check(Open().Install(identity, "verified.inf") == DriverDeploymentResult.RecoveryRequired
            && Open().Uninstall() == DriverDeploymentResult.RecoveryRequired
            && store.RemoveCalls == removals && File.Exists(journal),
            "An ambiguous external change was adopted after restarting.");
        Console.WriteLine("PASS driver store ownership, interrupted staging, version conflict, failure and reboot recovery.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeStore(DriverStoreEntry published) : IDriverStore
    {
        public DriverStoreEntry? Current { get; set; }
        public DriverDeploymentResult StageResult { get; set; } = DriverDeploymentResult.Success;
        public DriverDeploymentResult RemoveResult { get; set; } = DriverDeploymentResult.Success;
        public int StageCalls { get; private set; }
        public int RemoveCalls { get; private set; }
        public bool DenyAfterStage { get; set; }
        public bool Rebooted { get; set; }

        public DriverStoreEntry? Find(DriverStoreIdentity identity) => Current?.Identity == identity ? Current : null;
        public bool RebootCompleted(DriverStoreReceipt receipt) => Rebooted;

        public DriverStageResult Stage(string verifiedInf)
        {
            StageCalls++;
            if (StageResult == DriverDeploymentResult.Failed)
                return new(StageResult, null);
            Current = published;
            if (DenyAfterStage)
                throw new UnauthorizedAccessException();
            return new(StageResult, published.PublishedInf);
        }

        public DriverDeploymentResult Remove(DriverStoreEntry entry)
        {
            RemoveCalls++;
            if (RemoveResult == DriverDeploymentResult.Success)
                Current = null;
            return RemoveResult;
        }
    }
}
