# Local development

Use .NET SDK 11.0.100 or a newer patch in the pinned feature band. If installed
with `dotnet-install.ps1 -Version 11.0.100 -InstallDir "$HOME\.dotnet"`, prepend
`$HOME\.dotnet` to PATH and set `DOTNET_ROOT` to the same directory.

```powershell
$env:PATH = "$HOME\.dotnet;$env:PATH"
$env:DOTNET_ROOT = "$HOME\.dotnet"
dotnet restore
dotnet run --project src\Clarity.Web -- --environment Development
```

Home (`/`) shows up to six dossiers the signed-in user recently viewed, newest first,
and up to six client spaces where they are a member. The list uses retained project
read events and current permissions; opening Home does not record a visit. The
directory at `/clients` lists all accessible clients. Header search targets
`/clients?q=…`; older `/?q=…` bookmarks redirect there. The logo and **Accueil**
always return to Home. Dossiers keep their existing `/projects/...` deep links.

No client data is seeded during
application startup. Without `ConnectionStrings:Clarity`, Development displays a
configuration notice and disables creation; it never substitutes an in-memory
database. Use a reachable SQL Server/Azure SQL database to persist real local work.

```powershell
$env:ConnectionStrings__Clarity = '<your development SQL connection string>'
$env:CLARITY_MIGRATION_SQL = $env:ConnectionStrings__Clarity
dotnet tool restore
dotnet ef database update --project src\Clarity.Infrastructure
dotnet run --project src\Clarity.Web -- --environment Development
```

The selector provides manager, consultant and reader personas for a synthetic
Alpha workspace, a Beta manager, and a platform administrator. Their fixed
identities are in `DevelopmentAuthenticationHandler`; the handler does not seed
those workspaces. To start from empty, select the platform administrator, create
a client, then open its row's **Actions** menu and choose **Attribuer un accès** with the synthetic tenant/object pair
of your chosen persona. The creation wizard can instead grant its creator an
explicit manager membership when the access checkbox is selected; it is unchecked
by default and nothing is persisted before final confirmation. Switch to the
authorized persona and create a dossier. The administrator needs explicit
membership for inventory access too. Existing SQL
memberships are honored for all local personas.

Fake authentication, its cookie selector and the `X-Clarity-Persona` test header
exist only in Development/Testing. Never expose a Development deployment publicly.
Production requires Entra configuration and SQL; missing configuration does not
fall back to a fake identity. Business labels are neutral French resources with
`fr-FR` request culture.

The header uses the v5.1 `DesktopMobile` hamburger: it collapses the desktop
navigation pane and opens a modal drawer on small screens. Client search runs
against the authorized client directory and is omitted when SQL is unconfigured.
The Fluent profile menu uses the signed-in user's claims or initials, never a
remote photo lookup. Only Development/Testing offers the local persona switch.
The application has a sign-in route but no sign-out route.

The Fluent initializer restores the browser's theme preference (system by
default); the header menu sets light, dark or system via `IThemeService`. The
first-paint script reads Fluent's saved mode only to match the browser canvas
before the initializer runs. There is no second preference store. Leave
`use-reboot`, the app's scoped CSS bundle (which imports the library bundle),
and `FluentProviders` in place.
Choose Fluent UI Blazor v5 components for controls, navigation and feedback;
reserve HTML for semantics and native browser contracts. Use Fluent design tokens
for layout overrides. Check APIs with the Fluent UI Blazor skill and MCP, then
confirm against the installed package: the skill also covers v4, and the server
can document a different v5 minor version.

Use the built-in spacing helpers and common styles before adding CSS. Keep
application CSS for composition (responsive columns, readable widths, overflow),
the Clarity masthead color, focus targets and disconnected/reconnect states.
Let Fluent style its own grid cells, row states, inputs and buttons. Local
setup is an operator checklist, not a wizard: the browser cannot configure
SQL, apply migrations or grant itself access.

Home cards, page headings, tabs and form layouts now use native Fluent Grid,
Stack, Card and Tabs parameters. The remaining stylesheet rules cover skip-link
positioning, the masthead brand, the navigation surface specificity, long account
identifiers, minimum-width/scroll containment for wide grids, a wrapping paginator,
code wrapping and Blazor's disconnected banner. `FluentConventionTests` protects
that selector allowlist and rejects native-control replacements and conflicting
grid width strategies. Semantic sections, lists, code and HTTP forms remain valid:
header search is a progressive GET, while Development persona changes require a
real antiforgery-protected POST and a full identity reload.

Ordinary grids use Fluent's single-line, medium-height rows with its native
vertical centering. `GridTemplateColumns` defines directory tracks; other grids
use native auto-fit and column widths. Sortable headers expose Fluent's column
menu, while secondary row actions use the shared overflow menu. Long names have
native column tooltips. Wide tables scroll inside their own container rather
than widening the page. Rich evidence/history/export grids explicitly enable
multiline so lists, reasons and expanded observations are not clipped. Fluent
5.1's multiline cells are top-aligned; the column `Align` option is horizontal,
not a vertical-centering API. Do not override the library's cell CSS to hide that
distinction.
Do not combine grid tracks with column `Width`: Fluent 5.1 rejects that combination
at render time. Use spacing helpers or a standalone CSS keyword such as
`Margin="auto"`; Fluent does not accept `Margin="0 auto"`.

Forms share `FormLayout` (vertical FluentStack) and `FormRow` (wrapping FluentStack
with bottom-aligned fields/actions). Native field margins are reset through their
`Margin` parameter, not global input selectors. Preserve visible keyboard focus,
including the main-content skip target and Fluent tab panels.
Inline `FluentDialog` uses the native `size="medium"` attribute. `DialogSize`
belongs to DialogService options, not the inline component: passing
`Size="DialogSize.Medium"` silently emits an invalid native attribute and loses
the drawer width preset. Browser checks cover the actual shadow-dialog width.

For a read-only browser layout sweep, use Node 22+ and an already installed
Chromium browser, with a SQL-backed Development preview and a synthetic project
to which all four local personas have explicit membership:

```powershell
node tools\ui-smoke.cjs http://127.0.0.1:5081 <synthetic-project-id> <optional-screenshot-directory>
```

The script checks every listed route as manager, reader, consultant and platform
administrator in both themes at 1460px, 390px and 375px. It detects page overflow,
clipped interactive grid controls, invalid tab selection, hidden active panels,
unintended multiline defaults, grid errors, em dashes and broken menu/help keyboard
activation and dismissal. Full-history grids retain
their deliberate multiline layout. Set `CLARITY_TEST_BROWSER` to an existing
Chromium executable if automatic detection fails. No browser package is installed.
The sweep also verifies requested deep links, native dialog bounds and keyboard
dismissal without saving form data. An optional fourth argument runs one focused
check: `planning` (populated timeline interaction and read-only details), `dialogs`,
`deletion` (manager project deletion guidance), or `scenarios`
(manager and reader on project list, discovery, coverage and inventory, plus the
target inventory unless the project is audit-only). Run `scenarios` once per
scenario project. This is not a substitute for a screen-reader audit or
populated states absent from the chosen project.
Normal navigation may record authorized read-access audit events. A geometry pass
is not proof of content: selected native tab IDs must match actual tabs and their
panels must be visible. In Razor, string parameters need an explicit expression
(`ActiveTabId="@_view"`), not a literal field name.
Append `dialogs` after the screenshot directory to run only the unsaved client
wizard and dossier creation checks while investigating keyboard or sizing issues.

### Stable review previews

Do not leave a review server running against an actively edited worktree's static
assets. Development can serve changed CSS immediately while its compiled Razor
markup still belongs to an earlier build. Publish a coherent snapshot into a
separate, ignored output directory and run it with that content root:

```powershell
dotnet publish src\Clarity.Web -c Release -o <absolute-preview-directory>
dotnet <absolute-preview-directory>\Clarity.Web.dll `
  --contentRoot <absolute-preview-directory> `
  --environment Development --urls http://127.0.0.1:5081
```

Keep private connection settings in the process environment. Replace only the
owned preview process after checking the new snapshot, and record whether it
represents a committed SHA or work in progress. Never serve a local Development
preview on a public interface.

The navigation rail separates application destinations from English reference
guides. An authorized project adds direct links to its collections, matching
review and decision register. On narrow screens the same navigation opens from the header menu.
Inventory keeps search visible and groups the optional filters behind **Filtres**;
opening a filtered URL reveals the active criteria.

Discovery provides **Connexions**, **Collectes** and **Couverture** for existing
source or target environments. A planned target cannot be collected. AD script
requests and their separate downloads require SQL. Result uploads and background
processing also require private Blob Storage. Graph additionally requires the
managed-identity certificate configuration in
[the connector guide](connectors/microsoft-graph.md). Nothing deploys automatically.
Published collections feed the inventory, matching and project overview. The
project list shows the most recent collection with a published section, the number
of its published sections marked partial or failed, and whether a target is declared.
Search results and available actions reflect the current workspace membership.

Use **Collectes** to select AD sections and a domain/OU, create a request and
download the immutable script ZIP plus separate `parameters.json`. Run the displayed
command on an authorized AD machine, then upload **result.zip**, not the script
ZIP. Preview the observed scope, counts and errors before explicit confirmation.
Another authorized consultant can upload and confirm the result from a different
machine. Requests retain their identity and history in the dossier.

For Graph, a workspace manager declares/reuses a connection for an existing M365
environment with a real tenant GUID. A consultant tests section permissions and
launches selected sections. Grant `Organization.Read.All` for observed-tenant
verification in addition to section-specific rights. Local personas need real
stored workspace membership for jobs; the worker never fabricates membership.

**Recharger** refreshes persisted jobs and section history. Retry failed/cancelled
jobs to resume prepared work without duplicate publication; launch another Graph
collection to obtain fresh source data. **Couverture** preserves links to the last
valid source ZIP through pending/failed updates and distinguishes unknown from
known zero. The preview shows source-key changes, not Lot 3 matching decisions.
Read-only members can inspect/download, but cannot collect, upload or confirm.

SQL-dependent tests require `CLARITY_TEST_SQL` pointing to a disposable SQL Server
or Azure SQL database. Tests may create and remove test databases. Without the
variable, SQL tests report a clear skip. Unit tests need no SQL service.

Use environment variables or .NET user-secrets for private configuration; never
commit connection strings with credentials, real tenant identifiers or customer
data. Production uses Entra authentication and managed identities.

## Synthetic local scenarios

The optional `tools\Seed-LocalDemo.ps1` command loads **one fictional client per
scenario**, not one client per test case: Contoso (tenant-to-tenant), Relecloud
(carve-out), Adventure Works (carve-in), and Fabrikam (audit). It creates four active
dossiers and one empty archived audit dossier under the same Fabrikam client.
Source/target environments reuse 16 fictional people; the five local personas
remain below the global limit of 50. Fixtures include disabled/guest users,
included/excluded/undecided scope, partial/failed sections, a planned target and a
target with a complete, known-zero user section. Each active dossier also receives
a synthetic planning: assessment, current preparation, future waves and milestones
for migrations, or analysis and restitution for the audit. Plans include role-based
owners, all four statuses, effort, dependencies, one intentional scheduling warning
and an undated task. The pilot wave uses the existing `Vague pilote` scope label.

Start Development with `DevelopmentDemo__Enabled=true` and a local integrated-auth
SQL connection to **ClarityDev**, then run the script against its loopback URL.
It obtains antiforgery protection and uses the explicit platform-administrator
persona. The endpoint is absent in Testing/Production and without the opt-in.
It refuses other databases/servers and any existing client outside its current
deterministic scenario set. It never resets or deletes a database; replacing an
older dataset requires a separately authorized reset of ClarityDev and explicit
migrations first.

The synthetic packages use the versioned Discovery catalog and normal publication
and scoping services. Their provenance identifies simulated data. Replaying the
command preserves completed scenarios; it does not overwrite subsequent user
edits. No tenant, Graph endpoint, script or Blob service is contacted, and no fake
source ZIP or export artifact is created. OneDrive/GPO types and namespaces match
their collectors. Fields not supplied by those collectors remain unknown rather
than receiving invented names.

Planning has its own versioned identifiers and completion checkpoint. An explicit
rerun backfills old demo dossiers with empty planning even when their inventory
seed is complete. A verified, untouched partial planning seed resumes with stable
dates anchored to its first attempt. Nonempty user plans, edited partial seeds,
archived dossiers and completed seeds are preserved. Clearing a completed plan
does not opt it back into seeding. The response reports `plansSeeded` and
`plansPreserved`; the latter includes already-completed or intentionally skipped
plans. No planning is inserted into ordinary or production dossiers, and no
automatic seed runs on startup.

With the explicit seed complete, verify the timeline in both themes and across
the four personas at desktop and narrow widths:

```powershell
node tools\ui-smoke.cjs http://127.0.0.1:5081 <synthetic-project-id> artifacts\planning-captures planning
```

The focused sweep asserts expected task content, visible timeline/list panels,
group expansion, scale changes, Today/Fit navigation, read-only fields, keyboard
opening and dismissal, focus return, label containment and row alignment. It
does not save form changes. Platform-administrator project access is checked from
explicit membership, never inferred from the platform role. Use isolated publish
output for persistent review previews as described above.

## Health and telemetry

`/health/live` checks the running host without dependencies. `/health/ready` returns
503 until SQL and all three private Blob containers are reachable. Configure
`Storage__BlobServiceUri` with the HTTPS service endpoint. Blob authentication uses
`DefaultAzureCredential`; `AZURE_CLIENT_ID` selects the user-assigned identity in
Azure. Local Blob checks require an already authenticated developer credential.
Neither endpoint returns configuration, exception text or inventory.

Logs are JSON with a generated W3C trace/correlation ID returned in
`X-Correlation-ID`. Only Clarity-owned, sanitized log messages are enabled.
OpenTelemetry records HTTP status/duration and UI operation spans, and the
`Clarity.Publication` stage spans (name and duration only); it intentionally
does not auto-instrument SQL, outbound HTTP, authentication or framework logs that
could include query strings, exception contents or customer data. New telemetry
must follow this allowlist approach, not export then redact. No request body,
header, path, query, principal or exception message is captured.

Set `APPLICATIONINSIGHTS_CONNECTION_STRING` to enable the Azure Monitor trace,
metric and log exporters. Without it, telemetry remains local and makes no Azure
Monitor connections. App Service auto-instrumentation must remain disabled to
avoid a second, unredacted instrumentation pipeline.
