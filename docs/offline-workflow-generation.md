# Offline workflow generation

The offline pipeline prepares a request, awaits a scripted response, resolves any column references locally, and hands the proposal to the existing native insertion path. Creation of a request or result has no access to the editor, datasets, or Python RPCs.

1. Construct `WorkflowColumnAliases` from declared `LocalWorkflowColumn` names, structural types, and optional roles. This accepts fictional schemas or separately obtained safe metadata. Generate aliases in declared column order and retain the map on the local side.
2. Call `ApprovedWorkflowInstructions.FromExplicitApproval` only with the exact text that the user reviewed for external processing. Keep the local draft separate. Prepare a `WorkflowGenerationRequest` with that approved text, the alias context, and Nota's live manifest. The request keeps only artificial columns and a sorted projection of the eight reviewed kinds.
3. Use `WorkflowGeneration.GenerateAsync` with a cancellable function that receives only the prepared request. The offline implementation uses `SimulateAsync` and an explicitly selected fixture. User cancellation, deadlines, format errors, and generator failures are separate. A caller must still check cancellation and that its local binding is current when it is ready to apply a result.
4. Interpret the outcome. For a proposal, use `aliases.ResolveProposal(result.ProposalJson)` locally and then `MainWindow.InsertWorkflowProposal` on the UI thread. The latter runs the existing full validator against the current manifest and source binding before editing the canvas. Clarification and unsupported results carry text for the caller. Run remains a separate action.

## Request and catalogue

The request is a versioned object with `instructions`, `columns`, `nodes`, and `graphRules`. The following excerpt shows the permitted schema and the proposed task. The serialised request carries the full eight-kind catalogue and the shared graph limits.

```json
{
  "version": 1,
  "instructions": "Summarize column_003 by column_002 using a mean and count.",
  "columns": [
    { "id": "column_001", "type": "text", "role": "identifier" },
    { "id": "column_002", "type": "text", "role": "group" },
    { "id": "column_003", "type": "number", "role": "measurement" },
    { "id": "column_004", "type": "date", "role": "time" }
  ]
}
```

`WorkflowProposal.BuildCatalogue` projects reviewed manifest entries into kind, label, short description, ports, and parameter specifications. The same rules used by proposal validation supply effective required flags, defaults, choices, and constraints. For example, `LazyFrame.select.exprs` is required and variadic in proposals even though its Python signature allows zero expressions. For `simple.keep_columns.columns`, the empty manifest default fails proposal validation, so the catalogue represents the argument as required. An incompatible parameter signature excludes the kind until it is reviewed again.

The request model has no field for rows, previews, results, category values, documents, credentials, or source paths. Real column names never enter its schema. The reviewed-text guard rejects known local names and obvious file, URL, and credential patterns. It cannot establish that arbitrary prose is free of sensitive information. A future local review and explicit approval of the exact request are required before transmission. Adding synthetic references later would extend the versioned request with a separately typed representation sourced only from locally invented data. The current schema is sufficient for the fixtures.

## Responses and resolution

A successful response carries an ordinary [workflow proposal](workflow-proposals.md) using the artificial identifiers in its column positions. A clarification has outcome `clarification_required` and a question. An unsupported request has outcome `unsupported_analysis` and an explanation. Response assumptions and explanations are bounded text and are separate from the proposal.

```json
{
  "version": 1,
  "outcome": "clarification_required",
  "message": "Which declared column is the grouping variable?"
}
```

In the [sequential fixture](../tests/frontend/fixtures/generated-sequential.json), `mean(column_003) as average_time` resolves the operand to the bound local column and preserves the new output label. Sort directions and comma-separated lists are parsed in their own syntax positions. In the [branching fixture](../tests/frontend/fixtures/generated-branching.json), two individual aliased column expressions feed the native variadic selection port.

Resolution recognises only the declared input aliases. A metric output label defines a new name and may not occupy the reserved `column_` namespace. References to a newly produced column in a later node are outside this phase. Local column names must fit the current proposal grammar. The validator and request preparation never execute a schema query or inspect data to infer these names or roles.

## Verification

Run the existing [frontend smoke harness](workflow-proposals.md#development-smoke-test). It covers both the Phase III proposals and the offline fixtures using a private synthetic CSV whose sentinel values and path must be absent from the prepared request. The method-only RPC trace distinguishes startup and explicit Run from generation, validation and insertion. The outputs also include `prepared-request.json` and the two ordinary `offline-*.nota` documents.
