# 0012. One shared clock: the database's

- Status: accepted
- Date: 2026-12-23

## Context

A worker takes a message with a lease: "mine until 12:00:30". The lease, the retry time and the quota
day were all computed from the clock of whichever machine was running the code, and then judged by the
clock of another. A worker running fast by more than the lease saw every live lease as expired. It took
over messages that were still being sent and marked them Unknown, and with `RetryAfterWindow` it would
have sent them again. A test with two workers ten minutes apart reproduced the takeover.

## Decision

`DatabaseClock` is the `TimeProvider` of the API, the worker and the CLI. It reads PostgreSQL's clock
at start-up and every 30 seconds, and counts forward from that reading with the local monotonic timer.

- Every process already depends on the database, so it adds no new service and no new failure mode.
- The monotonic timer ignores changes to the local wall clock, so NTP steps, leap seconds and wrong
  settings have no effect between readings.
- The worker claims nothing until the first reading. The API and CLI don't take leases: the API
  uses the local clock for the moment before its first reading, and the CLI reads the clock once per command.
- If a reading fails, the previous one stays in use. It drifts by milliseconds a minute.

## Alternatives

- **`now()` in the claim query.** Fixes the lease, but not the retry times, quota days and agent
  limits that the application writes, and tests could no longer move time.
- **Require NTP.** Worth having, but then a promise about duplicates rests on every host being set up right.

## Consequences

- Readings differ between machines by up to half a round trip to the database: milliseconds against a
  30-second lease.
- A machine that was suspended can be behind until its next reading, up to 30 seconds. Its leases have
  run out by then in any case, and the reclaim marks such messages Unknown as it does after a crash.
