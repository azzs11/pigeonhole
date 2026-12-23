using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Relay.Infrastructure.Persistence;

/// <summary>
/// The time every process agrees on: PostgreSQL's clock, carried forward by the local monotonic timer.
/// Leases, retry times and quota days are written by one machine and read by another, so a machine whose
/// own clock is wrong could otherwise take over a message that is still being sent. The local wall clock
/// is used only until the first <see cref="SyncAsync"/> (see <see cref="Synced"/>).
/// </summary>
public sealed class DatabaseClock(IServiceScopeFactory scopes, TimeProvider local) : TimeProvider
{
    private readonly TaskCompletionSource _synced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Reading? _reading;

    /// <summary>Completes after the first successful sync. Anything that takes leases waits for it.</summary>
    public Task Synced => _synced.Task;

    public override long TimestampFrequency => local.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() =>
        _reading is { } r ? r.DatabaseTime + local.GetElapsedTime(r.TakenAt) : local.GetUtcNow();

    public override long GetTimestamp() => local.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        local.CreateTimer(callback, state, dueTime, period);

    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>().Database;
        await db.OpenConnectionAsync(cancellationToken); // so that connecting is not part of the measured round trip
        var asked = local.GetTimestamp();
        var databaseTime = await db.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
        var answered = local.GetTimestamp();

        // The database read its clock somewhere inside the round trip; the midpoint halves the worst error.
        _reading = new Reading(databaseTime, asked + ((answered - asked) / 2));
        _synced.TrySetResult();
    }

    private sealed record Reading(DateTimeOffset DatabaseTime, long TakenAt);
}

/// <summary>Keeps <see cref="DatabaseClock"/> in step: once at start-up, then every 30 s (every second until the first success).</summary>
internal sealed partial class DatabaseClockService(DatabaseClock clock, ILogger<DatabaseClockService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await clock.SyncAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The last reading stays valid; it only drifts by the local oscillator, milliseconds a minute.
                LogSyncFailed(logger, ex);
            }

            await Task.Delay(clock.Synced.IsCompleted ? Interval : RetryInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the database clock; will try again")]
    private static partial void LogSyncFailed(ILogger logger, Exception exception);
}
