"""stdio JSON-RPC boundary for a frontend (e.g. Avalonia). Run: `python -m nota.server`.

Thin glue: parse a JSON request -> call the headless core -> serialize the result.
No polars objects cross the wire (only preview payloads). No GUI, no logic of its own.

Protocol: JSON-lines. One request object per line in, one response per line out.
  request : {"id": <any>, "method": <str>, "params": {...}}
  response: {"id": <same>, "result": <json>}  |  {"id": <same>, "error": {"message": <str>}}

Methods:
  server_info  {}                       -> {protocol_version, methods}  (handshake first)
  get_manifest {tier?}                  -> node catalog for the palette
  run_graph    {graph, n?}              -> {node_id: preview payload | {error}}
                                           multi-output node: primary port's payload + {outputs: {port: payload}}
  preview      {graph, node_id, n?, out?} -> one node's preview payload (`out`: that port only)
  schema       {graph, node_id, out?}   -> {col: dtype}  (no full run; default: the primary port)
  columns      {graph, node_id}         -> [str]  column names relevant to that node (per wired source port)
  validate     {graph}                  -> {ok, issues}  (cycles / missing ports / bad kinds)
  group_info   {definition}             -> the manifest entry of a group (validated + registered; 2.0)
  save_group   {definition, overwrite?} -> writes it to the library (~/.nota/nodes/<kind>.json); its manifest
                                           entry + `library`; refuses a different library copy unless overwrite (2.1)
  array_view   {node_id, out?, rows?, columns?, index?, n?} -> an array payload re-sliced from the last run
                                           (1.10; never runs the graph)

Manifest output ports of type scalar carry `dtype` when the annotation names one value type (1.11).
Graph doc `inputs` keys name a port, or (1.9) a param: the wired value overrides the typed one for the run.
2.0: a graph doc may carry `groups: {kind: definition}` (registered before the method runs; see core/composite.py);
`create_node` and v1 composites (`io.input`, `promoted`) are gone.
2.1: a manifest entry of a library group carries `library` (its library definition, even when a file shadows it).
"""

from __future__ import annotations

import contextlib
import datetime
import io
import json
import logging
import platform
import sys
import threading
import time
import warnings
from pathlib import Path
from typing import Any

loggr = logging.getLogger("nota")

import nota.nodes  # noqa: F401  -- register builtin nodes before serving
from nota.nodes import sources
from nota.core import (LIBRARY, Graph, group_info, import_function, load_user_imports, load_user_nodes, manifest,
                       register_groups, save_group)
import polars as pl

from nota.core.graph import evaluate, port_value
from nota.core.preview import array_view, frame_payload, is_array, preview, preview_rows, schema_of
from nota.core.registry import REGISTRY

# load_user_nodes() is called in main() so tests don't read ~/.nota

# a polars panic is a BaseException: uncaught, it ends the backend process
_ERRORS = (Exception, pl.exceptions.PanicException)

# Bump on any change to the message shapes (see PROTOCOL.md):
#   minor -> additive/backward-compatible (new optional field or method)
#   major -> breaking (renamed/removed field, changed meaning)
PROTOCOL_VERSION = "2.1"


def _missing_input(spec, n) -> Any:
    """The first required input port that is neither wired nor satisfiable by a literal
    param, else None. Catches an unwired `self` (a cryptic KeyError deep in invoke) while
    leaving port-or-literal args (which carry a same-named param fallback) alone."""
    pnames = {p.name for p in spec.params}
    return next(
        (p for p in spec.inputs
         if not p.optional and not p.variadic and p.name not in pnames and not n.inputs.get(p.name)),
        None,
    )


def _run_capture(graph: Graph) -> tuple[dict, dict, dict]:
    """Evaluate the graph, capturing per-node errors instead of aborting the whole run.
    Returns (cache, errors, meta) keyed by node id; a failed node caches None.
    meta[nid] = {"ms": float, "log": str?}: the node's own compute time, plus its captured
    stdout + warnings (only when non-empty)."""
    cache: dict[str, Any] = {}
    errors: dict[str, dict] = {}
    meta: dict[str, dict] = {}
    for nid in graph.topo():  # raises on cycle -> caller turns it into an error response
        n = graph.nodes[nid]
        # skip nodes whose upstream already failed
        failed_srcs = {src for refs in n.inputs.values() for (src, _) in refs if src in errors}
        if failed_srcs:
            errors[nid] = {"error": f"upstream node {sorted(failed_srcs)[0]!r} failed"}
            cache[nid] = None
            continue
        spec = REGISTRY.get(n.kind)
        if spec is None:
            errors[nid] = {"error": f"unknown kind {n.kind!r}"}
            cache[nid] = None
            continue
        miss = _missing_input(spec, n)
        if miss is not None:
            errors[nid] = {"error": f"missing required input {miss.name!r} ({miss.type})"}
            cache[nid] = None
            continue
        buf, t0 = io.StringIO(), time.perf_counter()
        with contextlib.redirect_stdout(buf), warnings.catch_warnings(record=True) as w:
            warnings.simplefilter("always")
            try:
                cache[nid] = evaluate(graph, n, cache)
            except _ERRORS as e:  # report, don't kill the session
                loggr.warning("node %s (%s) failed: %s", nid, n.kind, e)
                errors[nid] = {"error": f"{type(e).__name__}: {e}"}
                cache[nid] = None
        log = buf.getvalue() + "".join(f"warning: {x.message}\n" for x in w)
        meta[nid] = {"ms": round((time.perf_counter() - t0) * 1000, 1), **({"log": log} if log else {})}
    return cache, errors, meta


def _server_info(params: dict) -> dict:
    """Handshake: the frontend calls this first to check protocol compatibility."""
    return {"protocol_version": PROTOCOL_VERSION, "methods": sorted(HANDLERS)}


def _get_manifest(params: dict) -> list[dict]:
    entries = manifest(params.get("tier", "common"))
    for e in entries:
        if e["kind"] in LIBRARY:
            e["library"] = LIBRARY[e["kind"]]   # 2.1: what "insert" copies and "Update from library" compares
    return entries


def _peek(fn):
    """Column lists (dropdowns, chips) use a table the data cache already holds but never read a file whole
    to fill it: on a miss the lazy scan reads only the header, as before the cache."""
    def wrapped(params: dict):
        was, sources.PEEK = sources.PEEK, True
        try:
            return fn(params)
        finally:
            sources.PEEK = was
    return wrapped


def _out_ports(g: Graph, nid: str) -> list[str]:
    """Port names of a multi-output node; [] for a single-output one (its payload has no `outputs` map)."""
    spec = REGISTRY.get(g.nodes[nid].kind)
    return [p.name for p in spec.outputs] if spec and len(spec.outputs) > 1 else []


def _value(g: Graph, cache: dict, nid: str, out: str | None = None) -> Any:
    """A node's value at port `out`; no `out` -> its primary (first) port."""
    spec = REGISTRY.get(g.nodes[nid].kind)
    return port_value(g, cache, nid, out or (spec.outputs[0].name if spec and spec.outputs else "out"))


# ponytail: the last array of every array node of the last run, keyed (node id, port; None = primary), so
# array_view re-slices without running. Memory grows with the number of array nodes; keep only the selected
# node's if that hurts. Not counted in the data cache budget (data_cache_mb).
_ARRAYS: dict[tuple[str, str | None], Any] = {}


def _keep_arrays(g: Graph, nid: str, value: Any) -> None:
    ports = _out_ports(g, nid)
    for i, p in enumerate(ports or [None]):
        v = value if p is None else value[p]
        if is_array(v):
            _ARRAYS[(nid, p)] = v
            if i == 0:
                _ARRAYS[(nid, None)] = v


def _run_graph(params: dict) -> dict:
    g = Graph.from_dict(params["graph"])
    n = params.get("n") or preview_rows()
    cache, errors, meta = _run_capture(g)
    _ARRAYS.clear()
    for nid in g.nodes:
        if nid not in errors:
            _keep_arrays(g, nid, cache[nid])

    # one value per (node, port); port None = a single-output node
    vals = {(nid, p): cache[nid] if p is None else cache[nid][p]
            for nid in g.nodes if nid not in errors for p in _out_ports(g, nid) or [None]}
    pay: dict = {}
    # Batch all lazy frames into one collect_all for shared sub-plan optimization
    lazies = [(k, v) for k, v in vals.items() if isinstance(v, pl.LazyFrame)]
    if lazies:
        schemas = {k: dict(v.collect_schema()) for k, v in lazies}
        try:
            heads = pl.collect_all([v.head(n + 1) for _, v in lazies])
            for (k, _), head in zip(lazies, heads):
                pay[k] = frame_payload(head, n, schemas[k], nrows=None)
        except _ERRORS:  # fallback to per-node preview
            for k, v in lazies:
                try:
                    pay[k] = preview(v, n)
                except _ERRORS as e:
                    pay[k] = {"error": f"{type(e).__name__}: {e}"}
    for k, v in vals.items():
        if k not in pay:
            pay[k] = preview(v, n)

    out: dict = {}
    for nid in g.nodes:
        if nid in errors:
            out[nid] = errors[nid]
        elif ports := _out_ports(g, nid):  # primary port at top level + every port by name
            out[nid] = {**pay[(nid, ports[0])], "outputs": {p: pay[(nid, p)] for p in ports}}
        else:
            out[nid] = pay[(nid, None)]
        out[nid] = {**out[nid], **meta.get(nid, {})}  # per-node timing/log rides along (error payloads too)
    return out


def _preview(params: dict) -> dict:
    node_id, port, n = params["node_id"], params.get("out"), params.get("n") or preview_rows()
    g = Graph.from_dict(params["graph"]).upto(node_id)  # run only what feeds this node
    cache, errors, meta = _run_capture(g)
    ports = _out_ports(g, node_id)
    if node_id not in errors:
        _keep_arrays(g, node_id, cache[node_id])
    if node_id in errors:
        payload = errors[node_id]
    elif ports and not port:
        payload = {**preview(cache[node_id][ports[0]], n), "outputs": {p: preview(cache[node_id][p], n) for p in ports}}
    else:
        payload = preview(_value(g, cache, node_id, port), n)
    return {**payload, **meta.get(node_id, {})}


def _array_view(params: dict) -> dict:
    """Another view of a node's array from the last run or preview: rows/columns dimensions, positions of the
    others. Never runs the graph."""
    da = _ARRAYS.get((params["node_id"], params.get("out") or None))
    if da is None:
        raise ValueError("no array kept for this node: run the graph first")
    return array_view(da, params.get("rows"), params.get("columns"), params.get("index"), params.get("n") or preview_rows())


@_peek
def _schema(params: dict) -> dict:
    node_id = params["node_id"]
    g = Graph.from_dict(params["graph"]).upto(node_id)
    cache, errors, _ = _run_capture(g)
    if node_id in errors:
        return errors[node_id]
    return schema_of(_value(g, cache, node_id, params.get("out")))


def _frame_inputs(g: Graph, nid: str) -> list[tuple[str, str, str]]:
    """(port, table node id, its output port) triples whose columns `nid` could refer to: only frames actually
    wired in. Expression nodes have no frame port of their own; their triples use the port name "*".

    - A node with a frame input sees the frame(s) wired into it (none wired -> none).
    - A node without one (an expression, e.g. expr.column) sees the frame its consumer
      receives: walk downstream through expression nodes to the first node with a frame input.
    - Otherwise nothing: no guessing from unrelated sources on the canvas.
    """
    def frame_ports(x: str) -> list[str]:
        spec = REGISTRY.get(g.nodes[x].kind)
        return [p.name for p in spec.inputs if p.type in ("frame", "array")] if spec else []

    def raw_wired(x: str, ports: list[str]) -> list[tuple[str, str]]:
        return [(src, out) for p in ports for src, out in g.nodes[x].inputs.get(p, [])]

    def table_of(x: str, out: str) -> tuple[str, str]:
        """A port whose value isn't a table (group_by -> LazyGroupBy) passes through:
        use the table it was built from, so agg's columns are the grouped table's."""
        seen: set[str] = set()
        while x not in seen:
            seen.add(x)
            spec = REGISTRY.get(g.nodes[x].kind)
            if spec is None or not spec.outputs:
                break
            if next((p.type for p in spec.outputs if p.name == out), spec.outputs[0].type) in ("frame", "array"):
                break
            up = raw_wired(x, frame_ports(x))
            if not up:
                break
            x, out = up[0]
        return x, out

    def wired(x: str, ports: list[str]) -> list[tuple[str, str]]:
        return [table_of(src, out) for src, out in raw_wired(x, ports)]

    if ports := frame_ports(nid):
        return [(p, *table_of(src, out)) for p in ports for src, out in g.nodes[nid].inputs.get(p, [])]
    # ponytail: BFS to the first frame consumer; ambiguity (two frames) -> union. Good enough until someone complains.
    children: dict[str, list[str]] = {k: [] for k in g.nodes}
    for k, n in g.nodes.items():
        for refs in n.inputs.values():
            for src, _ in refs:
                children[src].append(k)
    seen, queue = {nid}, list(children[nid])
    while queue:
        x = queue.pop(0)
        if x in seen:
            continue
        seen.add(x)
        if ports := frame_ports(x):
            return [("*", src, out) for src, out in wired(x, ports)]   # the consumer defines the frame context, wired or not
        queue += children[x]
    return []


@_peek
def _input_schema(params: dict) -> dict[str, dict[str, str]]:
    """{port: {column: dtype}} of the table(s) wired into a node (expression nodes: port "*" = the
    frame their consumer receives). Column order is the table's. {} when nothing is connected.
    A wire from a multi-output node gives the columns of the port it comes from."""
    g = Graph.from_dict(params["graph"])
    nid = params["node_id"]
    if nid not in g.nodes:
        return {}
    out: dict[str, dict[str, str]] = {}
    seen: dict[tuple[str, str], dict[str, str]] = {}
    for port, src, src_out in _frame_inputs(g, nid):
        if (src, src_out) not in seen:
            sub = g.upto(src)
            cache, errors, _ = _run_capture(sub)
            try:
                ok = src not in errors and cache.get(src) is not None
                seen[(src, src_out)] = schema_of(_value(sub, cache, src, src_out)) if ok else {}
            except ValueError:  # a wire from a port the node no longer has
                seen[(src, src_out)] = {}
        out.setdefault(port, {}).update(seen[(src, src_out)])
    return out


def _columns(params: dict) -> list[str]:
    """Column names relevant to a node -- feeds the frontend's column-name dropdown."""
    return sorted({c for sch in _input_schema(params).values() for c in sch})


def _import_node(params: dict) -> dict:
    """Register a user .py function as an 'Imported' node; returns its manifest entry."""
    return import_function(params["path"])


def _group_info(params: dict) -> dict:
    """Validate + register a group definition; returns the manifest entry its instances are drawn from (2.0)."""
    return group_info(params["definition"])


def _save_group(params: dict) -> dict:
    """Write a group definition to the library (2.1)."""
    return save_group(params["definition"], bool(params.get("overwrite")))


def _validate(params: dict) -> dict:
    g = Graph.from_dict(params["graph"])
    issues: list[dict] = []
    for nid, n in g.nodes.items():
        spec = REGISTRY.get(n.kind)
        if spec is None:
            issues.append({"node": nid, "issue": f"unknown kind {n.kind!r}"})
            continue
        for port in (p.name for p in spec.inputs if not p.optional):
            if not n.inputs.get(port):
                issues.append({"node": nid, "issue": f"missing required input {port!r}"})
    try:
        g.topo()
    except ValueError as e:
        issues.append({"issue": str(e)})
    return {"ok": not issues, "issues": issues}


HANDLERS = {
    "server_info": _server_info,
    "get_manifest": _get_manifest,
    "run_graph": _run_graph,
    "preview": _preview,
    "schema": _schema,
    "columns": _columns,
    "input_schema": _input_schema,
    "validate": _validate,
    "import_node": _import_node,
    "group_info": _group_info,
    "save_group": _save_group,
    "array_view": _array_view,
}


def handle(request: dict) -> dict:
    """Dispatch one request to a response. Pure -> unit-testable without a subprocess."""
    rid = request.get("id")
    fn = HANDLERS.get(request.get("method"))
    if fn is None:
        return {"id": rid, "error": {"message": f"unknown method {request.get('method')!r}"}}
    try:
        params = request.get("params") or {}
        if isinstance(params.get("graph"), dict) and params["graph"].get("groups"):
            register_groups(params["graph"]["groups"])   # 2.0: a graph doc carries the groups it uses
        return {"id": rid, "result": fn(params)}
    except _ERRORS as e:  # every error becomes a response, never a crash
        loggr.exception("method %r failed", request.get("method"))
        return {"id": rid, "error": {"message": f"{type(e).__name__}: {e}"}}


_LOG_KEEP_DAYS = 7


def _setup_logging() -> Path:
    """One log file per session under ~/.nota/logs, named by start time -> errors are traceable."""
    d = Path.home() / ".nota" / "logs"
    d.mkdir(parents=True, exist_ok=True)
    # prune logs older than _LOG_KEEP_DAYS
    cutoff = time.time() - _LOG_KEEP_DAYS * 86400
    for f in d.glob("nota-*.log"):
        try:
            if f.stat().st_mtime < cutoff:
                f.unlink()
        except OSError:
            pass
    path = d / f"nota-{datetime.datetime.now():%Y%m%d-%H%M%S}.log"
    logging.basicConfig(
        filename=str(path), level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
    )
    loggr.info("session start (protocol %s, python %s, polars %s) -> %s",
               PROTOCOL_VERSION, platform.python_version(), pl.__version__, path)
    return path


def serve(inp, out) -> None:
    """Read JSON-lines from *inp*, write responses to *out*. Testable with StringIO."""
    for line in inp:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except json.JSONDecodeError as e:
            loggr.warning("bad json: %s", e)
            resp = {"id": None, "error": {"message": f"bad json: {e}"}}
        else:
            resp = handle(req)
        out.write(json.dumps(resp) + "\n")
        out.flush()


def _seed_presets() -> None:
    try:
        from nota.nodes.plots import seed_figure_presets

        seed_figure_presets()
    except Exception:  # best effort: the first plot run seeds again
        loggr.exception("could not seed figure presets")


def main() -> None:
    _setup_logging()
    try:
        import matplotlib

        matplotlib.use("Agg")  # headless: the macOS GUI backend refuses worker threads (preset seeding)
    except ImportError:
        pass
    load_user_imports()  # before load_user_nodes: a group may contain an imported node
    load_user_nodes()
    threading.Thread(target=_seed_presets, daemon=True).start()  # behaviz import is slow: off the startup path
    # Protect the RPC channel: node code printing to stdout can't corrupt responses.
    real_out = sys.stdout
    sys.stdout = sys.stderr
    serve(sys.stdin, real_out)


if __name__ == "__main__":
    main()
