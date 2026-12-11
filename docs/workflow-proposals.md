# Workflow proposals

`MainWindow.InsertWorkflowProposal(json, binding)` appends a validated proposal on the Avalonia UI thread. The optional local binding is a placed `NodeInstance` and its frame output name. Without an explicit binding, the editor uses the same table selection as **Add Analysis**. Validation errors are reported as `FormatException` with the affected node, input, or parameter where available.

```json
{
  "version": 1,
  "nodes": [
    { "id": "means", "kind": "simple.summarize", "params": { "by": "group", "metrics": "n(), mean(score)" } }
  ],
  "edges": [
    { "sourceId": "$table", "sourceOut": "out", "targetId": "means", "targetIn": "frame" }
  ]
}
```

The edge shape matches the saved `.nota` document. Proposal IDs are local to the proposal and the editor assigns fresh Nota IDs. `$table.out` is a symbolic reference to the separately supplied local binding. All targets are new nodes, and internal edges use actual manifest port names. The proposal carries neither a source path nor layout coordinates. The editor places ordered dependency columns below the existing graph using measured node sizes. The finished graph uses ordinary Nota save and execution paths.

The reader allows 32 KiB of UTF-8 JSON, 32 nodes, and 96 edges. It rejects duplicate JSON properties, unknown fields, duplicate IDs and wires, unresolved ports and sources, incompatible types, missing inputs, and cycles. Every proposed node must be part of the graph connected to `$table`. Edges into a variadic port keep their proposal order. The selected kinds require wires for table and expression inputs. The proposal accepts no literal table or expression payloads.

| Reviewed kinds | Permitted values |
| --- | --- |
| `simple.drop_missing`, `simple.keep_columns`, `simple.remove_duplicates` | Column lists and the manifest's duplicate handling choices |
| `simple.summarize`, `simple.sort` | Grouping and sorting columns, plus a bounded subset of named aggregates such as `n()`, `mean(score)` and `sd(score) as spread` |
| `expr.column`, `LazyFrame.select` | Literal column references and ordered expression wires with at least one selection |
| `sink.preview` | A preview size from 1 to 1000 |

Column names use short ASCII names with letters, digits, underscores, internal spaces, and hyphens. Column names and calculations are checked against this proposal grammar. Whether they match the bound table and the intended analysis is established when the user explicitly runs the graph. The proposal layer never retrieves a dataset schema or runs any node. Parameter editors continue to use their existing behavior when the user interacts with them.

Insertion captures one undo entry after success. An interrupted insertion removes only its own model and visual changes. Selection, viewport and existing results are left in place during insertion. The normal Run action evaluates the graph when the user is ready.

## Development smoke test

The console harness adds no test package dependencies. It uses a native Avalonia desktop session, the current Python backend, and its own temporary user profile. The [sequential fixture](../tests/frontend/fixtures/sequential.json) cleans, groups, and sorts a synthetic table. The [branching fixture](../tests/frontend/fixtures/branching.json) projects two expressions, then branches to an aggregate and a preview. The harness also exercises rejection and rollback and records the backend method names used during these operations.

With Nota's locked `.venv` and frontend packages restored, build the harness and run it from the checkout in a macOS or Linux desktop session. If the NuGet cache is isolated, use the same `NUGET_PACKAGES` value as for the normal build.

```bash
repo="$PWD"
probe=$(mktemp -d)
mkdir -p "$probe/home" "$probe/tmp"
AVALONIA_TELEMETRY_OPTOUT=1 dotnet build tests/frontend/WorkflowProposalSmoke.csproj -c Release
env HOME="$probe/home" CFFIXED_USER_HOME="$probe/home" TMPDIR="$probe/tmp" \
  PYTHONDONTWRITEBYTECODE=1 dotnet tests/frontend/bin/Release/net9.0/WorkflowProposalSmoke.dll "$repo" "$probe"
```

The output includes ordinary `sequential.nota` and `branching.nota` files, a canvas capture and an RPC method log. Run either file with `.venv/bin/nota run "$probe/branching.nota"` while that temporary directory and its synthetic CSV are available.
