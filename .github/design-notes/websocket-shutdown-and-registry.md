# Melon WebSocket lifecycle: shutdown first, registry second

## Decision

Fix restart downtime before redesigning the connection registry. Keep the changes separable so uptime improvements can be measured with the existing registry and any scaling refactor can be justified by a profile.

## Evidence and uncertainty

A 100-device fully loaded synthetic stop/start on Linux reached its first healthy identity response 32.257 s after SIGTERM. All 100 clients re-registered by 32.584 s, and audio traffic resumed. A same-process reconnect wave was much faster. A separate 130-second mixed run handled 100 sockets and 25 listeners, including every first application heartbeat, without a drop. These results were collected on a single-host cloud fixture, not on the Windows controller or a real WAN.

On [the measured commit](https://github.com/EpsiRho/MelonMediaServer/blob/d05e08350810bf7d4da500cca775d35c63a1375f/Code/Melon/LocalClasses/StreamManager.cs), the socket read uses an uncancelled token and the request waits for the read/management tasks. The observed timing is consistent with [.NET's default 30-second shutdown grace period](https://learn.microsoft.com/aspnet/core/fundamentals/host/generic-host#shutdown-timeout), but the test did not isolate the exact component consuming it. Instrument the old process before attributing the full delay to WebSockets.

## Phase 1: drain on shutdown

1. Measure stop requested, no more upgrades, close started, last old socket exited, old process exited, new listener healthy, and client registration restored. Compare no clients, idle sockets, and mixed playback.
2. Route both host shutdown and controller restart through an idempotent drain. Stop admitting upgrades once it starts. Snapshot active connections once, send a normal going-away signal with a short explicit socket drain budget, and settle or cancel each read and heartbeat task. Abort only stragglers. Keep the existing serialized writes per socket; do not block an application lifetime callback waiting on clients.
3. Keep the socket budget independent of library scans, in-flight writes, and database cleanup. Do not lower the entire host shutdown timeout as a substitute for draining sockets.
4. On clients, use bounded exponential backoff with jitter. Reuse a valid session and re-register the same device before reporting that remote control is ready. Keep local playback independent of the control socket where possible. Pause recovery and prompt for sign-in if the session was revoked; do not rescue revoked sessions through reconnect.

First pass acceptance: no idle socket can hold shutdown past its own drain budget; responsive clients receive a clean close; a deliberately unresponsive client cannot delay its peers; no live or stale device entries remain after stop. Repeat three comparable stop/start trials with 100 clients on Linux service shutdown and Windows controller restart. Report the distributions and run-time safety checks before choosing a hard end-to-end target.

## Phase 2: profile the registry, then index if needed

Each connection's periodic manager currently copies and scans the connection list for its membership check. N timers doing up to N work each makes aggregate registry work roughly quadratic per interval. Device registration and watcher lookup also scan snapshots. These are source-level observations, not measured bottlenecks at 200 devices.

- Give the registry an index by stable connection ID, a device-name ownership index, and a watcher index by target device. Maintain current name uniqueness and same-user replacement behavior, and apply private/public visibility on reads and subscriptions. A device-name lookup is not permission to expose it.
- Update indexes atomically for register, replace, revoke, visibility change, unsubscribe and close. Remove conditionally by ID or generation so a late close from an old socket cannot remove the replacement. Take locks only around registry mutations, never during network I/O.
- Use one cancellable heartbeat scheduler with an approximately linear pass over active entries. Bound concurrent sends, keep per-socket ordering, and avoid blocking a pass on a slow client. Add a deadline queue or timing wheel only if profiling warrants it.
- Keep logout invalidation, current protocol replies and legacy client compatibility. No distributed registry is needed for the current single-server design.

Measure allocations, time in the registry lock, heartbeat scheduling lag, DB checks/second, fan-out to multiple watchers, and p95/p99 registration and reconnect at 200, 500 and 1,000 on an isolated host pair. Use unique sessions and soak past cache refresh and heartbeat intervals. Include races between same-user re-registration and old connection cleanup, simultaneous same-name registration by different users, private device access, session revocation, and nonresponsive watchers. Ship the registry change only if it improves the measured bottleneck without weakening these invariants.
