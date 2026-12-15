"""Headless runner: `python -m nota run graph.nota`.

Loads a .nota (the frontend save format, or a raw backend graph doc), runs it through the
same `nota.server.handle` the GUI uses, and prints a per-node summary. Enables scripting,
cron, CI, and the examples regression test -- the payoff of a UI-independent pipeline.

Re-run on new data without editing the file: `--set node.param=value`, `--input FILE...`
(several files = a batch; Write nodes get the input's name appended).
"""
from __future__ import annotations

import argparse
import copy
import glob
import json
import sys
from pathlib import Path

# source kind -> file extensions it reads (keep in sync with SourceExts in MainWindow.DataFile.cs)
_CSV, _JSON, _IPC, _EXCEL, _PARQUET = (
    (".csv", ".tsv", ".txt"), (".json", ".ndjson"), (".arrow", ".ipc", ".feather"),
    (".xlsx", ".xls", ".ods"), (".parquet", ".pq"),
)
_ACCEPTS = {
    "source.csv": _CSV, "source.ndjson": _JSON, "source.json": (".json",), "source.ipc": _IPC,
    "source.excel": _EXCEL, "source.parquet": _PARQUET, "source.numpy": (".npy", ".npz"), "source.netcdf": (".nc",),
    "source.auto": (".csv", ".tsv", *_JSON, *_IPC, *_EXCEL, *_PARQUET),
}


def nota_to_graph_doc(doc: dict) -> dict:
    """Frontend .nota (nodes + edges) -> backend graph doc (edges as `inputs` on targets).

    Pass through unchanged if `doc` is already a graph doc (no top-level `edges`).
    """
    if "edges" not in doc:
        return doc
    nodes = {
        n["id"]: {"id": n["id"], "kind": n["kind"], "params": dict(n.get("params") or {}), "inputs": {}}
        for n in doc["nodes"]
    }
    for e in doc.get("edges", []):
        tgt = nodes.get(e["targetId"])
        if tgt is None:
            continue
        # variadic ports take many wires -> append, don't replace
        tgt["inputs"].setdefault(e["targetIn"], []).append([e["sourceId"], e.get("sourceOut", "out")])
    return {"nodes": list(nodes.values())}


def _summary(nid: str, kind: str, payload: dict) -> str:
    if "error" in payload:
        body = f"ERROR: {payload['error']}"
    else:
        t = payload.get("type")
        if t == "frame":
            r, c = (payload.get("shape") or [None, None])[:2]
            body = f"frame {r if r is not None else '?'}×{c}"
        elif t == "expr":
            body = f"expr {payload.get('repr', '')}"
        elif t == "scalar":
            body = f"scalar {payload.get('value')}"
        elif t == "array":
            body = "array " + " × ".join(f"{d} {s}" for d, s in zip(payload["dimensions"], payload["shape"]))
        else:
            body = t or "?"
    ms = payload.get("ms")
    return f"{nid}  {kind}  → {body}" + (f"  ({ms} ms)" if ms is not None else "")


def _find_node(doc: dict, name: str) -> dict:
    """Node by id. App-created ids end in "•", which is optional on the command line."""
    found = [n for n in doc["nodes"] if n["id"] == name] or [
        n for n in doc["nodes"] if n["id"].rstrip("•") == name.rstrip("•")]
    if len(found) != 1:
        ids = ", ".join(f"{n['id']} ({n['kind']})" for n in doc["nodes"])
        raise ValueError(f"{'no' if not found else 'more than one'} node {name!r}; nodes: {ids}")
    return found[0]


def _coerce(p, raw: str):
    """Command-line text -> the param's type."""
    if p.choices and raw not in [str(c) for c in p.choices]:
        raise ValueError(f"{p.name} must be one of {p.choices}, got {raw!r}")
    if p.type == "str":
        return raw
    try:
        v = json.loads(raw.lower() if p.type == "bool" else raw)
    except ValueError:
        v = raw
    wanted = {"bool": bool, "int": int, "float": (int, float)}.get(p.type)
    if wanted and (not isinstance(v, wanted) or (p.type != "bool" and isinstance(v, bool))):
        raise ValueError(f"{p.name} needs a {p.type}, got {raw!r}")
    return v


def _apply_set(doc: dict, assignment: str, registry: dict) -> tuple[str, str]:
    """Apply one NODE.PARAM=VALUE in place; returns (node id, param). Typos raise, nothing is ignored."""
    key, eq, raw = assignment.partition("=")
    name, dot, param = key.rpartition(".")
    if not (eq and dot and name):
        raise ValueError(f"--set expects node.param=value, got {assignment!r}")
    n = _find_node(doc, name)
    spec = registry.get(n["kind"])
    params = {p.name: p for p in spec.params} if spec else {}
    if param not in params:
        raise ValueError(f"node {n['id']} ({n['kind']}) has no parameter {param!r}; it has: {', '.join(params)}")
    n.setdefault("params", {})[param] = _coerce(params[param], raw)
    return n["id"], param


def _input_node(doc: dict) -> dict:
    """The pipeline's only file source, which --input replaces."""
    sources = [n for n in doc["nodes"] if n["kind"] in _ACCEPTS]
    if len(sources) != 1:
        listed = ", ".join(f"{n['id']} ({n['kind']}: {n.get('params', {}).get('path', '')})" for n in sources)
        raise ValueError(f"--input needs exactly one file source, found {len(sources)}"
                         + (f": {listed}; use --set node.path=FILE" if sources else ""))
    return sources[0]


def _expand(inputs: list[str]) -> list[str]:
    """Expand globs ourselves too: Windows shells don't."""
    out: list[str] = []
    for item in inputs:
        if any(c in item for c in "*?[") and not Path(item).exists():
            matches = sorted(glob.glob(item))
            if not matches:
                raise ValueError(f"no files match {item!r}")
            out += matches
        else:
            out.append(item)
    return out


def _plan(doc: dict, args, registry: dict) -> list[tuple[str | None, dict]]:
    """[(input file or None, graph doc to run)]. All checks happen here, before anything runs."""
    doc = copy.deepcopy(doc)
    changed = [_apply_set(doc, a, registry) for a in args.sets]
    if not args.input:
        return [(None, doc)]
    source = _input_node(doc)
    if (source["id"], "path") in changed:
        raise ValueError("--input and --set both change the source path")
    files = _expand(args.input)
    for f in files:
        if Path(f).suffix.lower() not in _ACCEPTS[source["kind"]]:
            raise ValueError(f"{source['kind']} can't read {f!r}; it reads {', '.join(_ACCEPTS[source['kind']])}")
    batch = len(files) > 1
    if batch and len({Path(f).stem for f in files}) != len(files):
        raise ValueError("batch inputs must have different file names, or their outputs would overwrite each other")

    inputs = {Path(f).resolve() for f in files}
    jobs = []
    for f in files:
        job = copy.deepcopy(doc)
        _find_node(job, source["id"]).setdefault("params", {})["path"] = f
        for n in job["nodes"]:
            out = n.get("params", {}).get("path")
            if not (n["kind"].startswith("sink.write_") and out):
                continue
            if batch:   # summary.csv -> summary_<input name>.csv
                o = Path(out)
                out = n["params"]["path"] = str(o.with_name(f"{o.stem}_{Path(f).stem}{o.suffix}"))
            if Path(out).resolve() in inputs:
                raise ValueError(f"node {n['id']} would overwrite the input file {out!r}")
        jobs.append((f, job))
    return jobs


def _execute(handle, doc: dict, args) -> tuple[dict | None, str]:
    """({node id: payload}, "") or (None, error message)."""
    if args.node:
        resp = handle({"id": 1, "method": "preview", "params": {"graph": doc, "node_id": args.node, "n": args.n}})
        result = {args.node: resp["result"]} if "result" in resp else None
    else:
        resp = handle({"id": 1, "method": "run_graph", "params": {"graph": doc, "n": args.n}})
        result = resp.get("result")
    return result, "" if result is not None else resp.get("error", {}).get("message", "")


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(prog="nota")
    sub = ap.add_subparsers(dest="cmd", required=True)
    run = sub.add_parser("run", help="run a .nota pipeline")
    run.add_argument("file")
    run.add_argument("--n", type=int, default=50, help="preview row cap")
    run.add_argument("--node", default=None, help="run only this node and its ancestors")
    run.add_argument("--json", dest="as_json", action="store_true", help="dump the raw result")
    run.add_argument("--set", dest="sets", action="append", default=[], metavar="NODE.PARAM=VALUE",
                     help="override a parameter for this run (repeatable)")
    run.add_argument("--input", nargs="+", metavar="FILE",
                     help="read this file instead (the only file source); several files run one by one")
    args = ap.parse_args(argv)

    import nota.nodes  # noqa: F401  -- register builtins
    from nota.core import load_user_imports, load_user_nodes
    from nota.nodes import sources

    sources.ENABLED = False  # one-shot process: keeping tables in memory between runs gains nothing
    from nota.core.registry import REGISTRY
    from nota.server import handle

    load_user_imports()
    load_user_nodes()

    doc = nota_to_graph_doc(json.loads(Path(args.file).read_text(encoding="utf-8")))
    try:
        jobs = _plan(doc, args, REGISTRY)
    except ValueError as e:
        run.error(str(e))   # exit 2, nothing has run

    batch = len(jobs) > 1
    failed: list[str] = []
    collected: dict = {}
    kinds = {n["id"]: n["kind"] for n in doc["nodes"]}
    for file, job in jobs:
        result, error = _execute(handle, job, args)
        if batch and not args.as_json:
            print(f"== {file}")
        if result is None:
            print(f"error: {error}", file=sys.stderr)
            collected[file] = {"error": error}
            failed.append(file or args.file)
            continue
        collected[file] = result
        if any(isinstance(p, dict) and "error" in p for p in result.values()):
            failed.append(file or args.file)
        if not args.as_json:
            for nid, payload in result.items():
                print(_summary(nid, kinds.get(nid, "?"), payload))

    if args.as_json:
        if batch:
            print(json.dumps(collected, indent=2))   # {input file: results}
        elif result is not None:
            print(json.dumps(result, indent=2))
    elif batch:
        print(f"{len(jobs) - len(failed)} of {len(jobs)} files ran without errors"
              + (f"; failed: {', '.join(failed)}" if failed else ""))
    return 1 if failed else 0
