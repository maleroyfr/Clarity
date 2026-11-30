# Clarity contributor instructions

- `docs/specification.md` is the authoritative product reference; preserve its
  original French text. Record local choices in English in README/ADRs.
- Code, identifiers and documentation are English. Business UI text comes from
  `.resx` resources with `fr-FR` as default. Keep Discovery and Microsoft names.
- Write production UI copy: short French labels and action verbs, consistent
  business terms, no tutorial paragraphs or implementation chatter in the main
  workflow. Put secondary explanations in Fluent contextual help or guides.
  Keep prerequisites, consent, permission boundaries, destructive consequences,
  actionable errors and accessible names explicit.
- Do not use em dashes (U+2014) in new UI text, documentation or replies. Use a
  comma, colon, parentheses or a middle dot instead. Preserve the French specification.
- Use .NET 11, EF Core 11, Fluent UI Blazor v5 and central package versions.
  Nullable, analyzers and warnings-as-errors are enabled; keep formatting clean.
- Before implementing or fixing Fluent UI, consult both the relevant Fluent skill
  and the Fluent UI Blazor MCP. Check the APIs against the installed package if
  the documented versions differ. Use Fluent components and theme tokens.
  Choose the best-fit component from the Fluent v5 sticker sheet through the MCP;
  do not replace valid semantic HTML merely to increase component usage.
  If documented parameters cannot solve the layout, report the limitation before
  introducing custom CSS.
- Verify the changed UI in a browser with representative data, roles and states
  at narrow and desktop widths. Check alignment, wrapping, clipping and overflow,
  accessible names, keyboard activation, dismissal and focus return.
  Assert expected content and active-panel visibility, not geometry alone: a
  hidden grid can otherwise produce a false pass.
  Run persistent review previews from isolated publish output, so later static
  asset edits cannot be mixed with previously compiled Razor markup.
- Use the shared `FormLayout` and `FormRow` native FluentStack patterns for forms,
  filters and action rows. Set field `Margin="@Margin.All0"` inside those stacks
  and use documented responsive `Width` parameters. Do not mix unwrapped fields
  and buttons or add handwritten CSS to repair Fluent component layout. Audit
  all uses of the shared pattern when fixing an alignment defect.
- Keep ordinary grids on the shared native single-line/medium-row defaults.
  Opt into multiline only for genuinely rich evidence, history or file lists;
  verify that expansion preserves the full content. `Align` controls horizontal
  alignment, not vertical alignment. Never override Fluent grid cell CSS.
  Choose either `GridTemplateColumns` or individual column `Width`, never both.
  Recheck all shared-pattern consumers and run `tools/ui-smoke.cjs` against local
  synthetic data after changes to shared layout, not only the reported screen.
- Keep each commit focused on one verifiable journey and include the exact
  validation commands and results in its body. Never claim a skipped test passed.
- Public repository: synthetic data only; no real client names, tenant IDs,
  credentials, tokens or raw customer exports.
- Every workspace-owned table has `WorkspaceId`. Use composite foreign keys
  `(WorkspaceId, Id)`, EF global query filters and SQL row-level security.
  Set SQL `SESSION_CONTEXT` on every connection open, including pooled reuse.
- Authorize every server-side read, mutation, download, upload, job launch and job
  execution. Derive workspace context from identity plus an authorized project,
  never solely from a workspace ID supplied by a client. Workers re-scope per job.
- Platform administration does not imply inventory access. Use explicit membership.
- Implement authorization, idempotency and provenance with the feature they protect.
- Use one DbContext per operation through `IDbContextFactory`. Grid filtering,
  sorting and paging happen in the database, not after loading all rows.
- Logs carry correlation IDs. Never log tokens, raw Graph responses or sensitive
  fields. Report failures explicitly without leaking underlying sensitive data.
- For every connector, script or import profile, document expected data, actual
  endpoints/cmdlets, rights, tested versions and coverage limits.
- Fake authentication is registered only in Development/Testing. Do not silently
  fall back from production identity or persistence to local substitutes.
- SQL integration tests require `CLARITY_TEST_SQL`; skip clearly when absent
  locally. CI runs them using a disposable SQL Server service.
- Azure deployment is gated by `vars.AZURE_DEPLOY_ENABLED == 'true'`. Keep deployment
  and service identities separate. Migrations are explicit and backward-compatible.
