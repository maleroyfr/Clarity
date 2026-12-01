# Applications and SSO collector 1.0.0, catalog 1.1.0

This Lot 4 family adds Graph metadata, explicit app-role assignments and a
consultant SSO qualification on application/service-principal object sheets.
It does not establish effective SSO, effective access or migration readiness.
The original French specification remains authoritative.

## Authentication and prerequisites

Use the existing [server Graph certificate flow](microsoft-graph.md). The
collector application, interactive sign-in application and deployment identity
remain separate. No new credential store, consent flow or local fallback exists.
`clarity.graph.applicationsSso` has its own workspace/tenant Connection, section
selection and access checks; it shares the configured collector identity and
the Microsoft.Graph tenant concurrency key with Entra and Intune.

An administrator grants **application**, not delegated, permissions:

| Operation | Least required read-only application permission |
| --- | --- |
| Verify the actual tenant using `GET /v1.0/organization?$select=id` | `Organization.Read.All` |
| Registrations, service principals, explicit app-role assignments and owners | `Application.Read.All` |
| Delegated permission grants, only when that section is selected | `Directory.Read.All` |

`Directory.Read.All` is a broad read permission and is needed only for the
separately selected delegated-grant section. It must be explicitly reviewed and
consented; it is not required for the other sections. No write permission is
requested. Users and groups may remain unresolved without separate Entra
collection permissions; those permissions are not prerequisites for retaining
typed references. The collector's `.default` token reflects actual administrator
consent; adding a Connection or selecting a section does not grant consent.

Discovery access tests read each section's exact selected metadata, then one
sample resource's assignment or owner navigation. An empty parent sample is
explicitly *not tested* for that navigation. A successful sample cannot certify
all resources. A tenant mismatch prevents collection.

## Exact endpoint and coverage matrix

Only public-cloud `https://graph.microsoft.com` **REST v1.0** GET requests are used.
The following paths include every initial query's `$select` fields. Paging
follows Graph-provided `@odata.nextLink` within the bounded v1.0 transport.

| Stable section | Actual initial endpoints | Canonical observations and relationships |
| --- | --- | --- |
| `applicationsSso.applications` | `/v1.0/applications?$select=id,displayName,appId,signInAudience,isFallbackPublicClient,identifierUris,web,spa,publicClient,appRoles,api,requiredResourceAccess` | `application`, primary `microsoft.graph` object ID; reported client `appId` is an alternate reference; selected configuration is normalized as described below |
| `applicationsSso.servicePrincipals` | `/v1.0/servicePrincipals?$select=id,displayName,appId,servicePrincipalType,appOwnerOrganizationId,applicationTemplateId,accountEnabled,appRoleAssignmentRequired,preferredSingleSignOnMode` | `servicePrincipal`, its own primary `microsoft.graph` object ID; `servicePrincipalForApplication` points to typed `application` / `appId` |
| `applicationsSso.appRoleAssignments` | `/v1.0/servicePrincipals?$select=id`, then `/v1.0/servicePrincipals/{id}/appRoleAssignedTo?$select=id,appRoleId,principalId,principalType,resourceId,createdDateTime` | `appRoleAssignment` with opaque assignment ID and listed fields; `appRoleAssignmentPrincipal` points to the typed principal; `appRoleAssignmentResource` points to the resource service principal |
| `applicationsSso.applicationOwners` | `/v1.0/applications?$select=id`, then `/v1.0/applications/{id}/owners?$select=id` | `applicationOwner` to a user, service principal, or unresolved directory object |
| `applicationsSso.servicePrincipalOwners` | `/v1.0/servicePrincipals?$select=id`, then `/v1.0/servicePrincipals/{id}/owners?$select=id` | `servicePrincipalOwner` to a user, service principal, or unresolved directory object |
| `applicationsSso.delegatedGrants` | `/v1.0/oauth2PermissionGrants?$select=id,clientId,resourceId,principalId,consentType,scope` | `oauth2PermissionGrant` with explicit client, resource, optional user and normalized scope names; links to those objects remain typed and may be unresolved |

Role-assignment nodes preserve multiple assignments between the same endpoints.
`User`, `Group`, and `ServicePrincipal` map to distinct canonical types. Unknown
or null principal type retains `directoryObject` plus the original reported value,
and makes the section Partial. Missing/invalid mandatory IDs reject that row;
a resource ID different from the parent produces a sanitized section error.
The all-zero `appRoleId` is preserved as a default assignment, not interpreted as
an unknown ID. No group expansion or transitive access relationship is generated.

Application role and exposed OAuth scope evidence retains only stable IDs, values,
enabled state and role member types or scope type. Requested permissions retain
resource appId, role/scope kind and permission ID; these are requests, not grants.
Sets are normalized and sorted, so a response-order change is not a configuration
change. Display names, descriptions and unrelated manifest fields are discarded.
Identifier and platform-specific redirect URI values are retained only as
SHA-256 hashes of the exact strings. These hashes help identify a change, but
cannot recreate or display the original URI; a consultant must obtain and review
the target values independently. Missing and null fields remain unknown rather
than becoming empty arrays.

Owner endpoints retain only IDs and directory-object types, not user properties.
Unknown types make the section partial. Delegated grants are separate from
requested permissions and application app-role assignments. An all-principals
grant is not expanded into individual users; a missing or contradictory consent
type makes the section partial. These observations do not prove effective access.

GUID-valued IDs are normalized; assignment IDs remain opaque. Application object
ID, service-principal object ID and client appId are never interchangeable.
The existing typed alternate-key projection normalizes appId and can resolve a
stable appId reference when the local registration arrives later. Resolution
never crosses environments or workspaces. A foreign-home-tenant app registration
stays unresolved; it is not created from a service principal's client ID.
The earlier `entra.applications` basic section remains compatible and selectable.
It does not acquire this family's richer SSO coverage or permissions checks.

Missing metadata is not synthesized. Explicit null remains null, notably for
`preferredSingleSignOnMode`: older SAML apps and OIDC apps can have no mode
reported. `accountEnabled` and `appRoleAssignmentRequired` describe configuration,
not successful sign-in. The selected platform properties can contain URLs in
transit; only the redirect hashes are retained. No raw URLs, `passwordCredentials`,
`keyCredentials`, certificate data, tokens, SAML settings/payloads, sign-in logs,
conditional-access policies or content are retained,
even when unsolicited response fields contain them.

## Publication and incomplete coverage

Each section uses full paged reads, not delta. A child failure preserves valid
assignment observations and continues with other visible resource principals.
Errors are deduplicated sanitized codes, without response bodies. Complete means
the declared metadata traversal completed, not effective access or visibility
outside the queried scope. Empty successful sections report zero; failed sections
report unknown counts. Every result carries `SsoMetadataOnly`, preventing omission
from becoming negative evidence, including assignment removals (which can suffer
Graph replication delays).

The existing transport enforces four HTTP attempts, a maximum 60-second
Retry-After, 1,000 pages per traversal, 2 MiB per page and 128 MiB per session.
This collector additionally bounds parents/objects to 100,000 and relationships
to 150,000; canonical ZIP limits still apply. No beta fallback is attempted.

Authorized durable jobs recheck membership and actual tenant, stage allowlisted
canonical data in private Blob storage and publish via atomic `PublicationService`.
Prepared-run retry and publication idempotency are unchanged. Partial/failed
sections retain prior valid observations and links. The shared projection still
prefers complete observations over incomplete ones for a previously known field;
partial observations remain visible in history and can fill unknown fields.

## Consultant qualification journey

Open an application or service-principal in **Inventaire** and use **Qualification
des dépendances SSO**. A consultant/manager selects a dependency assessment
(to qualify, retain/adapt, or no dependency retained), a qualified mode and a
required justification describing the systems/populations/dependencies. Add an
available ticket/workshop reference and optionally select a published observation
of this same object. Evidence references are text only: no URL fetch, external
content upload or trust assertion. A missing reference is displayed explicitly.

The specification's `Assessment` entity is implemented as append-only numbered
revisions, using the existing project authorization, project transaction lock,
reason validation and revision-conflict conventions. It is not a second Graph
producer or an inventory relationship. Each revision retains workspace, project,
object, environment, stable author tenant/object IDs, server UTC date, value,
protocol, justification and optional proof. Current state and SQL-paged history
reauthorize Read; mutations reauthorize Qualify and require an active dossier.
Readers cannot write, and platform administration confers no inventory access.
Evidence must belong to a published observation of the same object/environment.
Operation IDs deduplicate exact retries and reject changed payloads or actors.
Stale revisions or metadata fingerprints reject the mutation atomically.

Source application and service-principal sheets also allow a consultant to record
an explicit priority and responsible owner, independently of SSO qualification.
Priority defaults to "to qualify" until recorded, a reason is required and an
unspecified owner remains visible. Revisions and authorization use the same
assessment mechanism. The decision register and qualification exports include the
latest priority. Usage changes do not revise or invalidate it, and priority
does not determine scope. This applies to audit-only projects as well as migrations.

The application prioritization tab lists source inventory objects, including
those without a usage observation. It shows each object's priority, owner,
scope and wave beside the most recently confirmed usage snapshot for that
environment. The declared window and format are shown; counts from different
snapshots are never combined. A current unambiguous AppId and a single source
row are required to attribute a count. When both an application registration
and service principal resolve to that AppId, counts appear on the registration
only, while both objects retain their separate decisions. Missing, ambiguous
and duplicate observations are not zeros and are shown as unattributed.

For imports with explicit user-detail consent, the bounded preview shows at most
50 sampled observations for the selected application filter. A uniquely resolved
same-environment user links to its inventory object and its current scope decision
and wave, if recorded. Unmatched and ambiguous users are not assigned a scope.
These decisions are not evidence that a user has migrated, and the sample is not
configured access or complete population coverage.
When an application is selected, the preview groups consented samples by current
scope: included, excluded, or still to confirm. Alongside them it lists up to
50 resolved direct application-role assignments for the uniquely resolved
service principal. Assignments are separate configuration evidence, groups are
not expanded, and neither an empty list nor the sampled sign-ins proves effective
access or a completed migration.

For declared migration targets, the same object sheet records separate
target-specific preparation and verification revisions. A preparation records
the proposed action, justification, owner and outstanding prerequisites.
Verification is a separate consultant statement; a generated script is not
proof that recreation or functional testing succeeded. Configuration and
functional verification require an existing target, a validated correspondence,
current preparation and a reviewed evidence reference. Audit-only projects do
not expose the target workflow. Revisions and review flags remain in the existing
decision register and exports, with separate identities for each target.

The target-specific basis compares source and linked configuration, target
correspondence and configuration, dependency qualification, application scope,
and scope decisions for resolved directly assigned users and groups. Changes
in a usage snapshot never invalidate these decisions. Missing assignment evidence
cannot prove that a previous change was reverted. Review explanations identify
the changed evidence without storing original redirect URIs.

A version-2 decision basis includes appId, audience, service-principal type,
enabled state, assignment requirement, configured SSO mode, recreation-relevant
application configuration and supported owner, assignment and grant relations.
Only fields and relations from complete sections without data-quality warnings
are compared. The `SsoMetadataOnly` caution remains visible but does not prevent
comparison of the explicitly collected configuration and relationship sets.
Equivalent refreshes, display-name changes, missing or partial evidence, and
conflicting values do not create a review or clear an existing one without
complete evidence of reversion. A newly available field requires the
consultant to complete the basis with a justified revision; a legacy assessment
is never silently rebased. A proven deletion is reviewable, but absence from an
incomplete scope is not. Revisions and proof are never overwritten by Graph.
Assignments and populations remain configured evidence, not proof of effective
access. Observed-usage snapshots and changes in traffic or observation windows
never invalidate an SSO decision. External dependencies still require
consultant review: this is not an automated access assessment. Manual
qualifications never enter Graph coverage counters, current Graph property
projections, association validation or effective-access calculations.

The qualification mode also distinguishes OAuth client credentials and managed
identities from interactive SSO. A managed identity belongs to its Azure resource;
the mode does not imply it can be cloned as an app registration. Redirect and
identifier URI values are retained as hashes, not readable URLs. Unsupported
federation, provisioning and policy settings require separate evidence and
consultant review.

For migration projects with an existing target tenant, a consultant can confirm
an observed application or service-principal counterpart of the same type.
Selection is explicit, never based on a display name or an assumed matching
appId. The source-target mapping uses the existing decision history, requires a
justification and rechecks the current evidence before confirmation. A material
change in either recorded basis sends the mapping to review; another comparison
does not replace this manual decision. The review preview identifies changed
source and target facts, and a reconfirmation rejects a stale preview rather than
silently rebasing it. Comparable collected field observations are linked as
mapping proof; relationship sets remain summarized in the recorded basis.
The correspondence does not establish that
the application was recreated, configured, or tested. Audit-only projects do
not offer target correspondence.

For migration projects, a consultant can download a text dossier for a source
application and a declared existing or planned target. The download reauthorizes
the export, is audited, and contains only recorded source configuration,
decisions and target correspondence plus a manual checklist. Missing or
conflicting information stays explicit; hashed URI evidence cannot recover
the original values. It includes no generated script, user-level usage details,
credentials or readiness assertion. This document does not record preparation
or target verification and is not available in audit-only projects.

For an observed third-party enterprise application with an unambiguous AppId,
publisher tenant and service-principal type, and an existing distinct target
tenant, the dossier panel offers a separate versioned PowerShell 7 script.
Download is authorized and audited; it contains no credentials or embedded IDs.
The copied command uses `-WhatIf`, and execution outside Clarity requires explicit
confirmation after independent review of the publisher, target and multitenant
availability. Azure CLI `az account show` checks the active tenant, `az ad sp list
--all --filter` checks for an existing principal, and `az ad sp create --id` creates
one only if absent. Invalid lookup results stop the script; after an unverifiable
creation response, check the target before retrying. The operator must have
directory rights to read and create the service principal in the target tenant;
the exact role and publisher restrictions depend on tenant policy. This does not
configure SSO, credentials, permissions, consent, assignments or cutover and does
not verify readiness. Registrations, first-party applications, managed identities,
planned targets and audit-only projects are not supported by this script.

The script has been tested with PowerShell 7 and Pester 5.7.1 using mocked Azure
CLI responses only; no Azure CLI version or live tenant execution is certified.
Review the installed Azure CLI version and tenant permissions before use.

Apply the additive `SsoAssessments` migration explicitly; existing data is not
rewritten. It includes composite workspace/project/environment/object/proof
foreign keys, global EF filtering and SQL filter/block predicates. Azure deployment
remains gated by `vars.AZURE_DEPLOY_ENABLED == 'true'`.

## Validation and live-pilot limits

Tested versions: .NET/EF Core 11, Microsoft Graph REST v1.0 **synthetic HTTP
fixtures only**. `GraphTests.ApplicationsSso.cs` supplies synthetic registrations,
service principals, typed assignments, unknown types, null modes, forbidden pages
and unsafe continuations. Its SQL cases drive Graph jobs through Blob staging,
publication and later reference resolution, partial and empty refreshes, authored
assessment history, replay/stale conflicts, proof validation, reader/revoked/admin
denials and SQL isolation even with EF filters disabled. Web tests exercise the
French sheet and consultant versus reader controls.

```powershell
dotnet test --project tests\Clarity.Infrastructure.Tests -c Release --filter 'FullyQualifiedName~GraphTests.Sso|FullyQualifiedName~DiscoveryModelTests'
dotnet test --project tests\Clarity.Web.Tests -c Release --filter 'FullyQualifiedName~SsoQualificationTests'
```

SQL cases explicitly skip locally without `CLARITY_TEST_SQL`; CI executes them
against disposable SQL Server and checks the migration bundle twice. No tenant
consent, live response completeness, sovereign cloud, real sign-in, app-role
replication timing, Key Vault rotation or pilot-scale throughput is certified.
The user-led pilot must consent the exact read grants, verify representative
SAML/OIDC/managed-identity and group/application assignment responses against the
tenant, review empty/denied scopes, and inspect publication/qualification proof.
Keep all real tenant data and credentials out of this public repository.

Official API references:
[applications](https://learn.microsoft.com/graph/api/application-list?view=graph-rest-1.0),
[service principals](https://learn.microsoft.com/graph/api/serviceprincipal-list?view=graph-rest-1.0),
[application owners](https://learn.microsoft.com/graph/api/application-list-owners?view=graph-rest-1.0),
[service-principal owners](https://learn.microsoft.com/graph/api/serviceprincipal-list-owners?view=graph-rest-1.0),
[delegated grants](https://learn.microsoft.com/graph/api/oauth2permissiongrant-list?view=graph-rest-1.0),
[SSO mode semantics](https://learn.microsoft.com/graph/api/resources/serviceprincipal?view=graph-rest-1.0),
[resource app-role assignments](https://learn.microsoft.com/graph/api/serviceprincipal-list-approleassignedto?view=graph-rest-1.0).
