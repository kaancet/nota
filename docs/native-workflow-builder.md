# Try Generate Analysis

Hey! I added **Generate Analysis…** to the palette and Edit menu. Describe an analysis, review what goes to OpenAI, then apply the returned workflow as ordinary, editable Nota nodes. Here’s the [`nota-but-better` branch](https://github.com/kaancet/nota/tree/nota-but-better).

## Set it up

You’ll need Git, Python 3.10, [uv](https://docs.astral.sh/uv/), and the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). I verified the source setup on Apple Silicon macOS. Windows and Linux source setup for this branch still need testing.

```bash
git clone --branch nota-but-better https://github.com/kaancet/nota.git nota-but-better
cd nota-but-better
uv sync --python 3.10 --frozen --extra viz --extra io
dotnet build frontend/Nota.csproj -c Release

export NOTA_AI_BUDGET_DIR="$HOME/.nota-ai-dev"
mkdir -p "$NOTA_AI_BUDGET_DIR"
dotnet run --project frontend/Nota.csproj -c Release --no-build
```

Already have a checkout? You can use a separate clone as above to leave your working branch alone. Keep the same budget directory on later launches. The app and [optional experimental harness](openai-workflow-experiments.md) share a ledger there with a local testing ceiling of **12 attempts and $1 in estimated charges**. Every request needs approval. A cancelled or failed attempt can still count. Keep the ledger outside Git.

Create a personal key in an OpenAI API project with billing and access to `gpt-5.4-mini-2026-03-17`. In Nota’s builder, click **API key…** and paste the key into the masked field. Nota clears it when the session ends. [Create an API key](https://help.openai.com/en/articles/4936850-where-do-i-find-my-openai-api-key)

## Try a first analysis

1. Open `docs/examples/workflow-builder-demo.csv` using **File → Open Data File…**. It contains six fictional rows. Select **Read CSV**, then open **Generate Analysis…**.
2. Enter one of the drafts below. **Use draft with aliases** replaces the marked columns locally. Edit the external instructions if needed, then select **Review request…**. Check the text, estimated cost, and data summary. **Exact JSON body** shows the full request.
3. Approve the request. Review the proposal and choose **Apply to canvas** if it looks right. Use **Run** and **Save** as usual. The grouped example should give group `a` 2 rows and mean 4, and group `b` 3 rows and mean about 6.67.

- Drop rows missing `[[score_measure]]`, then show the row count and mean score for each `[[cohort_tag]]`.
- Keep `[[cohort_tag]]` and `[[score_measure]]`.
- Drop rows missing `[[score_measure]]`, sort by it descending, and show a three-row preview.

Nota sends the reviewed instructions, column aliases and types, and the permitted node definitions. Your rows, actual column names, paths, and results stay local. Keep private details out of the external text you approve. This version works with one source table and eight permitted nodes. It may ask for clarification or decline an unsupported analysis. Rerun the source locally if the schema is missing or out of date.
