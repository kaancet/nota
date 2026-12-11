# OpenAI workflow experiments

The development harness covers ten predefined fictional requests to the OpenAI Responses API. Run it from a local macOS Terminal in the checkout after the [source installation](native-workflow-builder.md). The desktop window and Python backend use an isolated test profile.

## Review and approve the batch

```bash
export NOTA_AI_BUDGET_DIR="$HOME/.nota-ai-dev"
mkdir -p "$NOTA_AI_BUDGET_DIR"
bash tests/frontend/run-openai-experiments.sh review
open "$NOTA_AI_BUDGET_DIR"
```

Reuse the exact directory the desktop app already uses if you have started a testing ledger. Open `plan.json` and every case's `.json` in that folder. Each case file is the complete, exact UTF-8 request body. The plan lists its digest, expected outcome and estimated maximum charge. The schema includes only artificial columns, the eight reviewed nodes and explicit fictional analytical instructions. The local CSV and its field names, values and path are outside the body. No header values are included.

After reviewing every file and the batch bound:

```bash
bash tests/frontend/run-openai-experiments.sh live
```

The harness prints the SHA-256 digests and maximum estimated cost of the remaining cases. Type `APPROVE BATCH AND LOCAL RUNS` to approve those requests and the corresponding isolated native and CLI tests. Paste the dedicated Nota project key when the hidden-input prompt appears, then press Enter. Press Esc to leave the key prompt. Use Ctrl-C to cancel a run. Paste the key only into that prompt, with terminal session recording disabled. Do not send it in chat or run the live launcher with redirected input or output. The key stays in process memory until the run ends. Authenticated requests go to `https://api.openai.com/v1/responses` over HTTPS with redirects disabled.

The live launcher recomputes all payloads and compares the bytes with the reviewed files before prompting. Changes in model, manifest, instructions, or files require a new review. The optional second argument is the reviewed model identifier. If using the alias explicitly, pass it in both modes. The default pinned snapshot is `gpt-5.4-mini-2026-03-17`, with low reasoning effort and a 2,048-token output ceiling, including reasoning. Project-specific access is checked by the first approved generation call.

## Read the evidence

`attempts.json` is the phase-wide budget ledger. Keep it in place across runs. Reopening the launcher skips attempted cases and requires approval again for remaining cases. Automatic retries are disabled. The ledger reserves the full estimated worst-case charge before transmission. It permits up to 12 attempts and $1 in aggregate, with only one active request. The input bound uses twice the complete UTF-8 body size plus 4,096 tokens for framing, at the reviewed uncached price. Missing usage keeps that reservation charged against the limit. The limit is a conservative estimate based on documented pricing and the local token bound. The OpenAI project's own limits and dashboard remain supplementary. Compare the returned usage to the dashboard afterward. A local cancellation can still be billable.

Files named `*.model.json` contain the original safe output text. Separate `*.report.json` files carry response status, initial response-format validity, local validation, native and CLI checks, usage and the estimated cost. The plan and case reports identify the expected result independently of the model. Compare clarification and unsupported explanations manually. Graphs and screenshots are written only during approved synthetic checks. Native insertion calls the existing validator and editor machinery. The verification harness explicitly invokes Run after insertion and separately runs the saved document through the CLI.

Strict Structured Outputs use a closed root object. All keys are required, with `null` for inapplicable proposal or message fields. The transport uses an array of named parameter entries, each with a string or integer value. The converter rejects duplicate entries and rebuilds the native parameter object. This format keeps execution graphs and `.nota` documents unchanged. The local alias resolver, proposal validator and editor binding guard all run before a generated graph can be applied.

The reviewed prompt prefix contains the stable generation instructions, graph rules and full permitted catalogue. Default in-memory prompt caching may return cached input tokens for repeats. The runner records those counts without counting on a cache hit for budget admission. The adapter sends `store: false`, which is independent of API abuse-monitoring retention. The harness uses fixed fictional inputs. The desktop builder presents its own exact payload review before every request.
