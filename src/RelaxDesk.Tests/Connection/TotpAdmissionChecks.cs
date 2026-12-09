using RelaxDesk.Core.Connection;

namespace RelaxDesk.Tests.Connection;

internal static class TotpAdmissionChecks
{
    internal static void Run()
    {
        byte[] seed = "12345678901234567890"u8.ToArray();
        var clock = new TestClock();
        var admission = new TotpAdmission(clock);
        int checks = 0;

        void Check(bool result)
        {
            if (!result)
                throw new InvalidOperationException($"TOTP admission check {checks + 1} failed");
            checks++;
        }

        // RFC 6238 Appendix B SHA-1 vectors reduced to six digits.
        foreach (var (seconds, code) in new (long, string)[]
                 {
                     (59, "287082"), (1111111109, "081804"), (1111111111, "050471"),
                     (1234567890, "005924"), (2000000000, "279037"), (20000000000, "353130")
                 })
        {
            clock.Seconds = seconds;
            Check(admission.VerifyAndConsume(seed, code, step => step == seconds / 30));
        }

        clock.Seconds = 29;
        Check(admission.VerifyAndConsume(seed, "287082", step => step == 1));
        clock.Seconds = 60;
        Check(admission.VerifyAndConsume(seed, "287082", step => step == 1));
        clock.Seconds = 90;
        Check(!admission.VerifyAndConsume(seed, "287082", _ => throw new InvalidOperationException()));
        clock.Seconds = 59;
        Check(!admission.VerifyAndConsume(seed, "２87082", _ => throw new InvalidOperationException()));
        Check(!admission.VerifyAndConsume(seed, "287082", _ => false));
        Check(TotpAdmission.GenerateSeed().Length == 20);

        long highestStep = -1;
        bool Consume(long step)
        {
            long previous = Interlocked.Read(ref highestStep);
            return step > previous && Interlocked.CompareExchange(ref highestStep, step, previous) == previous;
        }

        int successes = 0;
        Parallel.For(0, 32, _ =>
        {
            if (admission.VerifyAndConsume(seed, "287082", Consume))
                Interlocked.Increment(ref successes);
        });
        Check(successes == 1);
        clock.Seconds = 0;
        Check(!new TotpAdmission(clock).VerifyAndConsume(seed, "755224", Consume));

        var limits = new TotpAttemptLimits(clock);
        for (int attempt = 0; attempt < 5; attempt++)
            Check(limits.TryBegin("source", "account", "device"));
        Check(!limits.TryBegin("new-source", "account", "device"));
        Check(limits.TryBegin("source", "account", "new-device"));
        for (int attempt = 0; attempt < 3; attempt++)
            Check(limits.TryBegin("source", "account", "new-device"));
        Check(!limits.TryBegin("new-source", "account", "third-device"));
        clock.Seconds = 60;
        Check(limits.TryBegin("source", "account", "device"));

        var challenge = TotpExchange.CreateChallenge();
        var nonce = TotpExchange.ReadChallenge(challenge);
        var answer = new TotpAnswer("287082", true);
        var response = TotpExchange.CreateResponse(nonce, answer);
        Check(TotpExchange.ReadResponse(response, nonce) == answer);
        Check(TotpExchange.ReadResponse(new(TotpExchange.Cancelled), nonce) is null);
        void Reject(Action operation)
        {
            try { operation(); }
            catch (System.Security.Authentication.AuthenticationException) { Check(true); return; }
            Check(false);
        }
        Reject(() => TotpExchange.ReadResponse(response, new byte[32]));
        Reject(() => TotpExchange.ReadResponse(response with { Origin = "unexpected" }, nonce));
        Reject(() => TotpExchange.ReadResponse(response with { Text = "１２３４５６" }, nonce));
        Reject(() => TotpExchange.ReadResponse(response with { Code = 2 }, nonce));
        Reject(() => TotpExchange.ReadChallenge(challenge with { Text = "unexpected" }));
        Console.WriteLine($"PASS {checks} TOTP admission checks");
    }

    private sealed class TestClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}