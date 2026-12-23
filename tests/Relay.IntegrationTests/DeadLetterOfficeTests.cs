using Microsoft.Extensions.DependencyInjection;
using Relay.Application;
using Relay.Domain;
using Relay.Infrastructure.Delivery;
using Shouldly;

namespace Relay.IntegrationTests;

[Collection(RelayTestGroup.Name)]
public class DeadLetterOfficeTests(RelayFixture fixture)
{
    private static readonly DeliveryOptions OneAttempt = new() { ProviderRetries = 0, MaxAttempts = 1 };

    private Task<DeliveryHarness> HarnessAsync(params IEmailProvider[] providers) => DeliveryHarness.CreateAsync(
        fixture, OneAttempt, s => Array.ForEach(providers, p => s.AddSingleton(p)));

    private static async Task<T> OfficeAsync<T>(DeliveryHarness h, Func<DeadLetterOffice, Task<T>> action)
    {
        await using var scope = h.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<DeadLetterOffice>());
    }

    private static async Task<Guid> TenantOfAsync(DeliveryHarness h, Guid id) => (await h.LoadAsync(id)).Message.TenantId;

    [Fact]
    public async Task Replay_delivers_the_same_message_with_fresh_attempts()
    {
        var provider = new ScriptedProvider("p", false, ProviderOutcome.Transient("503"), ProviderOutcome.Sent("p-1"));
        await using var h = await HarnessAsync(provider);
        var id = await h.AcceptAsync();
        await h.Engine.RunOnceAsync(default);
        var (dead, _) = await h.LoadAsync(id);
        dead.Status.ShouldBe(MessageStatus.DeadLettered);

        var listed = (await OfficeAsync(h, o => o.ListAsync(dead.TenantId, 10, default))).ShouldHaveSingleItem();
        listed.Id.ShouldBe(id);
        listed.Reason.ShouldNotBeNull().ShouldContain("503");
        listed.MayHaveBeenSent.ShouldBeFalse();

        (await OfficeAsync(h, o => o.ReplayAsync(dead.TenantId, id, false, default))).ShouldBe(ReplayResult.Queued);
        (await h.Engine.RunOnceAsync(default)).ShouldBe(1);

        var (sent, outbox) = await h.LoadAsync(id);
        sent.Status.ShouldBe(MessageStatus.Sent);
        sent.InternetMessageId.ShouldBe(dead.InternetMessageId);
        outbox.Attempts.ShouldBe(1);
        MessageExplainer.Explain(sent).Steps.ShouldContain(s => s.Explanation.Contains("operator put it back", StringComparison.Ordinal));
        (await OfficeAsync(h, o => o.ListAsync(dead.TenantId, 10, default))).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_message_that_may_have_been_sent_needs_explicit_consent()
    {
        var provider = new ScriptedProvider("p", false, ProviderOutcome.Unknown("connection lost"), ProviderOutcome.Sent("p-1"));
        await using var h = await HarnessAsync(provider);
        var id = await h.AcceptAsync();
        await h.Engine.RunOnceAsync(default);
        var tenant = await TenantOfAsync(h, id);

        (await OfficeAsync(h, o => o.ReplayAsync(tenant, id, false, default))).ShouldBe(ReplayResult.MayHaveBeenSent);
        (await h.Engine.RunOnceAsync(default)).ShouldBe(0);
        provider.Calls.ShouldBe(1);

        (await OfficeAsync(h, o => o.ReplayAsync(tenant, id, true, default))).ShouldBe(ReplayResult.Queued);
        await h.Engine.RunOnceAsync(default);
        (await h.LoadAsync(id)).Message.Status.ShouldBe(MessageStatus.Sent);
    }

    [Fact]
    public async Task Only_finished_failures_of_the_same_tenant_can_be_replayed()
    {
        var provider = new ScriptedProvider("p", false, ProviderOutcome.Rejected("550"), ProviderOutcome.Sent("p"));
        await using var h = await HarnessAsync(provider);
        var dead = await h.AcceptAsync();
        await h.Engine.RunOnceAsync(default);
        var sent = await h.AcceptAsync("Second");
        await h.Engine.RunOnceAsync(default);
        var queued = await h.AcceptAsync("Third");
        var tenant = await TenantOfAsync(h, dead);

        (await OfficeAsync(h, o => o.ReplayAsync(tenant, sent, true, default))).ShouldBe(ReplayResult.NotReplayable);
        (await OfficeAsync(h, o => o.ReplayAsync(tenant, queued, true, default))).ShouldBe(ReplayResult.NotReplayable);
        (await OfficeAsync(h, o => o.ReplayAsync(tenant, Guid.NewGuid(), true, default))).ShouldBe(ReplayResult.NotFound);
        (await OfficeAsync(h, o => o.ReplayAsync(Guid.NewGuid(), dead, true, default))).ShouldBe(ReplayResult.NotFound);
        (await OfficeAsync(h, o => o.ReplayAsync(tenant, dead, false, default))).ShouldBe(ReplayResult.Queued);
        (await OfficeAsync(h, o => o.ReplayAsync(tenant, dead, true, default))).ShouldBe(ReplayResult.NotReplayable, "already queued");
    }

    [Fact]
    public async Task Replay_all_queues_every_dead_letter_once()
    {
        var provider = new ScriptedProvider("p", false,
            ProviderOutcome.Rejected("550"), ProviderOutcome.Rejected("550"), ProviderOutcome.Unknown("timeout"), ProviderOutcome.Sent("p"));
        await using var h = await HarnessAsync(provider);
        var first = await h.AcceptAsync();
        await h.AcceptAsync("Second");
        await h.AcceptAsync("Third");
        (await h.Engine.RunOnceAsync(default)).ShouldBe(3);
        var tenant = await TenantOfAsync(h, first);

        (await OfficeAsync(h, o => o.ReplayAllAsync(tenant, 100, default))).ShouldBe(new ReplayAllResult(2, 0), "Unknown is not a dead letter");
        (await h.Engine.RunOnceAsync(default)).ShouldBe(2);
        provider.Calls.ShouldBe(5);
        (await OfficeAsync(h, o => o.ReplayAllAsync(tenant, 100, default))).ShouldBe(new ReplayAllResult(0, 0));
    }

    [Fact]
    public async Task A_recipient_suppressed_since_is_still_not_mailed()
    {
        var provider = new ScriptedProvider("p", false, ProviderOutcome.Rejected("550"));
        await using var h = await HarnessAsync(provider);
        var id = await h.AcceptAsync();
        await h.Engine.RunOnceAsync(default);
        var tenant = await TenantOfAsync(h, id);
        await h.WithDbAsync(db =>
        {
            db.Suppressions.Add(Suppression.Create(Guid.NewGuid(), tenant, "to@example.test", SuppressionReason.Manual, DateTimeOffset.UtcNow));
            return db.SaveChangesAsync();
        });

        await OfficeAsync(h, o => o.ReplayAsync(tenant, id, false, default));
        await h.Engine.RunOnceAsync(default);

        (await h.LoadAsync(id)).Message.Status.ShouldBe(MessageStatus.Rejected);
        provider.Calls.ShouldBe(1);
    }
}
