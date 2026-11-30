# Application sign-in export

`Clarity.ApplicationSignins.2.0.0.kql` is a reviewable Log Analytics query,
not a connector or an execution feature. Run it externally with read access to
the selected workspace and `SigninLogs`, then export its result as UTF-8 CSV.
Set the tenant, exclusive UTC window, optional exact user-domain filter and
excluded application-owner tenant IDs before execution. The example uses only
synthetic identifiers. The importing consultant must attest the scope; CSV
metadata is not authenticated tenant evidence.

The query counts interactive user sign-in events by **client** `AppId`. It does
not cover non-interactive user, workload/service-principal or managed-identity
sign-ins, prove successful application use, identify the accessed resource, or
prove effective access. `ResultType` separates success, failure and unknown
outcomes. A missing application means no event was observed in this scope, not
that the application is unused. Domain and owner exclusions further narrow
coverage. Unique users are counted by stable `UserId`, falling back to normalized
UPN when no ID is present; these are source observations, not resolved inventory
members.

`IncludeUserDetails` defaults to `false`. A `true` value outputs an optional,
bounded user sample; obtain explicit consent before importing it. Aggregates are
computed independently of that sample. `Complete` means the query sampled all
identifiable users in the selected results, not that sign-in or dependency
coverage is complete. `Truncated` means the sample reached its limit. A CSV with
only headers is an empty observed set, not evidence that the tenant is empty.

The versioned query and contract have synthetic automated checks only. They have
not been executed against a live Log Analytics workspace in this repository.
