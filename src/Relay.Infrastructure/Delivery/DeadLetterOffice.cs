using Microsoft.EntityFrameworkCore;
using Relay.Domain;
using Relay.Infrastructure.Persistence;

namespace Relay.Infrastructure.Delivery;

public enum ReplayResult
{
    Queued,
    NotFound,

    /// <summary>Not a dead letter, or still in the queue on its own schedule.</summary>
    NotReplayable,

    /// <summary>An earlier attempt may have been sent; replaying needs the operator to accept a duplicate.</summary>
    MayHaveBeenSent,
}

public sealed record DeadLetter(Guid Id, DateTimeOffset DeadLetteredAt, int Recipients, string? Reason, bool MayHaveBeenSent);

public sealed record ReplayAllResult(int Queued, int Skipped);

/// <summary>
/// Operator access to messages delivery gave up on. A replay reuses the message and its outbox row,
/// so its Message-ID, timeline and idempotency key stay the same, and the worker applies the usual
/// checks (pause, suppressions) when it claims the row again.
/// </summary>
public sealed class DeadLetterOffice(RelayDbContext db, TimeProvider time)
{
    public async Task<IReadOnlyList<DeadLetter>> ListAsync(Guid tenantId, int limit, CancellationToken cancellationToken)
    {
        var messages = await db.Messages.AsNoTracking()
            .Include(m => m.Events)
            .Where(m => m.TenantId == tenantId && m.Status == MessageStatus.DeadLettered)
            .OrderBy(m => m.UpdatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return [.. messages.Select(m => new DeadLetter(
            m.Id, m.UpdatedAt, m.To.Count + m.Cc.Count + m.Bcc.Count,
            m.Events.OrderBy(e => e.Sequence).Last(e => e.ToStatus == MessageStatus.DeadLettered).Detail, m.MayHaveBeenSent))];
    }

    /// <summary>
    /// Queues one message again with a fresh set of attempts. <paramref name="allowDuplicate"/> also
    /// releases messages that may already have been sent, including ones parked in Unknown.
    /// </summary>
    public async Task<ReplayResult> ReplayAsync(Guid tenantId, Guid messageId, bool allowDuplicate, CancellationToken cancellationToken)
    {
        var message = await db.Messages.Include(m => m.Events)
            .SingleOrDefaultAsync(m => m.TenantId == tenantId && m.Id == messageId, cancellationToken);
        if (message is null)
        {
            return ReplayResult.NotFound;
        }

        var entry = await db.Outbox.SingleOrDefaultAsync(o => o.MessageId == messageId, cancellationToken);
        if (message.Status is not (MessageStatus.DeadLettered or MessageStatus.Unknown) || entry?.ProcessedAt is null)
        {
            return ReplayResult.NotReplayable;
        }

        if (message.MayHaveBeenSent && !allowDuplicate)
        {
            return ReplayResult.MayHaveBeenSent;
        }

        var now = time.GetUtcNow();
        message.Transition(MessageStatus.Accepted, now, message.MayHaveBeenSent
            ? "Replayed by an operator, accepting a possible duplicate"
            : "Replayed by an operator");
        entry.ProcessedAt = null;
        entry.AvailableAt = now;
        entry.Attempts = 0;
        entry.PinnedProvider = null;

        // The message's row version rejects this if a provider event or another operator got there first.
        await db.SaveChangesAsync(cancellationToken);
        return ReplayResult.Queued;
    }

    /// <summary>Replays up to <paramref name="limit"/> dead letters, oldest first, leaving any that may have been sent.</summary>
    public async Task<ReplayAllResult> ReplayAllAsync(Guid tenantId, int limit, CancellationToken cancellationToken)
    {
        int queued = 0, skipped = 0;
        foreach (var letter in await ListAsync(tenantId, limit, cancellationToken))
        {
            ReplayResult result;
            try
            {
                result = await ReplayAsync(tenantId, letter.Id, allowDuplicate: false, cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                result = ReplayResult.NotReplayable; // something else moved it a moment ago
            }

            db.ChangeTracker.Clear();
            _ = result == ReplayResult.Queued ? queued++ : skipped++;
        }

        return new ReplayAllResult(queued, skipped);
    }
}
