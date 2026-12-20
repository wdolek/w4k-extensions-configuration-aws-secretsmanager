# Implementation plans

Backlog of reviewed, ready-to-pick-up work items for
`W4k.Extensions.Configuration.Aws.SecretsManager`.

Unlike [ADRs](../adr/README.md), which are immutable records of decisions already
made, these documents are **proposals**. A plan is deleted (or marked `Done`)
once implemented, and may be rejected outright.

## How to use these documents

Each plan file groups tasks by category. Every task is self-contained and
states:

- **Why** — the problem, with enough context to judge whether it is worth doing.
- **Where** — exact file (and line, at time of writing — verify before editing).
- **Change** — the concrete edit, usually with before/after code.
- **Tests** — what to add or fix.
- **Risk** — breaking-change classification and anything to watch out for.

Tasks are independent unless a `Depends on` note says otherwise. Do not batch
unrelated tasks into one commit.

## Categories

| File | Scope |
| --- | --- |
| [api-surface.md](api-surface.md) | Public API shape, usability, deprecations. |
| [features.md](features.md) | New capabilities. |

## Versioning notes

- The `3.x` line (`v3.2.0`) is published, targeting `net10.0;net11.0` (see
  [ADR-0018](../adr/0018-target-frameworks-v3.md)), with
  `EnablePackageValidation` against the published `3.x` baseline
  (`PackageValidationBaselineVersion`).
  Any public API removal or signature change needs a major version bump (`4.0.0`),
  plus an entry in `CompatibilitySuppressions.xml` for each intended break
  (generate it via `dotnet pack /p:GenerateCompatibilitySuppressionFile=true`).
- Tasks tagged **`v4`** are breaking and must not ship in `3.x`; wait for `4.0.0`.
- Behavioural changes that do not alter signatures will *not* be caught by
  package validation. Call them out in release notes explicitly.

## Verification

```pwsh
dotnet build W4k.Extensions.Configuration.Aws.SecretsManager.sln
dotnet test tests/W4k.Extensions.Configuration.Aws.SecretsManager.Tests
```

Integration tests hit real AWS and require the `w4ktest@admin` profile; see
`tests/W4k.Extensions.Configuration.Aws.SecretsManager.IntegrationTests/README.md`.
Run them only when a task says to.
