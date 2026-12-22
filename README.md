# Event Sourcing & CQRS - Reference Implementation

Companion code for the book *Event Sourcing & CQRS: A Comprehensive and Practical Guide to
Deeper Insights in Your Software Solutions* by Thomas Jaeger.

**[v1.3.0](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/tag/v1.3.0) is the current release.**
[Download the source](https://github.com/ThomasJaeger/event-sourcing-cqrs/archive/refs/tags/v1.3.0.zip)
or follow the [setup instructions](#running-it). You can clone, run, and adapt this
production-grade reference implementation for commercial services.

To follow the book against its original code, use the
[v1.0.0 tag](https://github.com/ThomasJaeger/event-sourcing-cqrs/tree/v1.0.0).
Development continues on `main`.

A [Rust implementation](https://github.com/ThomasJaeger/event-sourcing-cqrs-rs) lives in its
own repository. It has an API host and a Workers host, and no Web host or AdminConsole of its own.
It writes the same event JSON and uses the same database schemas, so hosts of both editions can
share a store.

## What's new in v1.3.0

- **Command retries.** Repeating an inventory adjustment with the same key and inputs
  has one effect. Change the actor, command, target or quantity and the API returns
  HTTP 409. The association survives a lost completion record.
- **Event inspection.** Admin fetches up to eight headers per page. Earlier and Later stay
  within the captured version as the stream grows. Choose **JSON** for the selected
  payload or **Refresh to latest** to include new events. Orders can now compare
  history on all four event stores, with a limit of 500 events per order.
- **Worker health.** [Check the queues](#checking-worker-health) in Admin or from
  the command line. See pending dispatch age, overdue commands, quarantines and the
  last successful delivery. Quiet consumers can have old checkpoints without an alert.
- **One aggregate schema.** API, Workers, Admin and the seeder use the same event
  names and upcasters. The Chapter 18 demo shares the Sales registration. Historical
  order drafts with a recorded channel keep that value on replay.

**This release needs database migrations.** Review [the upgrade steps](#upgrading-an-existing-deployment)
before restarting writers. Earlier command receipts with unknown inputs require reconciliation.

[Release verification](#verifying-v130) ·
[Architecture and tests](docs/production-readiness.md#architecture-priorities) ·
[Previous release](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/tag/v1.2.0)

## Workspaces

**Orders workspace** · Filter recent orders by status or search the loaded page by ID.
Select a row to see how the order changed at each step. Choose **Compare two steps**
to compare the selected change with its predecessor, including the status, items,
shipping address and total.

![A cancelled order selected in the worklist with its five recorded steps and unchanged total](docs/ui-previews/2026-12-19/orders-desktop.png)

**Operations console** · Follow **Inspect in Admin** to the selected stream version.
Switch between the change, event metadata and interpreted JSON. Follow the workflow
to see why a reservation failed, or use Audit to inspect the stored documents.
Rebuilding a read model has its own confirmation screen.

![The event inspector showing the transition from Placed to Cancelled at version five](docs/ui-previews/2026-12-19/admin-stream-events-desktop.png)

See the [workspace gallery](docs/workspace-gallery.md) for the main screens and mobile views,
or follow the [demo walkthrough](docs/event-sourcing-demo-guide.md) to try the workflows.

## What it demonstrates

An order-management domain across five bounded contexts, built event-sourced end to end.

**Four event stores as first-class peers behind one `IEventStore`.** Hand-rolled PostgreSQL
via Npgsql, hand-rolled SQL Server via Microsoft.Data.SqlClient, KurrentDB over gRPC, and
DynamoDB with conditional writes. All four pass the same contract suite in
`tests/EventStore.ContractTests`. Switching between them is a configuration change.

**Five aggregates** rebuilt from events: Order in Sales, Inventory and Shipment in Fulfillment,
Payment in Billing, and UserRoles in Access. **Two process managers**, themselves event-sourced
on their own streams, with compensation branches. **Eight projections** maintaining read models
in PostgreSQL over a mix of relational tables and JSONB.

**Four hosts**: a Blazor Server UI, a JSON API, a Workers host running projections and the
outbox, and an AdminConsole carrying the operational tools. Role-based authorization and
tenant isolation run through all of them.

The [architecture decision records](docs/adr/) explain why adapters are self-contained
(ADR 0004), production quality wins over teaching clarity (ADR 0025), and global position
is commit-ordered (ADR 0044).

## Running it

You need Docker, the .NET 10 SDK, the matching ASP.NET Core targeting pack and the
ASP.NET Core 10 shared runtime. Install current servicing updates on build machines
and hosts. Some Linux distributions package the targeting pack separately. If restore
reports `NETSDK1226` for `Microsoft.AspNetCore.App`, check that the SDK selected by
`dotnet --info` has `packs/Microsoft.AspNetCore.App.Ref` under its .NET installation.

On Windows 11, run Docker Desktop with Linux containers and use PowerShell (including
the VS Code integrated terminal). From the repository root:

```
docker compose -f docker/docker-compose.yml up -d
dotnet dev-certs https --trust
```

**That starts the backing stores only.** Compose publishes the four development services on
`127.0.0.1` only, with PostgreSQL on 5432, SQL Server on 1433, KurrentDB on 2113, and
LocalStack on 4566. Start the application hosts separately. Keep the development passwords
and KurrentDB's insecure mode out of deployed environments.

The certificate is the second half of the same step. The Web host sets the antiforgery cookie
policy to require a secure request, so it serves over HTTPS and every page returns 500 over
plain HTTP.

Every host reads its application configuration from the environment. There are no
`appsettings.json` files. Set the values below in **each terminal** you start a host from;
a missing required value throws at startup. The connection strings are the compose file's
dev-only defaults. Replace the password-hash placeholder after generating your hash below.

**Bash (Linux/macOS):**

```bash
export EVENT_STORE_CONNECTION_STRING='Host=localhost;Port=5432;Database=esrcq;Username=esrcq;Password=esrcq'
export READ_MODEL_CONNECTION_STRING='Host=localhost;Port=5432;Database=esrcq;Username=esrcq;Password=esrcq'
export FORWARDED_IDENTITY_SIGNING_SECRET='local-development-secret-not-for-any-other-environment'
export API_BASE_URL='http://localhost:5000'
export BootstrapAdministrator__AdministratorUserId='11111111-1111-1111-1111-111111111111'
export OperatorAuthentication__PasswordHash='<generated password hash>'
```

**PowerShell (Windows):**

```powershell
$env:EVENT_STORE_CONNECTION_STRING = 'Host=localhost;Port=5432;Database=esrcq;Username=esrcq;Password=esrcq'
$env:READ_MODEL_CONNECTION_STRING = 'Host=localhost;Port=5432;Database=esrcq;Username=esrcq;Password=esrcq'
$env:FORWARDED_IDENTITY_SIGNING_SECRET = 'local-development-secret-not-for-any-other-environment'
$env:API_BASE_URL = 'http://localhost:5000'
$env:BootstrapAdministrator__AdministratorUserId = '11111111-1111-1111-1111-111111111111'
$env:OperatorAuthentication__PasswordHash = '<generated password hash>'
```

Generate the operator password hash before starting Web:

```
dotnet run --project src/Hosts/Web -- --hash-operator-password
```

Enter a password of 16 to 1024 characters at the prompt, then put the emitted hash in
`OperatorAuthentication__PasswordHash`. The prompt hides interactive input. The password never goes
in a command-line argument or configuration; configuration holds its salted ASP.NET Core Identity
hash. The hashing command exits without starting the host or opening database connections.

The `/login` form requires that password in every environment. Operators upgrading from
the passwordless v1.0.0 login must sign in again. Login attempts are limited to ten
per minute per remote address per host instance, in both Web and AdminConsole. Deployments behind a proxy share the proxy's address
unless trusted forwarding is configured by the operator; the application does not trust arbitrary
forwarded-address headers.

Then start the hosts, one per terminal, in this order:

```
dotnet run --project src/Hosts/Workers
dotnet run --project src/Hosts/Api
dotnet run --project src/Hosts/Web
dotnet run --project src/Hosts/AdminConsole
```

These commands work in both Bash and PowerShell. Each host ships a `Demo` profile in
`Properties/launchSettings.json`. `dotnet run` selects it automatically, including with
`--no-build` after a successful build. The profiles set `DOTNET_ENVIRONMENT` and
`ASPNETCORE_ENVIRONMENT` to `Development`, Api to HTTP port 5000, Web to HTTPS port 5101,
and AdminConsole to HTTPS port 5102. They contain no credentials. Use
`--launch-profile Demo` to select the profile explicitly.

Workers goes first because it applies the database migrations at startup, for the selected
event store and for the read models, and because it seeds the bootstrap administrator that
`BootstrapAdministrator__AdministratorUserId` names. Api serves the JSON endpoints the Web host
calls. Web serves the UI. The HTTP hosts use separate ports so they can run together. Web and AdminConsole require HTTPS
for their secure cookies; configure a trusted local development certificate before starting them.

Open `https://localhost:5101/login` to sign in. The public **Guide** at `/` explains the
order workflow. **Orders** shows up to 50 recent orders. Use the ID links for order and
customer details, or select the row for a history preview. **My orders**, **Inventory**
and **Activity** show the state of their live subscriptions. Use **Account** to sign out.

Open `https://localhost:5102/login` to sign in to AdminConsole separately. It reads the same
operator password-hash and bootstrap-actor settings shown above, but issues its own cookie.
Signing in or out of Web does not sign in or out of AdminConsole. Its static account form works
before the protected interactive connection is established. Use **Account** to end that session.

The Web `Demo` profile sets `ADMIN_CONSOLE_BASE_URL` to `https://localhost:5102`.
When deploying, update Api and Web together and set the variable on Web to the public
HTTPS base URL of AdminConsole. Leave it unset to omit **Inspect in Admin**.
The order-history query includes the tenant-specific stream ID only for an authenticated
operator with console access. Web uses that ID and the selected version for the link.
AdminConsole checks its own session and permissions when the link opens.

AdminConsole exposes audit exploration, stream inspection, correlation tracing, order-history
comparison, projection status, and read-model rebuilds.
On PostgreSQL, **Events** and **Workflow** offer selectable ID lists, 25 per page,
with event counts and latest event times. Correlations also show stream and tenant counts.
The lists cover all tenants, in ID order. Select an ID to inspect it, or enter an ID directly.
Refresh starts again at the first page. KurrentDB and DynamoDB retain direct stream lookup;
ID discovery is unavailable on those providers.
Its host-wide gate resolves the signed-in actor's current roles from the read-model database and
requires console access. Workers must have projected the bootstrap administrator's role first.
PostgreSQL supports all six tools. KurrentDB and DynamoDB support direct stream
inspection and order-history comparison. Audit and correlation tracing require
PostgreSQL. AdminConsole does not support SQL Server.
See [ADR 0040](docs/adr/0040-adminconsole-host-authorization-posture.md) for the console access policy.

The credentials in the compose file are dev-only defaults, stated as such in its own header.
They are not for any other environment.

### Visual Studio Code

Open the repository root and install Microsoft's C# Dev Kit extension. After configuring
Docker, the HTTPS certificate, and the environment variables above, use the integrated
terminals to run the four commands. Terminal sessions each need their own variables.

For F5 debugging, C# Dev Kit discovers the `Demo` launch profiles. Select the host project
and its `Demo` profile; start Workers first as above. The debugger inherits the environment
of the **VS Code process**, not variables set later in an integrated terminal. To supply those
values, close VS Code, set the variables in an external PowerShell or Bash terminal, then
open the repository with `code .` from that terminal. See the
[C# debugging documentation](https://code.visualstudio.com/docs/csharp/debugging).

If you already have a custom `.vscode/launch.json`, ensure it loads the host's `Demo`
profile or explicitly sets both environment names to `Development`, the project's working
directory, and the HTTPS URL. A configuration that launches a DLL directly can bypass
`launchSettings.json`.

### Missing styles, oversized icons, or a Blazor script error

Check the host startup log for `Hosting environment: Development` during the local demo.
Running build output in `Production` can serve empty compressed CSS responses or fail to
find `_framework/blazor.web.js`. A status-only check can miss this: browsers request
compressed assets, and an empty response may still have status 200.

Restart with the `Demo` profile above. `--no-build` still loads launch settings;
`--no-launch-profile` and direct DLL execution do not. If you intentionally bypass profiles
for local development, set both variables before starting the host:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
```

```bash
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_ENVIRONMENT=Development
```

Also supply `ASPNETCORE_URLS` when bypassing profiles (HTTPS port 5101 for Web, 5102 for
AdminConsole; HTTP port 5000 for Api). Real deployments should use `dotnet publish` and
run the published output in `Production`. Launch profiles apply only to local tooling;
[ASP.NET Core's static asset documentation](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/static-files?view=aspnetcore-10.0)
explains the distinction between development build assets and published assets.

### Configuration

Every host reads its configuration from the environment. There are no `appsettings.json` files.

| Key | Read by | Notes |
| --- | --- | --- |
| `EVENT_STORE_PROVIDER` | Api, Workers, AdminConsole, Demo.Seeder | `Postgres` (default), `SqlServer`, `Kurrent` or `DynamoDb`. Admin excludes SQL Server. Demo.Seeder requires PostgreSQL. |
| `EVENT_STORE_CONNECTION_STRING` | Api, Workers, AdminConsole, Demo.Seeder | Required unless the provider is `DynamoDb` |
| `READ_MODEL_CONNECTION_STRING` | All four hosts and Demo.Seeder | Always PostgreSQL, whichever event store is selected |
| `EVENT_STORE_DYNAMODB_SERVICE_URL` | Api, Workers, AdminConsole | DynamoDB only |
| `EVENT_STORE_DYNAMODB_TABLE_NAME` | Api, Workers, AdminConsole | DynamoDB only |
| `API_BASE_URL` | Web | Where the Api host is listening |
| `ADMIN_CONSOLE_BASE_URL` | Web | Optional HTTPS base URL for version links to AdminConsole. No credentials, query or fragment. |
| `FORWARDED_IDENTITY_SIGNING_SECRET` | Api, Web | Signs the identity the Web host forwards to Api |
| `BootstrapAdministrator:AdministratorUserId` | Web, Workers, AdminConsole | The first administrator's user id |
| `WorkerHealth:AlertAfterSeconds` | Workers, AdminConsole | Positive integer. Defaults to 60 seconds. Set `WorkerHealth__AlertAfterSeconds` in the environment. |
| `OperatorAuthentication:PasswordHash` | Web, AdminConsole | Required salted Identity V3 password hash; generate with `--hash-operator-password` |

A missing required setting stops startup and names the setting to correct.

### Switching the event store

Set `EVENT_STORE_PROVIDER` consistently across the hosts and restart. Changing providers
does not copy history, receipts, scheduled commands or checkpoints. An unrecognized value fails
the host at startup with the value named, rather than falling back, because a typo that
silently composed the other engine would write events to the wrong database.

For the local DynamoDB exercise, keep PostgreSQL for `READ_MODEL_CONNECTION_STRING` and
use a fresh table. Set the following in each participating host's development shell.
The two dummy AWS values are for LocalStack only. The SDK consults its usual credential
sources when the adapter has no explicit credentials.

```sh
export EVENT_STORE_PROVIDER=DynamoDb
export EVENT_STORE_DYNAMODB_SERVICE_URL=http://127.0.0.1:4566
export EVENT_STORE_DYNAMODB_TABLE_NAME=event_store_events
export AWS_ACCESS_KEY_ID=test
export AWS_SECRET_ACCESS_KEY=test
```

Start Workers first. Confirm that a write reaches the read model and check the Workers
log for repeated stream discovery errors. A healthy LocalStack container can still be
preparing the stream service on first use. Workers can catch up from the event log
while the stream is unavailable. See [operating the system](docs/production-readiness.md#operating-the-system).

### Upgrading an existing deployment

**From v1.2.0 or v1.1.0**, follow the [upgrade checklist](docs/production-readiness.md#upgrading-a-running-system).
Drain in-flight workflows and stop older writers first. Back up the event store, command
receipts and companion databases together. Keep the operator password hash and database
settings. New requests must use new keys. A retry of an older receipt returns HTTP 409
with `IDEMPOTENCY_UNVERIFIED`. Verify the original outcome before taking further action.

Start one v1.3.0 Workers instance to apply the following migrations. Check the worker
status, a known order and the retry behavior before starting the remaining instances.
Deploy API, Web, Workers, AdminConsole and any seeders at the same version.

| Migration | Applies to | What changes |
| --- | --- | --- |
| [PostgreSQL 0031](migrations/0031_bind_command_intents.sql) | All providers | Binds each tenant and key to its first request and reserves keys from earlier receipts. |
| [PostgreSQL 0032](migrations/0032_worker_health.sql) | All providers | Records queue arrival and the last successful consumer update. |
| [SQL Server 0008](migrations/sqlserver/0008_bind_command_intents.sql) | SQL Server event stores | Binds requests using the exact UTF-8 bytes of each key. |
| [SQL Server 0009](migrations/sqlserver/0009_worker_health.sql) | SQL Server event stores | Records queue arrival and indexes successful dispatch times. |

For **Inspect in Admin**, set `ADMIN_CONSOLE_BASE_URL` on Web to the public HTTPS base
URL of the console. Verify the tenant and version after following a link from Orders.
Each host retains its own login.

**From v1.0.0**, also configure `OperatorAuthentication__PasswordHash` as described in
[Running it](#running-it). The old Web host permits passwordless login. Stop every old
instance before upgrading. Workers applies the following earlier migrations first.

| Migration | Applies to | What changes |
| --- | --- | --- |
| [PostgreSQL 0029](migrations/0029_create_inventory_sku_registry.sql) | All providers | Records which inventory ID owns a SKU in each tenant. |
| [PostgreSQL 0030](migrations/0030_widen_customer_lifetime_value.sql) | All providers | Widens the column that holds a customer's lifetime purchase total. |
| [SQL Server 0007](migrations/sqlserver/0007_exact_idempotency_keys.sql) | SQL Server event stores | Rebuilds the receipt index to compare exact UTF-8 key bytes. |

The first inventory creation backfills the SKU registry from authoritative events under a
database lock. Conflicting historical mappings stop initialization and require operator
reconciliation. On SQL Server, check old receipts and scheduled commands for character
conversion losses before retrying a command. The migration cannot recover lost characters.

A SKU claim survives an uncertain or failed event append. Retry with the same tenant, SKU, and
inventory ID; changing the ID is a conflicting creation. The `write_side` schema is durable write-side
state and must be backed up with the deployment. Projection rebuilds never reset it.

See [ADR 0056](docs/adr/0056-reference-review-corrections.md) for recovery behavior and remaining
operational limits.

### Applying migrations by hand

Workers applies migrations at startup. To run them separately against PostgreSQL:

```
EVENT_STORE_CONNECTION_STRING=... dotnet run --project src/Infrastructure/EventStore.Postgres.Cli -- migrate
```

Its usage is `EventStore.Postgres.Cli migrate [--dry-run]`. The dry run reports what is pending
and writes nothing.

### Checking worker health

Open **Projections** in Admin or run the following command with the Workers connection
settings. The command reads the existing databases and exits without starting consumers,
running migrations or provisioning a table. It supports all four event stores.

```sh
dotnet run --project src/Hosts/Workers --no-launch-profile -- --status
```

The JSON report distinguishes **Idle** from **Processing**. Either exits 0. Exit 2
indicates a quarantine or work waiting at least 60 seconds. Change that threshold with
`WorkerHealth__AlertAfterSeconds` on Workers and Admin. Exit 3 means the feed could
not establish an age. A failed check exits 1 and a missing connection setting exits 78.
See the [operator guide](docs/production-readiness.md#operating-the-system) for recovery.

### Seeding the demo scenarios

The seeder uses the PostgreSQL event store. It exits with code 78 if `EVENT_STORE_PROVIDER`
selects another engine. Run it against a disposable PostgreSQL deployment with the same
connection settings as Workers. The scenarios give the read side something to show
without arranging each case through the UI. Workers must already be running, because that host
is where projections advance and no scenario finishes without it.

With the environment variables above set in the seeder's terminal (Bash or PowerShell):

```
dotnet run --project src/Demo/Demo.Seeder -- all
```

Its usage is `Demo.Seeder <scenario>`, where the scenario is `clean`, `compensation`, `tenants`
or `all`. With no argument it runs `all`. An unknown scenario exits 64, and a missing connection
string exits 78 naming the one that is absent.

Use a quiet database for the stock adjustment step, which waits for the inventory
dashboard to reach the feed head. During fulfillment, the seeder waits for the
specific customer's order timeline to show the expected event. Each tenant must
observe its own shipment. A wait that exceeds 30 seconds fails the run.

### Demonstrating history, audit, and replay

Select the seeded cancelled order in **Orders**. Choose **Compare two steps** to see
the state before and after cancellation, or **Inspect in Admin** to investigate the same
event. In Admin, **Order history** compares reconstructed states. **Audit** shows the
stored documents.
The [demo guide](docs/event-sourcing-demo-guide.md) connects these screens with correlation
tracing, projection status, and the existing rebuild operation.

The Orders workspace can compare up to 500 events on all four providers. On SQL Server,
leave `ADMIN_CONSOLE_BASE_URL` unset and use `Workers --status` for queue health.
For longer orders on a supported Admin provider, inspect individual versions under
**Events**. Use PostgreSQL for the full audit and workflow walkthrough.

## Build and test

The same commands CI runs, from `.github/workflows/ci.yml`:

```
dotnet restore EventSourcingCqrs.slnx
dotnet build EventSourcingCqrs.slnx --no-restore
dotnet test EventSourcingCqrs.slnx --no-build --verbosity normal
```

CI also runs `python scripts/check-demo-assets.py` on Windows and Linux after building Web
and AdminConsole and running `dotnet dev-certs https`. This starts the real hosts with their
default launch profiles and checks both hosts’ styles and icons plus Web's scripts with
plain and gzip requests. It needs Python 3 and runs without a database. Authenticated
AdminConsole tools are covered by integration tests.

The integration tests stand up their own containers through Testcontainers and LocalStack, so
Docker has to be running. They do not use the compose file above.

The default LocalStack 4.14.0 image downloads its Kinesis backend from npm when it
first creates a table with Streams enabled. For repeatable runs, CI builds that
dependency into the image once. To do the same locally, run these commands from
the repository root while online, then run the tests in the same shell.

```sh
export ESRCQ_LOCALSTACK_IMAGE=esrcq-localstack:4.14.0
docker build -t "$ESRCQ_LOCALSTACK_IMAGE" docker/localstack
```

The tests and Compose both honor this setting. Unset it to use the upstream image.
Other test images and NuGet packages still need to be available.

### Verifying v1.3.0

The [release verification report](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/download/v1.3.0/verification-v1.3.0.json)
identifies the commit, test totals by assembly, environments and additional checks.
To reproduce the suite, start with a clean copy of the v1.3.0 source and an empty
`TestResults` directory. Prepare Docker and the LocalStack image as described above,
then run these commands.

```sh
dotnet restore EventSourcingCqrs.slnx
dotnet build EventSourcingCqrs.slnx -c Release --no-restore
dotnet test EventSourcingCqrs.slnx -c Release --no-build --logger trx --results-directory TestResults
```

For a comparison by test method, download the [test inventory](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/download/v1.3.0/test-results-v1.3.0.csv)
and [verification script](https://github.com/ThomasJaeger/event-sourcing-cqrs/releases/download/v1.3.0/verify-tests-v1.3.0.py)
to the same directory. Run `python3 verify-tests-v1.3.0.py TestResults` against a fresh
results folder. The script checks case counts and outcomes by assembly, class and method.

The event-store contract cases run inside the infrastructure suite against PostgreSQL,
SQL Server, KurrentDB and DynamoDB on LocalStack. For the interactive checks, use
a disposable PostgreSQL database and the [demo walkthrough](docs/event-sourcing-demo-guide.md).

### Styling the workspaces

Web and AdminConsole share [navigation and styles](src/Hosts/Shared/Ui). The apps serve
these assets locally, including the compiled Tailwind utilities. Building or running the
applications requires no Node.js installation or connection to a CSS CDN.

After adding or removing Tailwind utility classes in Razor files, regenerate the checked-in
stylesheet from the repository root using Node.js and npm.

```sh
npx --yes tailwindcss@3.4.17 --content "./src/Hosts/**/*.razor" -o src/Hosts/Shared/Ui/wwwroot/tailwind.css --minify
```

Edit shared design rules in [ui.css](src/Hosts/Shared/Ui/wwwroot/ui.css). Page-specific
styles live under [Web](src/Hosts/Web/wwwroot) and [AdminConsole](src/Hosts/AdminConsole/wwwroot).

## The migration demo

`src/Migration/` is a standalone Chapter 18 teaching artifact: a CRUD-shaped legacy order
system and four patterns that carry it toward event sourcing, with its own compose file and
its own PostgreSQL on `127.0.0.1:5433` so it runs alongside the main one. See
[src/Migration/README.md](./src/Migration/README.md).

## How to extend it

**A new event store.** Implement `IEventStore` and `IEventStreamPageReader` under
`src/Infrastructure/`. Keep the adapter self-contained per ADR 0004 and run
`tests/EventStore.ContractTests`. Register dispatch and schedule health readers for
its queue or native feed. A custom `IIdempotencyStore` must bind concurrent claims atomically.

**A new event type.** Register its bounded context and upcasters in
[AggregateEventSchema](src/Application/AggregateEventSchema.cs). Add a historical fixture to
[the host parity tests](tests/IntegrationTests/Parity/AggregateEventSchemaTests.cs).
Keep process-manager events in their own registry.

**A new projection.** Implement `IProjection`, register it, and give it its own checkpoint.
Projections are pull-based, idempotent, and never call back into the write side.

**A new aggregate.** Derive from `AggregateRoot`, raise events from command methods, and
rebuild state through `Apply`. Load and save through `IEventStoreRepository<TAggregate>`, which
is generic because every aggregate shares one replay path.

`CLAUDE.md` carries the architectural rules a change has to hold to, and the folder layout it
lands in.

## Finding the code for a chapter

`docs/chapter-to-code-map.md` is the map. It gives the files and folders for each chapter
that has code, and says which chapters have none and why that is the intent rather than a
gap. Its chapter side is grounded on the manuscript's generated table of contents rather
than on anything in this repository, so regenerating that table there is what re-checks
this map.

It does not replace the two finer-grained pointers that were already here. Source files name
the chapter they demonstrate in a comment, and `docs/architecture/cross-context-vocabulary.md`
is the worked example for Chapter 7's context mapping.

## Where to read more

- `docs/ARCHITECTURE.md` for the cross-cutting decisions and which ADR owns each one. It
  routes into the code, which is where what currently ships is read.
- `docs/adr/` for the decisions and their reasoning.
- `docs/architecture/cross-context-vocabulary.md` for what crosses each bounded-context
  boundary, and what does not.
- `CLAUDE.md` for the repo-wide rules, the stack, and the folder layout.
- `docs/PLAN.md` for the scope v1 committed to and the definition of done. It records intent; what
  currently ships is read from the code.

## Making the case internally

`decks/` holds two executive briefing decks, MIT licensed like everything else here, for the reader
whose next problem is convincing a leadership team rather than writing code. A twelve-slide
architectural argument and a thirteen-slide narrative pitch, both editable, with the slide sources
beside them. `decks/README.md` describes what each one argues.

The slide that matters is the one naming what event sourcing costs. Chapter 5 of the book is its
long form, and this repository is what the decks are describing.

## If this is your system

This repository is MIT licensed, and you can adapt it without asking. Adapting it to a system you already run, with your experts in the room and someone accountable for the cutover, is a different job. That conversation starts with a free 1-hour consultation at <https://legacytomodern.com/book?source=github>. When the system warrants a deeper look, the next step is a fixed-scope assessment at <https://legacytomodern.com/legacy-software-assessment>.

## License

MIT. See [LICENSE](./LICENSE).
