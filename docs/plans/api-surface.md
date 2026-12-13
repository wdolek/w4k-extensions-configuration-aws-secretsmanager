# API surface

Public API shape, usability and deprecations. Read
[ADR-0011](../adr/0011-target-frameworks-and-api-compatibility.md) before
touching anything public.

---

## A4. Decouple `ISecretProcessor` from the configuration source

**Status:** open · **Breaking:** yes · **Tag:** `v4` · **Effort:** M

### Why

`ISecretProcessor.GetConfigurationData(SecretsManagerConfigurationSource source, string secretString)`
hands a custom processor the AWS client, the timeout, the exception callbacks
and the logger factory — none of which it needs. Worse, per
[ADR-0005](../adr/0005-configuration-key-transformers.md), a custom processor is
*silently responsible* for applying `KeyTransformers` and honouring
`ConfigurationKeyPrefix`. Nothing in the signature communicates that, and
nothing enforces it, so every third-party processor gets it wrong at least once
and the symptom is "my `__` keys stopped working".

### Change

Move prefix and transformer application out of the processor and into the
provider, so the semantics are guaranteed regardless of processor:

1. Narrow the contract:

   ```csharp
   public interface ISecretProcessor
   {
       IEnumerable<KeyValuePair<string, string?>> GetConfigurationData(
           SecretProcessingContext context,
           string secretString);
   }

   public readonly struct SecretProcessingContext
   {
       public string SecretName { get; }   // only needed for error messages
   }
   ```

   Raw-byte payload support (for example, extending `SecretProcessingContext`
   with `ReadOnlyMemory<byte>` for non-UTF-8 `SecretBinary` payloads per
   [ADR-0014](../adr/0014-binary-secrets-must-be-valid-utf8.md)) can ride along
   with this contract change in `4.0.0` if needed.

2. `SecretProcessor<T>` keeps composing `ISecretStringParser<T>` +
   `IConfigurationTokenizer<T>`, but no longer touches transformers.

3. The provider builds the dictionary: tokenize → apply
   `ConfigurationKeyPrefix` → apply `KeyTransformers` in order → write into an
   `OrdinalIgnoreCase` dictionary. Keep the existing last-write-wins collision
   behaviour from ADR-0005.

4. Add an ADR superseding the relevant part of ADR-0005, recording that
   transformer application moved from the processor to the provider.

### Risk

Breaks any consumer with a custom `ISecretProcessor`. Likely a very small
population, and the migration is mechanical (delete the transformer loop). The
built-in JSON and plain-text paths are unaffected from the outside.

### Tests

- `tests/.../SecretProcessorShould.cs` — rework for the new contract.
- Add a test with a custom processor proving transformers are applied *without*
  the processor doing anything.

---

## A6. Remove deprecated `W4KSM0001` convenience overloads

**Status:** open · **Breaking:** yes · **Tag:** `v4` · **Effort:** S

### Why

`ConfigurationBuilderExtensions` carries seven `[Obsolete(DiagnosticId = "W4KSM0001")]`
`AddSecretsManager` convenience overloads — four taking a positional `bool isOptional`
and three taking positional `configurationKeyPrefix` / `IAmazonSecretsManager`
parameters. All seven are already obsoleted in `2.x`/`3.x` and fully expressible
through the fluent builder callback (`WithSecretsManager`, `WithConfigurationKeyPrefix`,
`OnLoadException`, `OnReloadException`) or `SetSecretsManagerClient`.

Removing both groups together in `4.0.0` gives consumers a single migration wave
and avoids combinatorial overload growth whenever a new configuration option is
added.

### Where

`src/.../ConfigurationBuilderExtensions.cs`

### Change

**Keep** (4):

- `AddSecretsManager(IConfigurationBuilder, Action<SecretsManagerConfigurationSource>)` — raw escape hatch
- `AddSecretsManager(IConfigurationBuilder, string, Action<SecretsManagerConfigurationBuilder>)` — the core overload
- `AddSecretsManager(IConfigurationManager, string, Action<IConfiguration, SecretsManagerConfigurationBuilder>)`
- `AddSecretsManager(IConfigurationBuilder, string)` — trivial mandatory case

**Remove** all seven `[Obsolete(DiagnosticId = "W4KSM0001")]` overloads together in `4.0.0`:

| Removed overload | Fluent equivalent |
| --- | --- |
| `(builder, name, prefix)` | `AddSecretsManager(name, source => source.WithConfigurationKeyPrefix(prefix))` |
| `(builder, name, isOptional)` | `AddSecretsManager(name, source => source.OnLoadException(ctx => ctx.Ignore = true).OnReloadException(ctx => ctx.Ignore = true))` |
| `(builder, name, prefix, isOptional)` | `AddSecretsManager(name, source => source.WithConfigurationKeyPrefix(prefix).OnLoadException(ctx => ctx.Ignore = true).OnReloadException(ctx => ctx.Ignore = true))` |
| `(builder, client, name)` | `AddSecretsManager(name, source => source.WithSecretsManager(client))` — or `SetSecretsManagerClient` for a default client |
| `(builder, client, name, prefix)` | `AddSecretsManager(name, source => source.WithSecretsManager(client).WithConfigurationKeyPrefix(prefix))` |
| `(builder, client, name, isOptional)` | `AddSecretsManager(name, source => source.WithSecretsManager(client).OnLoadException(ctx => ctx.Ignore = true).OnReloadException(ctx => ctx.Ignore = true))` |
| `(builder, client, name, prefix, isOptional)` | `AddSecretsManager(name, source => source.WithSecretsManager(client).WithConfigurationKeyPrefix(prefix).OnLoadException(ctx => ctx.Ignore = true).OnReloadException(ctx => ctx.Ignore = true))` |

Removal requires a `4.0.0` major bump and `CompatibilitySuppressions.xml`
entries for the removed public methods; see the versioning notes in
[README.md](README.md).

### Tests

Delete any remaining tests that exist solely to cover the removed `W4KSM0001`
overloads (the fluent overloads already exercise the underlying implementation),
and remove any `W4KSM0001` suppressions if present.

### Risk

Breaking for consumers still calling the deprecated positional overloads.
Migration is mechanical (table above), and `W4KSM0001` deprecation messages
already point to the fluent equivalents.
