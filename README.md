# SchemaStride

**Deterministic database evolution for modular applications.**

SchemaStride is a .NET 10 library for registering migrations owned by application modules, validating their dependencies, creating deterministic previews, and applying them to PostgreSQL with durable history and a database-wide advisory lock.

The central boundary is: **SchemaStride owns the migration process; consuming modules own their migration definitions and database structures.**

> **Release status:** `1.0.0-rc.6` adds independently composed migration targets, named database providers and deterministic multi-target operations. It remains a release candidate; evaluate recovery and operational controls before unattended production use.

## Introduction

SchemaStride currently supports independently registered modules, immutable SQL/programmatic definitions, deterministic dependency ordering, SHA-256 integrity checks, read-only previews, per-migration PostgreSQL transactions, nontransactional migrations, durable attempt/applied history, and PostgreSQL advisory locking.

It targets `net10.0` and currently includes the PostgreSQL provider. It is not an ORM, schema-diff generator, SQL sandbox, backup system, distributed transaction coordinator, or database provisioning tool. Downgrades, automatic rollback, baselining, module-owned separate history stores, target-version constraints, and cross-database dependencies are not implemented in this release.

## Package architecture

| Package | Responsibility | Install when |
|---|---|---|
| `SchemaStride.Abstractions` | Migration, module, target, history, provider, and execution contracts; no Npgsql dependency. | Authoring a provider or module that needs public contracts only. |
| `SchemaStride.Core` | Registry, checksums, graph validation/planning, and execution coordination. | Building a consumer or provider without the aggregate. |
| `SchemaStride.PostgreSql` | Npgsql sessions, advisory locking, PostgreSQL history, and DI provider registration. | Using PostgreSQL. |
| `SchemaStride.DependencyInjection` | Standard DI and explicit startup migration integration. | Using `IServiceCollection`. |
| `SchemaStride` | Dependency-only convenience package for Core, PostgreSql, and DependencyInjection. | Standard PostgreSQL application use. |

No ORM or other owner-built library is a mandatory dependency. Package versions are independently publishable in principle; this release uses `1.0.0-rc.6` for all five runtime packages.

## Getting started

Prerequisites: .NET 10 SDK and PostgreSQL 15 or later. For a local-only feed, build the packages as described under [Development and release](#development-and-release).

Install the aggregate package and PostgreSQL provider:

```powershell
dotnet add package SchemaStride --version 1.0.0-rc.6
```

The aggregate package already brings in PostgreSQL and DI integration. Configure a local feed:

```powershell
$feed = (Resolve-Path ..\packages\SchemaStride).Path
dotnet nuget add source $feed --name SchemaStrideLocal
```

### Dependency injection

```csharp
using SchemaStride;
using SchemaStride.DependencyInjection;
using SchemaStride.PostgreSql;

services.AddSchemaStride(options =>
{
    options.LockTimeout = TimeSpan.FromSeconds(60);
    options.CommandTimeoutSeconds = 300;
    options.HistorySchema = "schemastride";
});
services.AddSchemaStridePostgreSql(connectionString);
services.AddMigrationProvider<IdentityMigrations>();

var app = services.BuildServiceProvider();
var result = await app.MigrateDatabaseAsync(new MigrationTarget("Primary"), cancellationToken);
if (!result.Succeeded)
    throw new InvalidOperationException(result.Failure);
```

Construct a provider and engine directly when DI is not desired:

```csharp
var registry = new MigrationRegistry();
registry.Register(new IdentityMigrations());
var database = new PostgreSqlMigrationDatabaseProvider(connectionString);
var engine = new MigrationEngine(registry, database);
var preview = await engine.PlanAsync(new MigrationTarget("Primary"), cancellationToken);
var result = await engine.MigrateAsync(new MigrationTarget("Primary"), cancellationToken);
```

`PlanAsync`, `GetStatusAsync`, `GetHistoryAsync`, and `GetExecutionAttemptsAsync` do not initialize history tables. `MigrateAsync` takes the PostgreSQL lock, initializes the default history infrastructure, rereads history, validates the graph, and executes the current full pending plan. Startup migration is explicit; service registration does not contact the database.

## Migration authorship

Identity is the case-sensitive ordinal pair `(ModuleId, MigrationId)`. IDs are restricted to ASCII letters, digits, dot, underscore, and hyphen. Module versions are positive integers and must be unique within a module. Package versions are informational and do not determine migration order.

Definitions and modules are immutable snapshots. Versions order migrations in a module, and SchemaStride adds the sequential dependency edges. Gaps are permitted; a new unapplied migration cannot be inserted below the module's applied version frontier.

### SQL, files, and embedded resources

Direct SQL:

```csharp
var createUsers = new MigrationDefinition(
    new MigrationIdentity("Example.Identity", "CreateUsers"),
    version: 1,
    description: "Create identity users",
    executableContent: "CREATE TABLE identity.users (id bigint PRIMARY KEY);");
```

SQL is normalized to LF line endings and encoded as UTF-8 for SHA-256. `MigrationContent.ReadSqlFile(path)` captures file contents into the definition; execution uses that captured string, not a later file read. Embedded resources are loaded explicitly:

```csharp
var sql = MigrationContent.ReadEmbeddedSql(
    typeof(IdentityMigrations).Assembly,
    "Example.Identity.Migrations.0001_CreateUsers.sql");
```

Embed SQL in a module package:

```xml
<ItemGroup>
  <EmbeddedResource Include="Migrations\*.sql" />
</ItemGroup>
```

Resource names are case-sensitive and must resolve exactly once. No directory scanning is performed.

### Programmatic migrations

```csharp
var migration = new MigrationDefinition(
    new MigrationIdentity("Example.Identity", "SeedReferenceData"),
    2,
    "Insert reference rows",
    executableContent: "",
    kind: MigrationKind.Programmatic,
    executableFingerprint: "seed-reference-data:v1:sha256:0123456789abcdef",
    programmaticMigration: async context =>
    {
        await context.ExecuteAsync("INSERT INTO identity.reference_data (code) VALUES ('active')");
    });
```

The fingerprint must be supplied by the module author and must change when executable behavior changes. The engine owns the connection and transaction; migration code must not dispose them or commit/rollback. A checksum cannot prove arbitrary C# behavior or detect changed external dependencies. Programmatic delegates receive a transaction only for transactional migrations.

The checksum covers the identity, version, kind, execution mode, normalized SQL or programmatic fingerprint, provider/capability requirements, and canonically ordered dependencies. It deliberately excludes package version, description, timestamps, and runtime state. Package release updates therefore do not alter an unchanged migration's checksum.

Transactional execution is the default. SQL must not issue transaction-control statements or otherwise interfere with the engine-owned transaction. Nontransactional execution is explicit; for example, PostgreSQL `CREATE INDEX CONCURRENTLY` must use `MigrationExecutionMode.NonTransactional`. A failed nontransactional migration may have partial effects and requires manual database investigation; it is not retried automatically.

## Independently packaged modules

A migration module references `SchemaStride.Abstractions` for provider contracts and `SchemaStride.Core` for embedded-resource helpers. Its `IMigrationProvider` returns one or more `MigrationModule` instances. Consumers register package providers explicitly with `AddMigrationProvider<TProvider>()`; application-directory scanning is not used.

Cross-module dependency:

```csharp
var identityUsers = new MigrationIdentity("Example.Identity", "CreateUsers");
var accounts = new MigrationDefinition(
    new MigrationIdentity("Example.Wallet", "CreateAccounts"),
    1,
    "Create wallet accounts",
    "CREATE TABLE wallet.accounts (owner_id bigint REFERENCES identity.users(id));",
    dependencies: [new MigrationDependency(identityUsers)]);
```

Build a migration library as a NuGet package using its ordinary class-library project and embedded resources. On subsequent releases, retain every previously issued migration's identity, version, executable content, dependencies, and execution-affecting metadata. The current sample providers demonstrate embedded SQL and cross-module dependencies; the fresh consumer check is recorded in the completion report.

## Planning and execution

Planning validates all registered definitions, provider requirements, dependencies, current checksums, graph cycles, and unresolved execution attempts. `MigrationPlan.CanExecute` and `MigrationStatus.CanExecute` are false when validation errors or recovery blockers exist. Each blocker includes the migration identity, attempt ID, outcome, execution mode, failure phase, SQLSTATE when available, and safe diagnostic. The topological sort uses ordinal module ID, integer version, then ordinal migration ID to order simultaneously eligible migrations. Intra-module version ordering is automatic.

The preview is advisory and does not reserve database state. A later execution re-reads history and attempts under the database lock and creates a new plan. The currently exposed API plans all pending migrations; target-version selection, dependency-excluded target constraints, and downgrade execution are not available.

## History and integrity

The default PostgreSQL schema is `schemastride`, containing:

- `applied_migrations`: authoritative applied identity, version, description, SHA-256, package metadata, UTC timestamp, elapsed milliseconds, execution mode, method, and attempt ID.
- `migration_attempts`: durable started/succeeded/rolled-back/commit-uncertain/partial-effects attempts, timestamps, execution mode, failure phase, SQLSTATE, bounded default-safe diagnostic, and recovery status. A custom diagnostic formatter may deliberately return sensitive provider details.
- `administrative_operations`: append-only, transactionally persisted recovery decisions with attempt and migration identity, expected checksum, action, operator, justification, confirmation, and UTC timestamp.
- `infrastructure_metadata`: current history layout version (`2`). Existing layout version 1 histories are upgraded under the migration lock; previews read version 1 without initializing or modifying it.

An unregistered module's applied rows are left alone. If a registered module omits a previously applied migration, planning fails. A changed checksum or version stops the plan; checksums are not repaired automatically. History storage is currently shared in one configured schema; module-to-store ownership and separate stores are not implemented.

## Concurrency and transactions

The PostgreSQL provider uses one stable library-owned advisory lock key across all SchemaStride targets. It holds the lock on the same connection used for migration SQL and history operations. Connection multiplexing is rejected for connection-string and factory-created Npgsql connections. The remaining lock deadline bounds both polling delays and each advisory-lock query; caller cancellation remains distinguishable from lock timeout.

Each transactional migration gets its own transaction. The applied record and successful attempt outcome are written in that same transaction as the user migration. Failures are classified as confirmed rollback, uncertain commit, or recovery-required; nontransactional failures are recorded as partial effects. Every unresolved attempt halts the batch until an explicit recovery decision is audited.

This lock coordinates cooperating SchemaStride PostgreSQL executors only. It does not prevent external tools from changing the database and does not guarantee compatibility during rolling deployments. `DbConnection` instances supplied to the provider factory are owned and disposed by SchemaStride and must be dedicated, session-affine connections.

## Failure recovery

Automatic retry is disabled. `PlanAsync` and `GetStatusAsync` expose unresolved attempts as readiness blockers; neither initializes the history schema. Successful decisions are queryable through `GetRecoveryOperationsAsync`. Recovery is an explicit application call, performed while holding the same database lock:

```csharp
var status = await engine.GetStatusAsync(target, cancellationToken);
var blocker = status.RecoveryBlockers.Single();
var result = await engine.RecoverAsync(target, new MigrationRecoveryRequest(
    blocker.Identity,
    blocker.AttemptId,
    MigrationChecksum.Compute(registeredMigration),
    MigrationRecoveryAction.RetryAfterConfirmedRollback,
    "deployment-operator",
    "Verified the attempt outcome is RolledBack.",
    true),
    cancellationToken);
if (!result.Succeeded)
    throw new InvalidOperationException(result.Failure);
```

`RetryAfterConfirmedRollback` is accepted only for an attempt whose transaction rollback was recorded as confirmed. `AuthorizeRetryAfterAssessment` requires an operator to assess and correct uncertain or partial effects. `ConfirmExternallyApplied` records an `applied_migrations` row with method `Recovered`; use it only after independently verifying that the intended migration effects are complete and match the registered checksum. Every decision requires the exact latest attempt ID, expected checksum, operator, nonempty justification, and explicit confirmation. Original attempt outcomes remain intact; recovery state and audit entry are stored atomically, and external-effect claims are operator assertions rather than engine verification. Recovery is not baselining.

Execution failures expose structured migration identity, attempt ID, phase, exception type, SQLSTATE where available, and a bounded diagnostic. By default, the diagnostic includes only the exception type and SQLSTATE; raw PostgreSQL messages are not returned or persisted because they can contain SQL input values. `MigrationOptions.DiagnosticFormatter` is an explicit opt-in and receives the raw provider message, which may contain sensitive data. Use it only when that information is safe to expose and persist.

## Database baselining

Baselining is not implemented. Do not mark migrations as applied by editing SchemaStride history manually and do not use SchemaStride on an existing database until its history state has been independently reviewed.

## Multiple database targets

`MigrationTarget` has a stable ordinal name. `1.0.0-rc.6` adds independent target composition: every target has its own registry, database provider, connection factory, history schema, options snapshot, lock and timeout policy. Registries are never shared unless the application explicitly supplies the same `IMigrationRegistry` instance.

Register named PostgreSQL providers and targets:

```csharp
using SchemaStride;
using SchemaStride.DependencyInjection;
using SchemaStride.PostgreSql;

services.AddSchemaStride();
services.AddSchemaStridePostgreSql("identity-db", identityConnectionString);
services.AddSchemaStridePostgreSql("payments-db", paymentsConnectionString);

services.AddMigrationTarget("Identity", target => target
    .UseProvider("identity-db")
    .AddMigrationProvider<IdentityMigrations>()
    .Configure(options =>
    {
        options.HistorySchema = "identity_schema";
        options.LockTimeout = TimeSpan.FromSeconds(60);
    }));

services.AddMigrationTarget("Payments", target => target
    .UseProvider("payments-db")
    .AddMigrationProvider<PaymentsMigrations>()
    .Configure(options => options.HistorySchema = "payments_schema"));

var app = services.BuildServiceProvider();
var targets = app.Services.GetRequiredService<IMigrationTargetEngine>();
var identityStatus = await targets.GetStatusAsync(new MigrationTarget("Identity"));
var results = await targets.MigrateTargetsAsync(
    new MigrationTargetExecutionOptions(
        TargetNames: ["Identity", "Payments"],
        ContinueOnFailure: false));
```

Multiple targets may share one provider instance or use independently named provider instances. Provider registrations do not replace unrelated named or default registrations. A custom provider can be registered as a named provider:

```csharp
services.AddSchemaStrideDatabaseProvider("custom", new CustomMigrationDatabaseProvider());
services.AddMigrationTarget("Custom", target => target
    .UseProvider("custom")
    .UseRegistry(customRegistry)
    .UsePhysicalDatabaseIdentity("Custom:cluster-a/database-1"));
```

The PostgreSQL provider can also resolve a physical identity by querying `inet_server_addr()`, `inet_server_port()` and `current_database()`. Providers that cannot resolve identity fail closed in multi-target operations. Consumers can supply `UsePhysicalDatabaseIdentity(...)` when routing through a provider or external database-routing library. Target names and connection-string text are not physical identities. Multiple configured targets resolving to the same physical database are rejected before migration execution.

External and provider-created connection factories remain supported:

```csharp
services.AddSchemaStridePostgreSql("routed", (target, cancellationToken) =>
    ValueTask.FromResult<DbConnection>(
        new NpgsqlConnection(ResolveConnectionString(target))));
```

All target operations are available explicitly:

```csharp
var target = new MigrationTarget("Identity");
var plan = await targets.PlanAsync(target);
var execution = await targets.MigrateAsync(target);
var history = await targets.GetHistoryAsync(target);
var attempts = await targets.GetExecutionAttemptsAsync(target);
var recoveryOperations = await targets.GetRecoveryOperationsAsync(target);
```

Multi-target migration is deterministic and sequential. Target names are ordered ordinally unless an explicit name selection is supplied; explicit selections are normalized and then ordered by target name. Physical identity resolution contacts only selected targets; explicit identities are checked against all registrations, while provider-resolved identities are compared across the selected set. Thus a failed/unavailable unselected provider does not block a selected operation. To validate provider-resolved identities across every registration, select all targets. Execution stops on the first failure by default and can continue with `ContinueOnFailure: true`; identity-resolution failures are isolated to the affected target. Results contain one independent outcome per target: `Completed`, `Failed`, `Cancelled`, or `Unexecuted`. Cancellation during a migration preserves that target's applied-migration list and structured recovery information. One target's failure or commit never rolls back another target. Cancellation and timeout policies are owned by each target. Physical database locking remains provider/database-specific and is never serialized globally across unrelated databases.

## Database providers

`IMigrationDatabaseProvider` and `IMigrationDatabaseSession` are the public extension points. A provider must supply capabilities, acquire an owned session, implement locking, ensure/read durable history, begin transactions, and atomically persist successful migration state with the user transaction. It must also document cancellation, session lifetime, uncertain outcomes, and nontransactional guarantees. A connection factory alone is not a complete provider. The PostgreSQL package is the only implemented provider; no custom provider has been claimed as runtime-verified for this release.

Consumers may provide a session-affine PostgreSQL connection factory:

```csharp
services.AddSchemaStridePostgreSql((target, _) =>
    ValueTask.FromResult<System.Data.Common.DbConnection>(
        new Npgsql.NpgsqlConnection(ResolveConnectionString(target))));
```

The returned connection becomes engine-owned. DbRouter's verified public contract can create caller-owned `DbConnection` objects, which can be adapted to this factory if the selected DbRouter provider is configured for PostgreSQL and preserves a dedicated connection. No SchemaStride/DbRouter adapter package is included or integration-tested. TxnFuse is not used: SchemaStride requires control of lock-owning sessions and atomic migration-history updates. OperationGuard is not used.

## Application hosting

For console applications, call `MigrateAsync` or `MigrateDatabaseAsync` explicitly before starting application workloads. The same pattern applies to Generic Host, ASP.NET Core, and deployment jobs:

```csharp
var app = builder.Build();
var result = await app.Services.MigrateDatabaseAsync(
    new MigrationTarget("Primary"),
    cancellationToken);
if (!result.Succeeded)
    throw new InvalidOperationException(result.Failure);
await app.RunAsync();
```

There is no automatic hosted service. Startup failures are returned to the caller and must not be swallowed.

## Configuration reference

| Option | Type | Default | Validation / behavior |
|---|---|---|---|
| `LockTimeout` | `TimeSpan` | 60 seconds | Must be positive; timeout while polling for the PostgreSQL advisory lock. |
| `CommandTimeoutSeconds` | `int` | 300 | Must be positive; applied to migration SQL commands. |
| `HistorySchema` | `string` | `schemastride` | Must be a non-empty safe PostgreSQL identifier (ASCII letters/digits, `.`, `_`, `-`); quoted by the provider. |
| Automatic startup migration | — | Disabled | No service registration starts a migration. |
| Automatic retries | — | Disabled | Failed/unresolved attempts block a new execution. |

The PostgreSQL connection string is supplied separately to the provider. Credentials should come from the consuming application's secret/configuration mechanism.

## Sample application

The sample includes Identity, Wallet, and Payments modules. Wallet accounts depend on Identity users; Payments transactions depend on Wallet accounts. Wallet also demonstrates `CREATE INDEX CONCURRENTLY` as a nontransactional migration.

Docker Compose uses PostgreSQL 17, project-scoped network and volume names, development-only credentials, health checks, and host port 5435 by default. Change the port if it conflicts:

```powershell
$env:SCHEMASTRIDE_POSTGRES_PORT = "5445"
docker compose -p schemastride-sample -f samples\docker-compose.yml up -d
$env:SCHEMASTRIDE_CONNECTION_STRING = "Host=localhost;Port=5445;Database=schemastride_sample;Username=schemastride_sample;Password=schemastride_dev_only;SSL Mode=Disable"
dotnet run --project samples\SchemaStride.Sample -- modules
dotnet run --project samples\SchemaStride.Sample -- plan
dotnet run --project samples\SchemaStride.Sample -- migrate
dotnet run --project samples\SchemaStride.Sample -- demo-concurrency
docker compose -p schemastride-sample -f samples\docker-compose.yml down
```

Supported sample commands are `modules`, `plan`, `status`, `history`, `attempts`, `migrate`, `demo-upgrade`, and `demo-concurrency`. Plan validation failures and unsuccessful migration, upgrade, or concurrency results return a nonzero process exit code. The sample is demonstration code, not identity, wallet, or payment business functionality. It does not yet include target-version operations, failure recovery, or baselining commands.

## Troubleshooting

- **Missing resource:** check the exact ordinal manifest resource name and `<EmbeddedResource>` configuration.
- **Duplicate identity/version:** ensure module/migration IDs are unique and module versions are positive and distinct.
- **Missing dependency or cycle:** include the dependency provider and remove dependency cycles; planning validates the complete registered graph.
- **Checksum mismatch:** restore the original issued migration definition or author a new migration; never rewrite history checksums.
- **Invalid migration order:** keep issued versions unchanged and do not add unapplied migrations behind an applied version frontier.
- **Lock timeout:** confirm no other migration operation is active, increase `LockTimeout` deliberately, and inspect live PostgreSQL sessions.
- **Connection failure:** check host, database, network, permissions, and ensure the supplied connection is not multiplexed or shared.
- **Insufficient permissions:** the configured role needs schema/table creation and migration-object permissions.
- **Transactional failure:** inspect `MigrationFailureInfo` and the attempt's phase/SQLSTATE. Use the rollback-specific retry action only when the latest attempt is engine-recorded as `RolledBack`.
- **Nontransactional failure or unresolved attempt:** investigate partial database effects before any retry; the engine blocks execution.
- **History layout/configuration:** use the configured target-specific history schema and do not modify its layout manually.
- **Package upgrade:** preserve all previously issued migration definitions and verify local package feed versions.

## Development and release

Repository layout: `src/` contains the five packages, `tests/` contains unit and PostgreSQL integration tests, and `samples/` contains the console app and module providers. The disposable integration test requires an isolated PostgreSQL database:

```powershell
dotnet restore SchemaStride.slnx
dotnet build SchemaStride.slnx -c Release
dotnet test tests\SchemaStride.UnitTests -c Release
$env:SCHEMASTRIDE_TEST_POSTGRES = "Host=localhost;Port=5435;Database=schemastride_sample;Username=schemastride_sample;Password=schemastride_dev_only;SSL Mode=Disable"
dotnet test tests\SchemaStride.IntegrationTests -c Release
```

GitHub Actions runs the Release solution tests against a disposable PostgreSQL 17 service. Create local packages with `dotnet pack` for the five runtime projects. Versions `1.0.0-rc.1` through `1.0.0-rc.5` were issued previously and remain immutable. This release uses `1.0.0-rc.6`; never overwrite an issued version. Packages declare MIT licensing and the repository URL `https://github.com/sameeranand2711/SchemaStride`.

Existing `rc.5` consumers can remain on the existing single-target APIs. The default history schema and migration layout remain unchanged; existing applied identities, versions and checksums are preserved. For upgrades, replace package references with `1.0.0-rc.6`, keep existing migration definitions unchanged, and use `MigrationTarget("existing-name")` for the same database. Do not combine independently composed targets that resolve to the same physical database.

### Current support and deferred capabilities

Implemented: registration snapshots, module/schema ownership metadata, direct/file/embedded SQL loading, programmatic migrations with explicit fingerprints, identity/version checks, deterministic dependency ordering, compatibility capability checks, SHA-256 integrity, readiness-aware previews/status, full-plan execution, PostgreSQL history, structured failure diagnostics, explicit audited recovery decisions, per-migration transactional execution, explicit nontransactional execution, bounded advisory locking, basic and multi-target DI, named provider registration, target-specific registries/options/history routing, physical identity conflict rejection, sequential multi-target operations, history/attempt inspection, and the sample console app.

Not implemented: target-version migration, separate history stores and remapping catalog, baseline API, application-version history metadata, generic-host integration helper, automatic interrupted-attempt recovery, sample module package upgrade demonstration, independently implemented provider runtime verification, cross-database orchestration, downgrade/reverse migration, other production providers, schema drift detection, and provisioning. These are unsupported in this release and are not implied by the public package names.
