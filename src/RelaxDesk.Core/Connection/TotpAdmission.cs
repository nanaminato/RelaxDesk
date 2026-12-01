using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OtpNet;

namespace RelaxDesk.Core;

internal enum DeviceAdmissionPolicy
{
    LocalApproval,
    TotpForNewDevices,
    TotpForAllDevices
}

internal sealed class TotpAttemptLimits(TimeProvider clock)
{
    private readonly AdmissionRateLimits limits = new(clock);

    internal bool TryBegin(string source, string account, string device) =>
        limits.Take("totp-global", "", 60) &&
        limits.Take("totp-source", source, 20) &&
        limits.Take("totp-account", account, 10) &&
        limits.Take("totp-device", device, 5);
}

internal sealed class TotpAdmission(TimeProvider clock)
{
    private const int SeedLength = 20;
    private const int StepSeconds = 30;
    private const int CodeLength = 6;

    internal static byte[] GenerateSeed() => RandomNumberGenerator.GetBytes(SeedLength);

    // Commit must atomically verify the seed/policy revision and advance its persisted
    // high-water mark. Return false on replay, stale revision or failed persistence.
    internal bool VerifyAndConsume(byte[] seed, ReadOnlySpan<char> code, Func<long, bool> commit)
    {
        if (seed.Length != SeedLength || code.Length != CodeLength)
            return false;
        foreach (char digit in code)
        {
            if (!char.IsAsciiDigit(digit))
                return false;
        }

        long seconds = clock.GetUtcNow().ToUnixTimeSeconds();
        if (seconds < 0)
            return false;

        long currentStep = seconds / StepSeconds;
        var totp = new Totp(seed, step: StepSeconds, mode: OtpHashMode.Sha1, totpSize: CodeLength);
        long matchedStep = -1;
        for (long step = Math.Max(0, currentStep - 1); step <= currentStep + 1; step++)
        {
            long candidateSeconds = step * StepSeconds;
            if (candidateSeconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                break;
            string expected = totp.ComputeTotp(DateTimeOffset.FromUnixTimeSeconds(candidateSeconds).UtcDateTime);
            if (CryptographicOperations.FixedTimeEquals(
                MemoryMarshal.AsBytes(code), MemoryMarshal.AsBytes(expected.AsSpan())))
                matchedStep = step;
        }

        return matchedStep >= 0 && commit(matchedStep);
    }
}
