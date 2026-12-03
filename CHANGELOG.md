# Changelog

All notable changes to the Payzum .NET SDK are documented here.
This project follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.0] — 2026-12-02

### Added
- `PayzumClient` with production and staging environments, an injectable
  `IPayzumTransport`, an injectable sleeper and a per-request timeout that also
  covers reading the body.
- `Payments` (`CreateAsync`, `GetAsync`, `ListAsync` with typed models),
  `Invoices.StatusAsync`, `Currencies` (cached, `FindAsync`) and `Rates`.
- `WebhookVerifier` for the three signature families, with the shared vector
  corpus in `testdata/` and a fixed-time comparison that works on every target
  framework.
- Exact decimal handling in both directions: JSON numbers decode to their raw
  text and `price_amount` is emitted unquoted with every supplied digit.
- Retry policy matching the API: three retryable codes, `Retry-After` honoured
  and clamped, creates never retried without an idempotency key, and a 60-second
  consistency-window floor when one is supplied.
- Multi-target `net8.0` (no dependencies) and `netstandard2.0`
  (System.Text.Json only).
- Conformance runner in `payzum-conformance` covering the same 49 checks as the
  PHP, Go and Ruby SDKs.
