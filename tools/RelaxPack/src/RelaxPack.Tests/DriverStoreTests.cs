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
        CheckSharedClaims(directory, identity, published);
        Console.WriteLine("PASS driver store ownership, interrupted staging, version conflict, failure and reboot recovery.");
    }

    private static void CheckSharedClaims(string directory, DriverStoreIdentity identity, DriverStoreEntry published)
    {
        string shared = Path.Combine(directory, "shared");
        Directory.CreateDirectory(shared);
        var fake = new FakeStore(published);
        bool exclusive = false;
        SharedDriverStoreDeployment Open() => new(shared, permitRemoval =>
        {
            exclusive = permitRemoval;
            return fake;
        });
        var first = new DriverStoreClaim("Example.First", "driver", @"ROOT\EXAMPLE\0000");
        var second = new DriverStoreClaim("Example.Second", "driver", @"ROOT\EXAMPLE\0000");
        Check(Open().Acquire(first, identity, "verified.inf") == DriverDeploymentResult.Success,
            "The first product did not stage its driver.");
        Check(Open().Acquire(second, identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled
            && fake.StageCalls == 1, "The second product did not reuse the staged driver.");
        Check(Open().Release(first, identity, () => throw new InvalidOperationException("A shared binding was changed."))
            == DriverDeploymentResult.RecoveryRequired, "A device release was attempted while another consumer remained.");
        Check(Open().Release(first, identity) == DriverDeploymentResult.Success && fake.RemoveCalls == 0,
            "A nonfinal product removed the shared driver.");

        fake.RemoveResult = DriverDeploymentResult.Failed;
        Check(Open().Release(second, identity) == DriverDeploymentResult.Failed && exclusive && fake.RemoveCalls == 1,
            "A failed last-consumer removal was not preserved.");
        Check(Open().Acquire(first, identity, "verified.inf") == DriverDeploymentResult.RecoveryRequired,
            "A new consumer bypassed pending removal.");
        fake.RemoveResult = DriverDeploymentResult.Success;
        Check(Open().Release(second, identity) == DriverDeploymentResult.Success && fake.RemoveCalls == 2 && fake.Current is null,
            "The last product did not resume removing its owned entry.");

        fake.Current = published;
        Check(Open().Acquire(first, identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled,
            "A pre-existing external entry could not be used.");
        Check(Open().Release(first, identity) == DriverDeploymentResult.Success && fake.RemoveCalls == 2 && fake.Current == published,
            "The shared journal adopted a pre-existing external entry for removal.");

        fake.Current = null;
        var distinct = second with { DeviceInstance = @"ROOT\EXAMPLE\0001" };
        Check(Open().Acquire(first, identity, "verified.inf") == DriverDeploymentResult.Success
            && Open().Acquire(distinct, identity, "verified.inf") == DriverDeploymentResult.AlreadyInstalled,
            "Distinct devices could not share a Driver Store entry.");
        Check(Open().Acquire(distinct with { DeviceInstance = first.DeviceInstance }, identity, "verified.inf")
            == DriverDeploymentResult.RecoveryRequired, "A retry changed its recorded target device.");
        int calls = 0;
        Check(Open().Release(first, identity, () => { calls++; return DriverDeploymentResult.Success; })
            == DriverDeploymentResult.Success && calls == 1 && fake.RemoveCalls == 2,
            "A distinct device binding could not be removed while preserving its shared Store entry.");
        Check(Open().Release(distinct, identity, () => { calls++; return DriverDeploymentResult.Success; })
            == DriverDeploymentResult.Success && calls == 2 && fake.RemoveCalls == 3,
            "The last distinct device did not release the Store entry.");
        CheckReplacementClaims(shared, identity, published, first);
    }

    private static void CheckReplacementClaims(string shared, DriverStoreIdentity oldIdentity, DriverStoreEntry published,
        DriverStoreClaim owner)
    {
        var nextIdentity = oldIdentity with { Sha256 = new string('b', 64), Version = "2.0.0.0" };
        var former = new FakeStore(published);
        var newer = new FakeStore(new(nextIdentity, "oem51.inf"));
        SharedDriverStoreDeployment Old() => new(shared, _ => former);
        SharedDriverStoreDeployment Next() => new(shared, _ => newer);
        Check(Old().Acquire(owner, oldIdentity, "old.inf") == DriverDeploymentResult.Success
            && Next().Acquire(owner, nextIdentity, "new.inf") == DriverDeploymentResult.Success,
            "Both packages could not be held during replacement.");
        Check(Old().Release(owner, oldIdentity, () => DriverDeploymentResult.RebootRequired)
            == DriverDeploymentResult.RebootRequired && former.RemoveCalls == 0 && newer.Current is not null,
            "Replacement released a claim before the device reboot was confirmed.");
        Check(Old().Release(owner, oldIdentity, () => DriverDeploymentResult.RecoveryRequired)
            == DriverDeploymentResult.RecoveryRequired && former.RemoveCalls == 0,
            "Replacement removed an old package after an ambiguous device result.");
        Check(Old().Release(owner, oldIdentity, () => DriverDeploymentResult.Success)
            == DriverDeploymentResult.Success && former.Current is null && newer.Current is not null,
            "Confirmed replacement did not retire only the old package.");
        Check(Old().Release(owner, oldIdentity) == DriverDeploymentResult.Success && former.RemoveCalls == 1,
            "A retry after confirmed replacement repeated old package removal.");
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
