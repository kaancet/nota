#!/bin/bash
# Run from a desktop Terminal. Secrets are read only inside the live harness.
set -euo pipefail
umask 077

case "${1:-}" in
    review) mode=review-openai ;;
    live)
        mode=live-openai
        if [[ ! -t 0 || ! -t 1 ]]; then
            echo "Run the live command directly in a local Terminal."
            exit 2
        fi ;;
    *) echo "Usage: bash tests/frontend/run-openai-experiments.sh review|live [gpt-5.4-mini|gpt-5.4-mini-2026-03-17]"; exit 2 ;;
esac
model="${2:-gpt-5.4-mini-2026-03-17}"
case "$model" in
    gpt-5.4-mini|gpt-5.4-mini-2026-03-17) ;;
    *) echo "Choose one of the reviewed GPT-5.4 mini model identifiers."; exit 2 ;;
esac
if [[ "$#" -gt 2 ]]; then
    echo "Only the mode and model may be configured here."
    exit 2
fi
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
nuget="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
batch="${NOTA_AI_BUDGET_DIR:-}"
if [[ "$batch" != /* || ! -d "$batch" ]]; then
    echo "Set NOTA_AI_BUDGET_DIR to the existing absolute directory shared with the Nota desktop app."
    exit 2
fi
dotnet="$(command -v dotnet)"
[[ -x "$repo/.venv/bin/python" ]] || { echo "Set up the checkout's Python environment with uv sync first."; exit 2; }
tmp_base="$(cd "${TMPDIR:-/tmp}" && pwd -P)"
scratch="$(mktemp -d "$tmp_base/nota-openai.XXXXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT
mkdir -p "$scratch/home" "$scratch/tmp"
isolated=(/usr/bin/env -i PATH="$PATH" HOME="$scratch/home" CFFIXED_USER_HOME="$scratch/home" TMPDIR="$scratch/tmp/"
    XDG_CONFIG_HOME="$scratch/home/.config" XDG_CACHE_HOME="$scratch/home/Library/Caches" PYTHONDONTWRITEBYTECODE=1
    NUGET_PACKAGES="$nuget" NUGET_HTTP_CACHE_PATH="$scratch/nuget-http" NUGET_SCRATCH="$scratch/nuget-scratch"
    DOTNET_CLI_HOME="$scratch/home" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
    DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false AVALONIA_TELEMETRY_OPTOUT=1)
cd "$repo"
"${isolated[@]}" "$dotnet" build tests/frontend/WorkflowProposalSmoke.csproj -c Release --artifacts-path "$scratch/build" \
    --source https://api.nuget.org/v3/index.json -p:NuGetAudit=false --nologo --disable-build-servers
"${isolated[@]}" "$dotnet" "$scratch/build/bin/WorkflowProposalSmoke/release/WorkflowProposalSmoke.dll" "$repo" "$scratch" "$mode" "$batch" "$model"
