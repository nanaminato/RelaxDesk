using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Windows.Connection;

public readonly record struct TotpPolicySnapshot(DeviceAdmissionPolicy Policy, Guid Revision);

// The user profile owns the state. The service never opens it.
public sealed class WindowsTotpPolicyStore
{
    private const string DefaultKeyPath = @"Software\RelaxDesk\AdmissionV1";
    private const string ValueName = "Policy";
    private const int SeedLength = 20;
    private const int StateLength = 58;
    private const int MaximumFailures = 5;
    private const int FailureWindowSeconds = 300;
    private readonly TotpAdmission _verifier;
    private readonly TimeProvider _clock;
    private readonly string _mutexName;
    private readonly string _keyPath;
    private readonly SecurityIdentifier _owner;

    public WindowsTotpPolicyStore(TimeProvider? clock = null) : this(DefaultKeyPath, "", clock) { }

    internal WindowsTotpPolicyStore(string keyPath, string fixture, TimeProvider? clock)
    {
        this._clock = clock ?? TimeProvider.System;
        _verifier = new(this._clock);
        using var identity = WindowsIdentity.GetCurrent();
        _owner = identity.User ?? throw new System.Security.SecurityException("Admission policy owner SID unavailable.");
        this._keyPath = keyPath;
        _mutexName = @"Global\RelaxDesk.AdmissionV1." + _owner.Value + fixture;
    }

    public TotpPolicySnapshot ReadPolicy() => InTransaction(key =>
    {
        using var state = Read(key);
        return state.Snapshot;
    });

    public static byte[] GenerateSeed() => TotpAdmission.GenerateSeed();

    public bool Bind(byte[] seed, string confirmation)
    {
        return InTransaction(key => _verifier.VerifyAndConsume(seed, confirmation, step =>
        {
            Write(key, new(DeviceAdmissionPolicy.TotpForNewDevices, Guid.NewGuid()), seed, step, 0, 0);
            return true;
        }));
    }

    public void Disable() => InTransaction(key =>
    {
        Write(key, new(DeviceAdmissionPolicy.LocalApproval, Guid.NewGuid()), [], -1, 0, 0);
        return true;
    });

    public bool VerifyAndConsume(TotpPolicySnapshot expected, string code) => InTransaction(key =>
    {
        using var state = Read(key);
        if (state.Snapshot != expected || state.Snapshot.Policy == DeviceAdmissionPolicy.LocalApproval)
            return false;

        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        if (now < 0) return false;
        bool inFailureWindow = now < state.FailureUntil;
        if (inFailureWindow && state.Failures == MaximumFailures) return false;
        bool accepted = _verifier.VerifyAndConsume(state.Seed, code, step =>
        {
            if (step <= state.LastStep)
                return false;
            Write(key, state.Snapshot, state.Seed, step, 0, 0);
            return true;
        });
        if (!accepted)
        {
            int failures = inFailureWindow ? state.Failures + 1 : 1;
            long failureUntil = inFailureWindow && failures < MaximumFailures
                ? state.FailureUntil : now + FailureWindowSeconds;
            Write(key, state.Snapshot, state.Seed, state.LastStep, failures, failureUntil);
        }
        return accepted;
    });

    private T InTransaction<T>(Func<RegistryKey, T> operation)
    {
        using var mutex = new Mutex(false, _mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
                throw new IOException("Admission policy store is busy.");
        }
        catch (AbandonedMutexException)
        {
            // The committed registry value is validated again after an interrupted writer.
        }

        try
        {
            var security = new RegistrySecurity();
            security.SetOwner(_owner);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new RegistryAccessRule(_owner, RegistryRights.FullControl, AccessControlType.Allow));
            using var key = Registry.CurrentUser.CreateSubKey(_keyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, security);
            var actual = key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (!_owner.Equals(actual.GetOwner(typeof(SecurityIdentifier))) || !actual.AreAccessRulesProtected ||
                actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<RegistryAccessRule>()
                    .Any(rule => rule.AccessControlType == AccessControlType.Allow && !_owner.Equals(rule.IdentityReference)))
                throw new System.Security.SecurityException("Admission policy key ACL is invalid.");
            return operation(key);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static State Read(RegistryKey key)
    {
        object? value = key.GetValue(ValueName);
        if (value is null)
            return new(new(DeviceAdmissionPolicy.LocalApproval, Guid.Empty), [], -1, 0, 0);
        if (value is not byte[] { Length: > 0 and <= 4096 } protectedState)
            throw new InvalidDataException("Invalid admission policy value.");

        byte[] data = ProtectedData.Unprotect(protectedState, null, DataProtectionScope.CurrentUser);
        try
        {
            if (data.Length != StateLength || data[0] != 1 || data[1] > (byte)DeviceAdmissionPolicy.TotpForNewDevices)
                throw new InvalidDataException("Invalid admission policy state.");
            var policy = (DeviceAdmissionPolicy)data[1];
            var revision = new Guid(data.AsSpan(2, 16));
            long step = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(18, 8));
            int failures = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(46, 4));
            long failureUntil = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(50, 8));
            if (revision == Guid.Empty || (policy == DeviceAdmissionPolicy.LocalApproval ? step != -1 : step < 0) ||
                failures is < 0 or > MaximumFailures || (failures == 0 ? failureUntil != 0 : failureUntil <= 0))
                throw new InvalidDataException("Invalid admission policy revision or time step.");
            return new(new(policy, revision), data.AsSpan(26, SeedLength).ToArray(), step, failures, failureUntil);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static void Write(RegistryKey key, TotpPolicySnapshot snapshot, ReadOnlySpan<byte> seed, long step,
        int failures, long failureUntil)
    {
        byte[] data = new byte[StateLength];
        try
        {
            data[0] = 1;
            data[1] = (byte)snapshot.Policy;
            snapshot.Revision.TryWriteBytes(data.AsSpan(2, 16));
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(18, 8), step);
            seed.CopyTo(data.AsSpan(26));
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(46, 4), failures);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(50, 8), failureUntil);
            byte[] protectedState = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            key.SetValue(ValueName, protectedState, RegistryValueKind.Binary);
            key.Flush();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private sealed record State(TotpPolicySnapshot Snapshot, byte[] Seed, long LastStep, int Failures, long FailureUntil) : IDisposable
    {
        public void Dispose() => CryptographicOperations.ZeroMemory(Seed);
    }
}
