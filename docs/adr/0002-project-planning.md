# ADR 0002: Project timeline (chronogramme) inside Clarity

Status: Accepted

## Context

Migration projects are planned with a timeline (chronogramme) of phases, waves and
milestones, today maintained in Excel next to Clarity. Clarity already records the
wave of every scope decision (`ScopeDecision.Wave`, free text), but nothing dates
those waves. Consultants copy wave contents into Excel by hand, and the two drift.

Full project management (tasks, assignees, progress, resource levelling) is not in
the specification and is well served by existing tools.

## Decision

Add a light, dated timeline per project, edited in Clarity and exported to Excel.

- **Elements.** A `PlanItem` is a phase, a wave or a milestone with a name, a start
  date, an end date (none for a milestone, on or after the start otherwise) and
  notes (2,000 characters). A project holds at most 500 elements. There are no
  tasks, assignees, percentages or manual ordering: elements are ordered by date.
- **Waves.** A wave element carries the exact label used by scope decisions
  (`WaveLabel`, unique per project). This is the only link: the timeline shows the
  objects included and to arbitrate for that label, and lists the labels used by
  decisions that have no dated wave yet. Renaming a wave element never rewrites
  scope decisions.
- **Dependencies.** `PlanDependency` records finish-to-start edges between elements
  of the same project. Cycles and self-edges are refused. A successor that starts
  before its predecessor ends is shown as a warning, never blocked.
- **Isolation and authorization.** Both tables carry `WorkspaceId`, composite
  foreign keys `(WorkspaceId, Id)`, EF query filters and SQL row-level security.
  Reading needs `Read`; creating, editing, deleting and linking need `Qualify` on an
  active project. Saves are idempotent by operation identifier and versioned by
  revision; every mutation writes an audit event. Project deletion removes the
  timeline.
- **UI.** A **Planning** tab on the project lists the elements in a grid with an
  editor panel, and the overview shows the elements in progress and the next one.
- **Export.** The Excel workbook gains a **Chronogramme** sheet when the project
  has a timeline. The timeline enters the export selection digest, so an edit
  after launch supersedes the pending export. The digest field is omitted when the
  project has no timeline, so existing selection hashes are unchanged.

## Deferred

- A visual Gantt view in the Planning tab.
- Importing an existing Excel chronogramme.

## Consequences

Wave labels gain dates without a new scope concept, and exported waves reconcile
with scope decisions. Teams needing detailed task tracking keep their project tool;
Clarity remains the reference for what each wave contains and when it runs.
