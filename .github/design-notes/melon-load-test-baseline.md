# Melon load-test baseline: 2026-12-06

## Summary

On a disposable single-host Linux fixture, Melon handled 200 registered control connections and 50 simulated listeners for the short mixed run with no unexpected drops or late audio reads. A separate 130-second run at 100 connections completed the first application heartbeat for all clients. The real process restart was the clearest improvement opportunity: 32.257 seconds to the first healthy response and all 100 clients re-registered by 32.584 seconds from the stop signal.

This is a reference run, not a published capacity limit or a remote-playback SLA.

## Fixture and method

- Source: [d05e083](https://github.com/EpsiRho/MelonMediaServer/commit/d05e08350810bf7d4da500cca775d35c63a1375f). .NET 10, MongoDB 7, x86-64 Linux. Server, DB, and load generator shared one cloud worker, with HTTP over loopback. The ephemeral DB, music and accounts were synthetic. Remote access and discovery were off.
- The cloud fixture could not open .NET's local administration socket. A scratch-only startup adapter invoked the normal setup and scan methods in-process; the auth, HTTP, WebSocket, and audio route handlers were unchanged. No production systems or data were used.
- The .NET runner used 15 ordinary account sessions across the simulated devices, eight indexed 256 kb/s MP3 tracks, and distinct device names. It counted a registration only when Melon echoed the name, and answered application-level PING messages.
- The short ladder used 25, 50, 100 and 200 devices. Idle: hold the sockets. Mixed: about a quarter browse, request paced 32 KiB audio ranges, pause and seek. Reconnect wave: close the original sockets and reconnect in a burst without restarting the server.
- A separate SIGTERM stop/start kept the same fixture DB and signing key, with jittered retries from the original clients. Timestamp zero was the stop signal. Recovery was a new device-name acknowledgement, not merely a new TCP connection.
- Range results require HTTP 206, the intended starting offset, and the expected byte count. A late chunk is a successful request whose headers plus body took more than one second. The real restart intentionally interrupted service; zero late *successful* chunks does not mean the outage was inaudible.
- Record registration, search, range and recovery percentiles; failures and expected versus unexpected disconnects; active listeners; total delivered bytes; server and DB RSS/CPU and storage counters. Stop the ladder on failures, missed audio deadlines, or agreed regression thresholds.

## Selected measurements

| Scenario | Devices | Listeners | Window | Range p95 | Result |
|---|---:|---:|---:|---:|---|
| Short mixed | 25 | 6 | 15 s | 5.9 ms | No drops or late reads |
| Short mixed | 50 | 12 | 15 s | 4.9 ms | No drops or late reads |
| Short mixed | 100 | 25 | 15 s | 4.0 ms | No drops or late reads |
| Short mixed | 200 | 50 | 18 s | 4.6 ms | 951 successful range reads; no drops or late reads |
| Mixed heartbeat | 100 | 25 | 130 s | 4.1 ms | 2,925 successful range reads and 100 PING responses; no drops or late reads |

At 200, idle registration reached p95 8.5 ms and the separate no-restart wave reached p95 11.9 ms for reconnect registration. In the actual 100-device restart, every original socket dropped as expected and every device re-registered. The server answered its first healthy identity probe at 32.257 s; the final device registered at 32.584 s. Active listeners received 22,118,400 bytes after the server came back. The eager retry model recorded 1,532 failed connection or playback attempts during the intended outage, not 1,532 lost devices.

## Next benchmark

Run generator and server on separate hosts on a private test network. Use a larger, representative catalog and distinct accounts and sessions, HTTPS, and a minimum ten-minute soak. Measure Windows controller stop/restart and Linux service restart separately, then test direct audio versus server-side transcoding, longer-lived authorization checks, and cold-cache behavior. Vary baseline versus candidate changes on the same machine and dataset. Measure actual audio-buffer behavior in a real client before drawing playback conclusions.

Do not run this matrix against a live library. This note records the method and observations; publishing a maintained harness is separate work.
