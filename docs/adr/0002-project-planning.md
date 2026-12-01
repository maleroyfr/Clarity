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

- **Elements.** A `PlanItem` is a phase, a wave, a milestone or a task with a name,
  dates and notes (2,000 characters). A milestone has one date; a wave a start and
  an end; a phase or task is undated or ends on or after its start (a task without
  an end lasts one day). A project holds at most 500 elements.
- **Outline.** Client chronogrammes group tasks under phases. Tasks and milestones
  may have a parent, a top-level phase or wave; a task always has one. There is a
  single level of nesting. Top-level elements are ordered by date then position,
  children by position. An undated phase spans its dated children. Deleting a
  parent deletes its children.
- **Runbook fields.** Every element has an optional owner (free text, 200
  characters, never linked to an identity), a status (to do, in progress, done,
  blocked) and an optional effort in minutes, shown as `h:mm` as in migration
  runbooks. There are no percentages, resource levelling or calendars.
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
- **UI.** A **Planning** tab opens on **Chronogramme**, with a compact sticky
  identity rail, collapsible phase/wave groups and day/week/month scales. Completed
  groups start collapsed; their children remain available through expansion.
  Today includes and scrolls to the current date; Fit restores the plan period
  and chooses a scale using the available timeline width. Extremely wide ranges
  show an explicit scale warning, never a partial chart. Day scale shows working
  days under ISO week numbers like client spreadsheets. Current phases and the
  next milestone appear above the view switch. The **Liste** alternative retains
  server-side search, sorting and pagination with fewer primary columns; full
  names, notes, parents, effort and predecessors remain in item details. The
  overview shows the top-level elements and milestones in progress and the next
  one; tasks stay in the timeline.
- **Gantt rendering.** Fluent UI Blazor v5 has no Gantt or timeline component, and
  `FluentDataGrid` cannot span a bar across date columns. The Gantt is a read-only
  ARIA table (`role="table"`, row headers, `aria-colspan` on bars) laid out with
  CSS grid and scoped CSS on Fluent theme tokens. Native Fluent buttons open the
  existing editor from the timeline; readers and archived projects get disabled
  fields without mutation actions. List row actions use the same editor. Colors
  identify groups, diamonds identify milestones, and status text and dependency
  warnings remain readable independently of color. No drag-and-drop or automatic
  rescheduling is introduced. Fluent buttons have no width/truncation parameter;
  chart label slots are constrained to the rail width without changing shared
  controls or grid cells.
- **Import.** An existing `.xlsx` chronogramme can be imported (see
  `docs/plan-import.md`): a week grid with coloured cells, a date-column list or a
  runbook. The file is read in memory, previewed with warnings, and imported in
  one transaction. Identifiers derive from the operation identifier, so a replay
  changes nothing. *Replace* deletes the existing timeline first. Waves whose
  label is already planned become phases. The import is audited as
  `Plan.Imported` or `Plan.Replaced`. The workbook is not retained.
- **Export.** The Excel workbook gains a **Chronogramme** sheet when the project
  has a timeline, and a **Gantt** sheet drawing the dated elements as filled cells
  under ISO weeks. The timeline enters the export selection digest, so an edit
  after launch supersedes the pending export. The digest field is omitted when the
  project has no timeline, so existing selection hashes are unchanged.

## Limitations

- Dependencies, formulas, conditional formatting and per-cell colours meaning are
  not imported; any non-white fill marks a period.
- A week grid without year relies on the year chosen for its first week; later
  weeks with a smaller number move to the next year.
- Timeline edits use the form, not dragging or resizing bars. Narrow viewports
  retain internal horizontal scrolling when even month columns cannot fit.

## Consequences

Wave labels gain dates without a new scope concept, and exported waves reconcile
with scope decisions. Teams needing detailed task tracking keep their project tool;
Clarity remains the reference for what each wave contains and when it runs.
