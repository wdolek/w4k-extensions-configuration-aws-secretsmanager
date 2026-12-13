# 19. Provider disposal stops its watcher

- Status: Accepted
- Date: 2026-11

## Context

[ADR-0007](0007-refresh-via-pluggable-watcher.md) made refresh an opt-in
`IConfigurationWatcher`, started by the provider after a successful initial
load, and noted that "the configuration system does not dispose sources, so
long-lived hosts keep the timer for the process lifetime".

That holds for sources, not for providers: `ConfigurationRoot.Dispose()` and
`ConfigurationManager.Dispose()` dispose every provider implementing
`IDisposable`, and a host disposes the configuration it owns together with its
service provider. Because `SecretsManagerConfigurationProvider` was not
`IDisposable`, disposing a configuration root left the polling timer running:

- Short-lived hosts or integration tests building a host per test leaked one
  running timer per configuration root, keeping the provider, AWS client,
  logger factory and loaded secrets reachable.
- Subsequent timer ticks called an AWS client or logger factory the host had
  already disposed; without `OnReloadException`, the exception escaped on a
  timer thread and terminated the process.

## Decision

- **`SecretsManagerConfigurationProvider` implements `IDisposable`.** Disposing
  the provider cancels any in-flight secret fetch and releases its watcher.
- **Ownership follows who created the watcher, tracked internally on the
  source and encapsulated in `WatcherLifetime`:**

  | Configured via | Owner | On provider disposal |
  | --- | --- | --- |
  | `WithPollingWatcher(...)` | library | stopped (if started) and disposed |
  | `WithConfigurationWatcher(...)` / `ConfigurationWatcher` | caller | stopped (if started), not disposed |

  `WithPollingWatcher(...)` continues to populate
  `SecretsManagerConfigurationSource.ConfigurationWatcher` while recording
  internal ownership on the source; assigning `ConfigurationWatcher` directly
  clears library ownership, so the last configuration wins. The provider
  captures the watcher and its ownership at construction so later source
  mutations do not affect existing providers
  ([ADR-0012](0012-snapshot-key-transformers-at-build-time.md)).
- **Modest disposal contract:**
  - Disposal is final and idempotent. It does not wait for in-flight loads or
    reloads; already-running work may finish, publish data and deliver
    notifications.
  - `WatcherLifetime` starts the watcher at most once and allows retry after a
    failed startup. Lock scopes cover state transitions only, never external
    watcher calls. If startup overlaps disposal, cleanup is deferred until
    startup completes so no watcher remains running and cleanup runs once.
  - A cancel-only `CancellationTokenSource` cancels in-flight fetches before
    stopping the watcher, unblocking custom watchers whose `StopWatching()`
    joins an active reload worker.
- **Post-disposal and in-flight outcome handling:**
  - After disposal, `Reload()` is a silent no-op. An in-flight `Reload()`
    discards a fetched secret if the provider was disposed before processing,
    and suppresses `OperationCanceledException` caused by disposal cancellation;
    other exceptions continue through normal reload error handling rather than
    being silently hidden.
  - `Load()` after disposal throws `ObjectDisposedException`. An in-flight
    `Load()` is not special-cased beyond cancelling its fetch token (which flows
    through normal load error handling) and skipping watcher startup once the
    provider is disposed.
- **`SecretsManagerPollingWatcher` serializes lifecycle operations.**
  `StartWatching`, `StopWatching`, `Dispose`, `DisposeAsync` and timer
  rescheduling synchronize on an internal lock; `StartWatching` after disposal
  throws `ObjectDisposedException`.

## Consequences

- Disposing a configuration root or host stops polling and disposes
  library-created timers.
- Public API addition is limited to `IDisposable` / `Dispose()` on
  `SecretsManagerConfigurationProvider`; `IConfigurationWatcher`,
  `ConfigurationWatcher` getter behaviour and builder overloads are unchanged.
- Behavioural changes for release notes: refresh stops when the configuration
  root is disposed, and caller-supplied watchers now receive `StopWatching()`
  on provider disposal.
- `IConfigurationRoot.Reload()` with a configured watcher no longer fails with
  "already started".
