using Aiursoft.DocsViewer.Services.Agents;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public sealed class AgentRequestLimiterTests
{
    [TestMethod]
    public async Task AllowsOneInFlightAndReleasesLease()
    {
        var limiter = new AgentRequestLimiter();
        using (var first = await limiter.TryAcquireAsync("user"))
        {
            Assert.IsNotNull(first);
            Assert.IsNull(await limiter.TryAcquireAsync("user"));
        }
        using var second = await limiter.TryAcquireAsync("user");
        Assert.IsNotNull(second);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task DistinguishesRejectionsAndExpiresIdleUsers()
    {
        var clock = new Clock();
        var limiter = new AgentRequestLimiter(clock);
        using ((await limiter.AcquireAsync("user")).Lease)
        {
            Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, (await limiter.AcquireAsync("user")).Status);
        }
        for (var i = 0; i < 2; i++) (await limiter.AcquireAsync("user")).Lease!.Dispose();
        Assert.AreEqual(AgentLimitStatus.RateLimited, (await limiter.AcquireAsync("user")).Status);
        clock.Now = clock.Now.AddMinutes(2);
        using var fresh = (await limiter.AcquireAsync("user")).Lease;
        Assert.IsNotNull(fresh);
    }

    [TestMethod]
    public async Task LimitsThreeStartsPerMinute()
    {
        var limiter = new AgentRequestLimiter();
        for (var i = 0; i < 3; i++)
        {
            using var lease = await limiter.TryAcquireAsync("user");
            Assert.IsNotNull(lease);
        }
        Assert.IsNull(await limiter.TryAcquireAsync("user"));
    }

    [TestMethod]
    public async Task AnonymousPerIpAllowsFourPerFifteenMinutesEvenAcrossDifferentOwners()
    {
        var clock = new Clock();
        var limiter = new AgentRequestLimiter(clock);

        // Even when an anonymous visitor clears cookies (new owner key each time),
        // the per-IP sliding window caps at 4 starts per 15 minutes.
        for (var i = 0; i < 4; i++)
        {
            var result = await limiter.AcquireAsync($"anon:cookie-{i}", "ip:203.0.113.10", isAnonymous: true);
            Assert.AreEqual(AgentLimitStatus.Acquired, result.Status);
            Assert.IsNotNull(result.Lease);
            result.Lease.Dispose();
        }

        var fifth = await limiter.AcquireAsync("anon:cookie-fresh", "ip:203.0.113.10", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.RateLimited, fifth.Status);
        Assert.IsNull(fifth.Lease);
        Assert.IsNotNull(fifth.RetryAfter);
        Assert.IsTrue(fifth.RetryAfter.Value > TimeSpan.FromMinutes(14));

        // Different IP is still allowed.
        var otherIp = await limiter.AcquireAsync("anon:other", "ip:203.0.113.11", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, otherIp.Status);
        otherIp.Lease!.Dispose();

        // After 15 minutes, the original IP window resets.
        clock.Now = clock.Now.AddMinutes(15);
        var recovered = await limiter.AcquireAsync("anon:cookie-after", "ip:203.0.113.10", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, recovered.Status);
        recovered.Lease!.Dispose();
    }

    [TestMethod]
    public async Task AnonymousGlobalBudgetCapsAtFortyPerFifteenMinutesWithoutAffectingAuthenticatedUsers()
    {
        var clock = new Clock();
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < AgentRequestLimiter.AnonymousGlobalRateLimit; i++)
        {
            var result = await limiter.AcquireAsync($"anon:owner-{i}", $"ip:198.51.100.{i + 1}", isAnonymous: true);
            Assert.AreEqual(AgentLimitStatus.Acquired, result.Status);
            result.Lease!.Dispose();
        }

        var blocked = await limiter.AcquireAsync("anon:owner-41", "ip:198.51.100.200", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.AnonymousGlobalRateLimited, blocked.Status);
        Assert.IsNull(blocked.Lease);
        Assert.IsNotNull(blocked.RetryAfter);

        // Authenticated users remain unaffected by the site-wide anonymous budget.
        var auth = await limiter.AcquireAsync("user-auth-1");
        Assert.AreEqual(AgentLimitStatus.Acquired, auth.Status);
        auth.Lease!.Dispose();

        // After 15 minutes, the anonymous global budget refills.
        clock.Now = clock.Now.AddMinutes(15);
        var afterWindow = await limiter.AcquireAsync("anon:owner-42", "ip:198.51.100.201", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.Acquired, afterWindow.Status);
        afterWindow.Lease!.Dispose();
    }

    [TestMethod]
    public async Task AnonymousConcurrencyCapsAtTwoAndReservesTwoSlotsForAuthenticatedUsers()
    {
        var limiter = new AgentRequestLimiter();

        using var anon1 = (await limiter.AcquireAsync("anon:1", "ip:192.0.2.1", isAnonymous: true)).Lease;
        using var anon2 = (await limiter.AcquireAsync("anon:2", "ip:192.0.2.2", isAnonymous: true)).Lease;
        Assert.IsNotNull(anon1);
        Assert.IsNotNull(anon2);

        // 3rd concurrent anonymous request is rejected even though global concurrency is 4.
        var anon3 = await limiter.AcquireAsync("anon:3", "ip:192.0.2.3", isAnonymous: true);
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, anon3.Status);
        Assert.IsNull(anon3.Lease);

        // Authenticated users can still acquire slots 3 and 4.
        using var auth1 = (await limiter.AcquireAsync("auth-1")).Lease;
        using var auth2 = (await limiter.AcquireAsync("auth-2")).Lease;
        Assert.IsNotNull(auth1);
        Assert.IsNotNull(auth2);

        // Slot 5 is rejected globally.
        var auth3 = await limiter.AcquireAsync("auth-3");
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, auth3.Status);
    }
}
