# Features

New capabilities, ordered by value-to-effort. All are additive and shippable in
a 3.x minor unless noted.

---

## F2. Externally triggered reload

**Status:** open · **Breaking:** no · **Effort:** S · **Priority:** high

### Why

[ADR-0007](../adr/0007-refresh-via-pluggable-watcher.md) declines refresh by
default because every `GetSecretValue` is billed — polling costs money forever,
whether or not the secret changed. The cost-free alternative is reacting to
rotation events (EventBridge `AWS API Call via CloudTrail` /
`SecretRotationSucceeded`, or an SNS/SQS fan-out), but consumers cannot wire
that up today: `IConfigurationWatcher` has no "reload now" handle, and
`ISecretsManagerConfigurationProvider.Reload()` is only reachable by digging
through `IConfigurationRoot.Providers`.

This directly serves the ADR's own stated concern, so it needs no reversal of
that decision.

### Change

Ship a watcher that holds the provider reference and exposes a trigger:

```csharp
public sealed class ManualConfigurationWatcher : IConfigurationWatcher
{
    public void StartWatching(ISecretsManagerConfigurationProvider provider);
    public void StopWatching();

    /// <summary>Triggers reload. No-op if watching has not started or has stopped.</summary>
    public void RequestReload();
}
```

Notes:

- `RequestReload()` must be safe to call from any thread and before
  `StartWatching` (no-op — the initial load has not succeeded yet, matching the
  existing rule that watching starts only after a successful load).
- **Disposal semantics ([ADR-0019](../adr/0019-provider-disposal-stops-its-watcher.md)):**
  disposing a configuration root calls `StopWatching()` on caller-owned
  watchers. `StopWatching()` must clear the provider reference thread-safely
  so that `RequestReload()` after provider disposal is a no-op and the watcher
  does not keep a disposed provider rooted in memory.
- **Design question to settle:** single-provider vs multi-provider binding —
  whether `ManualConfigurationWatcher` binds to one provider (throwing if
  `StartWatching` is called twice, like `SecretsManagerPollingWatcher`) or tracks
  a collection of providers so a single watcher instance in DI can trigger
  reloads across multiple secrets.
- It must **not** swallow exceptions from `Reload()`, consistent with the
  polling watcher. Callers handle failures via `OnReloadException`.
- The instance is created by the consumer, so they keep the reference and can
  register it in DI to call from a message handler.

Builder shortcut:

```csharp
public SecretsManagerConfigurationBuilder WithManualWatcher(ManualConfigurationWatcher watcher);
```

### Tests

- `RequestReload()` before `StartWatching` is a no-op.
- After `StartWatching`, it calls `Reload()` exactly once per invocation.
- After `StopWatching()` (including via provider disposal), `RequestReload()` is a no-op.
- Concurrent `StartWatching` / `StopWatching` / `RequestReload` calls are thread-safe.
- Exceptions propagate to the caller.

### Docs

README "Refreshing secrets" — present it as the cost-free alternative to
polling, with a short SQS handler example.

---

## F11. Native AOT and trimming support

**Status:** open · **Breaking:** no (additive) · **Effort:** S · **Priority:** medium (shippable in `3.x`, e.g. `3.2.0`)

### Why

`.NET 10`/`11` consumers (especially AWS Lambda Native AOT) benefit from trim- and AOT-annotated libraries. [ADR-0011](../adr/0011-target-frameworks-and-api-compatibility.md) originally deferred `IsTrimmable`/`IsAotCompatible` because older AWS SDK versions were not trim-friendly; the library now targets `AWSSDK.SecretsManager` `4.x` and `net10.0;net11.0`.

### Investigation findings (2026-12)

- **`W4k.Extensions.Configuration.Aws.SecretsManager`:** rebuilding `--no-incremental -c Release -p:IsAotCompatible=true` across `net10.0` and `net11.0` produced **0 warnings, 0 errors**; `dotnet pack --no-build -c Release -p:IsAotCompatible=true` passed `EnablePackageValidation` against baseline `3.0.0`. The library uses `JsonDocument`/`JsonElement`, `[LoggerMessage]` source generation, and `Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()` (no dynamic code or reflection-based serialization).
- **`Microsoft.Extensions.Configuration` (`11.0.0`) & `Microsoft.Extensions.Logging.Abstractions` (`11.0.0`):** both carry `IsTrimmable=True` and `IsAotCompatible=True` (0 `RequiresUnreferencedCode`, 0 `RequiresDynamicCode`).
- **`AWSSDK.SecretsManager` (`4.0.3.1`, `lib/net8.0`):** carries `[AssemblyMetadata("IsTrimmable", "True")]` (not `IsAotCompatible`), 0 `RequiresUnreferencedCode`, 0 `RequiresDynamicCode`.
- **`AWSSDK.Core` (`4.0.3.3`, `lib/net8.0`):** carries `[AssemblyMetadata("IsTrimmable", "True")]` (not `IsAotCompatible`), 0 `RequiresDynamicCode`, and 15 `RequiresUnreferencedCode` attributes (`Document.FromObject`/`Copy`, `ClientContext`, `ServiceClientHelpers`/`SigninServiceClientHelpers`/`SSOServiceClientHelpers` — none called directly by this library).

### Where

- `src/W4k.Extensions.Configuration.Aws.SecretsManager/W4k.Extensions.Configuration.Aws.SecretsManager.csproj`
- `docs/adr/0011-target-frameworks-and-api-compatibility.md` (append amendment note)

### Change

- Add `<IsAotCompatible>true</IsAotCompatible>` (implies `IsTrimmable=true` and enables trim/AOT/single-file analyzers in build).
- Append an amendment note to ADR-0011 recording the reassessment against `AWSSDK.SecretsManager` `4.x`.

### Verification / Open check before implementing

- Run an end-to-end `dotnet publish -p:PublishAot=true` smoke test on a minimal consumer app using `AddSecretsManager` + `AmazonSecretsManagerClient` (not yet verified offline) to check for any link-time `AWSSDK.Core` warnings and document any credential-chain caveats (e.g., IAM role / env vars vs SSO) in `README.md` if applicable.
- Run unit tests and `dotnet pack` to confirm `EnablePackageValidation` stays green.

---

## F10. Multi-secret discovery (prefix / tag filtering)

**Status:** open · **Breaking:** no (additive) · **Effort:** L · **Priority:** low / exploratory

### Why

Some workloads split configuration across multiple AWS Secrets Manager entries
(by service, environment, or secret rotation boundary) rather than grouping
keys into a single JSON secret. Consumers coming from
`Kralizek.Extensions.Configuration.AWSSecretsManager` or AWS SSM Parameter Store
often expect prefix- or tag-based discovery instead of registering each secret
explicitly by name.

### Impact & Constraints

- **Major model shift:** today's architecture assumes 1 configuration source =
  1 secret (`SecretsManagerConfigurationSource.SecretName` →
  `SecretsManagerConfigurationProvider`). Discovery requires either generating
  one source/provider per discovered secret or introducing a multi-secret
  provider with its own change-tracking and lifetime rules.
- **IAM permissions:** requires `secretsmanager:ListSecrets` (and optionally
  `secretsmanager:BatchGetSecretValue` to reduce API call count for up to 20
  secrets per batch, subject to same-region and `VersionStage`-only constraints).
  Existing deployments only grant `secretsmanager:GetSecretValue`, so discovery
  must remain strictly **opt-in** and document the additional IAM permissions.
- **Key-prefix mapping:** needs clear, predictable rules for mapping discovered
  secret names (which often contain `/` paths) into configuration key prefixes,
  along with key-transformer interaction.
- **Partial failure routing:** listing or batch-fetching multiple secrets can
  fail per secret (e.g. `AccessDeniedException` or `DecryptionFailure` on one
  entry). Error routing to `OnLoadException` / `OnReloadException` must make it
  clear which secret failed.
- **Reload semantics:** needs an explicit decision on whether reloads only
  refresh secrets discovered at startup or re-run `ListSecrets` to pick up newly
  added or deleted secrets.
- **Billing impact:** `ListSecrets` and per-secret `GetSecretValue` /
  `BatchGetSecretValue` calls are billed per API request, especially when
  combined with polling watchers; needs an ADR before implementation.

---

## Out of scope (recorded so we stop re-litigating)

- **YAML** — needs YamlDotNet, which conflicts with
  [ADR-0002](../adr/0002-minimal-dependency-footprint.md)'s
  no-additional-dependencies stance. If real demand appears, ship a companion
  package (e.g. `W4k.Extensions.Configuration.Aws.SecretsManager.Yaml`)
  implementing the same processor contracts.
- **XML** — in-box via `System.Xml`, but little demand for XML secrets;
  revisit if asked for.
