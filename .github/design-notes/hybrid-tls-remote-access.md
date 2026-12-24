# Design proposal: Hybrid TLS for one-click remote access

Status: draft for review, not an implementation or a claim of post-quantum compliance.

## Decision

Keep the existing one-click remote-access flow on Windows, macOS, and Linux. Where the platform TLS stack and client both support it, negotiate TLS 1.3 with hybrid `X25519MLKEM768` without any extra user steps. Otherwise keep the current, certificate-validated classical HTTPS path. No changes to IPv6 discovery, UPnP, endpoint selection, certificate provisioning, or the remote-access toggle. Caddy remains an optional alternative for deployments that need a reverse proxy, not a Melon dependency.

Hybrid key exchange and server identity are separate. Hybrid TLS can help protect new sessions against later decryption of captured traffic; it does not upgrade the certificate's signature, protect traffic captured before the upgrade, or prove the whole connection is post-quantum authenticated. The [December 2026 statement](https://openai.com/index/joint-statement-recent-advances-cryptography/) did not identify affected algorithms or parameters, and is not a basis for treating all RSA or ECC deployments as broken. No emergency certificate or token rotation is proposed here.

## Platform baseline

| Server platform | What we know | What to validate |
| --- | --- | --- |
| Linux | Kestrel's TLS uses the host OpenSSL. OpenSSL 3.5+ includes the hybrid group by default; Debian 13 and Ubuntu 26.04 ship 3.5, while Debian 12 and Ubuntu 24.04 ship 3.0. A self-contained Melon build does not update system OpenSSL. | Test the shipped Melon bundle on both generations; verify the library actually loaded and the group negotiated. Expect classical compatibility on both and hybrid only on eligible installations. |
| Windows | Kestrel uses Schannel. Microsoft documents hybrid groups on qualifying builds but disabled by default. A direct Windows Melon test negotiated classical X25519; a hybrid-only client did not connect. | On supported builds, test default and explicitly enabled policy in a test environment. Verify the runtime's actual behavior. Do not change machine-wide TLS policy from Melon or its installer. |
| macOS | Apple's Network.framework supports hybrid TLS on macOS 26. Melon's .NET 10 server cannot use its client-only Network.framework path for inbound TLS. .NET 11 source allows eligible inbound connections with a certificate context to use Network.framework, but that does not establish hybrid negotiation in Melon. | Compare the shipped .NET 10 bundle with an isolated .NET 11 prototype on macOS 26+. Verify the backend and actual handshake, using Melon's real certificate provisioning path. Retain existing macOS support if the prototype isn't ready. |

## Work plan

1. **Measure before changing defaults.** Add an integration harness for the actual Melon HTTPS listener with a trusted test certificate and real hostname checks. Run a client that offers only `X25519MLKEM768`, one that offers only classical groups, and a normal client that offers both. Record TLS version and negotiated group (not just cipher suite), OS build, runtime, and provider version/policy. Include an unsupported-platform case that must keep serving classical HTTPS. Check clean first connection rather than relying on session resumption.
2. **Validate Linux first**, then run the Windows build/policy matrix and the macOS .NET 11 spike. If the existing platform defaults already negotiate hybrid, prefer tests and documentation to a runtime override. Treat a runtime upgrade as a separate decision with packaging and regression checks.
3. **Exercise the user flow.** Start from a fresh install and an upgrade. Toggle remote access on and off; verify discovery, IPv6 and IPv4/UPnP where applicable, and connection from outside the LAN. Smoke-test sign-in, streaming and range/seek requests, and the control WebSocket including reconnect. Include current and older supported Galia and Watermelon clients. Check timeouts and fallback on home-router paths; hybrid handshakes are larger. Never silently fall back to plaintext or skip certificate validation.
4. **Document what actually works.** Publish a tested matrix and describe negotiation as automatic, not universal. If useful, surface the negotiated mode in diagnostics where it can be verified, not as another setup step. Keep certificate authentication migration separate from this rollout.

## Acceptance criteria

- [ ] No new setup steps, proxy requirement, port changes, or global OS policy changes.
- [ ] Hybrid-only TLS succeeds on every platform/build advertised as hybrid-capable; the negotiated group is verified.
- [ ] Classical TLS and the existing remote-access flow still work on every currently supported platform and client.
- [ ] Real-client sign-in, playback, and WebSocket smoke tests pass on hybrid and classical paths where applicable.
- [ ] Docs distinguish confirmed support, OS/runtime prerequisites, and untested configurations.

## Out of scope

Implementing cryptographic primitives, changing JWT signing or password hashing, requiring hybrid or PQ-only TLS, migrating certificate signatures, bundling a reverse proxy, or dropping an OS/client. Caddy guidance can be documented separately for users who already need a proxy.

## References

- [Microsoft: .NET TLS providers](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-troubleshooting)
- [Microsoft: Schannel supported groups](https://learn.microsoft.com/en-us/windows/win32/secauthn/tls-supported-groups-in-windows-11-24h2-and-later)
- [OpenSSL: TLS group defaults](https://docs.openssl.org/3.6/man3/SSL_CONF_cmd/) · [Debian 13](https://packages.debian.org/trixie/openssl) · [Ubuntu package versions](https://ubuntu.com/security/notices/USN-9466-1)
- [Apple: hybrid TLS](https://support.apple.com/en-gb/122756) · [.NET 10 libraries](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/libraries) · [.NET 11 macOS TLS source](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Net.Security/src/System/Net/Security/SslStreamPal.OSX.cs#L440-L457)
