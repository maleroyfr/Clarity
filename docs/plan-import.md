# Timeline workbook import

The **Planning** tab imports an existing chronogramme from an Excel workbook
(`.xlsx`). The decision and its limits are recorded in
[ADR 0002](adr/0002-project-planning.md). This is not a versioned report profile
(see [import-profiles.md](import-profiles.md)): it reads layouts produced by hand
and always shows a preview before anything is saved.

## Expected data

A visible sheet whose header row (within the first 20 rows) names a task column
and at least one other known column. Headers are matched without case or accents:

| Field | Accepted headers |
| --- | --- |
| Name | Tâche, Tâches, Tâches à accomplir, Task(s), Activité(s), Étape(s), Libellé, Nom, Name, Intitulé |
| Action (runbook) | Action, Actions |
| Owner | Responsable(s), Who, Qui, Owner, Acteur, Porteur |
| Status | État, Statut, Status, Avancement |
| Effort | Durée, Duration, Charge, Effort |
| Notes | Commentaire(s), Comment(s), Remarque(s), Note(s) |
| Start, end | Début, Date de début, Start (date), Date; Fin, Date de fin, End (date), Échéance |
| Kind | Type, Nature (phase, lot, vague, wave, jalon, milestone, tâche, task, action) |
| Parent | Phase, Lot, Parent |
| Wave label | Vague, Wave |

Three layouts are recognized:

- **Week grid.** Columns right of the text fields carry ISO week numbers (`S16`,
  `W16`, `Semaine 16`), merged or repeated over the days, optionally with a row of
  day letters (`L M M J V` or `M T W T F`). Any non-white fill in a row marks the
  days of that element. Week numbers have no year: the user gives the year of the
  first week, and a smaller week number later in the row moves to the next year.
  A single column per week covers the whole week.
- **Date grid or list.** Date cells as column headers (one column per day or per
  week), or explicit start and end columns.
- **Runbook.** A `Tasks` column opens a phase and `Actions` rows are its tasks.

Elsewhere, a row in bold (or with kind phase or wave) opens a phase and following
rows are its tasks; a kind of milestone with a date gives a milestone. Tasks before
any phase are grouped under a phase named after the sheet.

Statuses accept French and English synonyms (à faire, en cours, terminé, bloqué,
done, WIP, OK, KO...). Unknown values import as *to do* with a warning. Efforts
accept `h:mm`, Excel time values, `1h30`, `45 min` or decimal hours.

## Processing and rights

- Reading the preview and importing need `Qualify` on an active project.
- The file (5 MiB at most, 2,000 rows read, 500 elements per project) is read in
  memory with ClosedXML. Formulas are not evaluated: cached values are used.
  Nothing from the workbook is stored except the imported elements, and cell
  values are never logged.
- The import runs in one transaction. Identifiers derive from the operation
  identifier, so a replay returns the same count without duplicates. *Replace*
  first deletes all elements and dependencies of the project. A wave whose label
  is already planned is imported as a phase. The audit records `Plan.Imported`
  or `Plan.Replaced`.

## Coverage limits

- Dependencies, hidden rows, comments, conditional formatting and the meaning of
  individual colours are not imported.
- Ambiguous week grids (unexpected day letters or column counts) are imported with
  a warning to check the year and dates.
- Tested with ClosedXML 0.105.1 on synthetic workbooks only (French week grid,
  English runbook); see `tests/Clarity.Infrastructure.Tests/PlanImportTests.cs`.