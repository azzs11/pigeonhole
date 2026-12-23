using Microsoft.Extensions.DependencyInjection;
using Relay.Application;
using Relay.Domain;
using Relay.Infrastructure.Delivery;
using Relay.Infrastructure.Persistence;
using Shouldly;

namespace Relay.IntegrationTests.Gauntlet;

/// <summary>Machines whose clocks are wrong, or jump, must not send twice, retry early or miscount a day.</summary>
[Collection(RelayTestGroup.Name)]
public class ClockAttacks(RelayFixture fixture)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public async Task A_worker_with_a_wrong_clock_cannot_take_a_message_that_is_being_sent(int minutesOff)
    {
        var slow = new PausedProvider();
        await using var healthy = await DeliveryHarness.CreateAsync(fixture, new DeliveryOptions(), s => s.AddSingleton<IEmailProvider>(slow), fakeTime: false);
        await using var skewed = healthy.OnAnotherMachine(new WrongClock { Off = TimeSpan.FromMinutes(minutesOff) }, slow);
        await healthy.Services.GetRequiredService<DatabaseClock>().SyncAsync(default);
        await skewed.Services.GetRequiredService<DatabaseClock>().SyncAsync(default);
        var id = await healthy.AcceptAsync();

        // Whichever worker starts the send, the other must leave the message alone until it finishes.
        foreach (var (first, second) in new[] { (healthy, skewed), (skewed, healthy) })
        {
            var sending = first.Engine.RunOnceAsync(default);
            await slow.Started.WaitAsync(Patience);
            (await second.Engine.RunOnceAsync(default).WaitAsync(Patience)).ShouldBe(0, "the message is still being sent under a valid lease");
            slow.Finish();
            await sending;

            (await healthy.LoadAsync(id)).Message.Status.ShouldBe(MessageStatus.Sent);
            slow.Reset();
            id = await healthy.AcceptAsync();
        }

        slow.Calls.ShouldBe(2, "two messages, one send each");
    }

    [Fact]
    public async Task Jumps_of_the_local_clock_do_not_move_the_shared_time()
    {
        var local = new WrongClock { Off = TimeSpan.FromDays(-400) };
        await using var h = await DeliveryHarness.CreateAsync(fixture, new DeliveryOptions(), _ => { }, fakeTime: false);
        var clock = new DatabaseClock(h.Services.GetRequiredService<IServiceScopeFactory>(), local);
        clock.Synced.IsCompleted.ShouldBeFalse();
        await clock.SyncAsync(default);
        clock.Synced.IsCompleted.ShouldBeTrue();

        // A leap second stepped backwards, a daylight-saving mistake, and a dead battery.
        foreach (var jump in new[] { TimeSpan.FromSeconds(-1), TimeSpan.FromHours(1), TimeSpan.FromHours(-1), TimeSpan.FromDays(-9000) })
        {
            var before = clock.GetUtcNow();
            local.Off += jump;
            var after = clock.GetUtcNow();

            after.ShouldBeGreaterThanOrEqualTo(before);
            // The database runs on this machine, so its clock is also the true time here.
            (after - DateTimeOffset.UtcNow).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>The real time plus an error that a test can change at any moment. Its monotonic timer is unaffected, as on a real machine.</summary>
    private sealed class WrongClock : TimeProvider
    {
        public TimeSpan Off { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Off;
    }

    /// <summary>Accepts the mail, then keeps the worker waiting until the test lets it finish.</summary>
    private sealed class PausedProvider : IEmailProvider
    {
        private TaskCompletionSource _started = New();
        private TaskCompletionSource _finish = New();
        private int _calls;

        public string Name => "paused";
        public bool SupportsIdempotentRetry => false;
        public int Calls => _calls;
        public Task Started => _started.Task;

        public void Finish() => _finish.SetResult();

        public void Reset() => (_started, _finish) = (New(), New());

        public async Task<ProviderOutcome> SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            _started.TrySetResult();
            await _finish.Task.WaitAsync(cancellationToken);
            return ProviderOutcome.Sent("ok");
        }

        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
