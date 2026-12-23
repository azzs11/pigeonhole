# 0011. Replaying dead letters, and what a dead letter means

- Status: accepted
- Date: 2026-12-23

## Context

Delivery gives up on some messages: a provider rejected them, or every attempt failed. Once the
cause is fixed an operator needs to send them. Until now that meant a new request with a new
`Idempotency-Key`, which loses the timeline and needs the original body.

Designing the replay showed two gaps in how an uncertain attempt was remembered:

- After an Unknown outcome on a provider that deduplicates, the retry is pinned to that provider
  ([ADR 0004](0004-delivery-outcomes-and-unknown-state.md)). If the retry then failed with a
  Transient error, the pin was dropped, and the next attempt could fail over and send a second copy.
  The same could happen if the pinned provider was removed from the configuration.
- Such a message could end as a dead letter, which reads as "not sent" when it may have been.

## Decision

- **The pin survives Transient failures.** A pinned provider that is no longer configured is a
  Transient failure too, never a reason to use another one.
- **A dead letter was not sent.** `Message.MayHaveBeenSent` is true from an Unknown outcome until a
  provider confirms the message. When attempts run out, or a provider rejects a retry, such a
  message ends as Unknown. A provider event can still settle Unknown; it could not settle a dead
  letter.
- **Replay moves DeadLettered back to Accepted** on the same message and outbox row, with a fresh set
  of attempts. The Message-ID and the timeline stay. The worker still checks for a paused
  tenant and suppressed recipients. Quota is not charged again, as with any other retry.
- **A possible duplicate needs consent.** A message that may have been sent, including one parked in
  Unknown, is replayed only one at a time with `--allow-duplicate`. `--all` leaves them alone.
- **Only the CLI can replay.** It is an operator's decision, so there is no API endpoint for it.

## Consequences

- DeadLettered is no longer terminal in the state machine; its only way out is the queue.
- If a deduplicating provider stays down after an Unknown outcome, the message waits in Unknown
  instead of reaching the recipient through a backup. That is the promise working as intended.
- Dead letters written before this change may include some that were in fact sent. Their history
  shows it, so replay asks for consent for those as well.
