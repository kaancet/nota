"""Groups (composite nodes): a sub-graph that acts as one node (protocol 2.0, MASTER-PLAN M7).

A group is a second implementation of the duck interface the engine speaks (`invoke(inbound, params)` +
`public()` + `.inputs/.params/.outputs`), so it sits in REGISTRY next to reflected polars and @node builtins.

Definition = a `.nota` graph (`nodes` + `edges`, or a backend graph doc with `inputs`) plus
  name, doc, kind (`composite.*`), interface: {inputs: [{name, type?, doc?, default?}], outputs: [{name, type?, doc?}]}
Boundary: one `io.group_input` node (one output per interface input) and one `io.group_output` node (one input
per interface output). An interface input wired to an inner param becomes a param on the instance with that
param's spec (widget, choices); one wired to a frame/expr/series/array port becomes a required port.

Definitions live in the `.nota` (`groups: {kind: definition}`, registered per request by the server) or as JSON
in the library (`~/.nota/nodes/<kind>.json`, loaded at startup, written by `save_group`). A file definition shadows
the library one in REGISTRY; LIBRARY keeps the library copies apart (M8). v1 composites are not supported.
"""

from __future__ import annotations

import json
import logging
import os
import re
import warnings
from dataclasses import dataclass, field, replace
from pathlib import Path
from typing import Any

from .graph import Graph, evaluate, nota_to_graph_doc, port_value
from .registry import REGISTRY, ParamSpec, PortSpec, _port_json, register

loggr = logging.getLogger(__name__)

GROUP_INPUT, GROUP_OUTPUT = "io.group_input", "io.group_output"
_STRUCT = {"frame", "expr", "series", "array"}   # values that only travel on ports, never in a param
LIBRARY: dict[str, dict] = {}   # kind -> definition as saved in the library (not shadowed by file groups)
_SAFE_KIND = re.compile(r"composite\.[a-z0-9_]+")   # a library kind is also a file name


# --- boundary placeholders (registered from core, so NOT counted as nota.nodes builtins); never called ---
def _group_input() -> object:
    return None


def _group_output() -> None:
    return None


register(_group_input, GROUP_INPUT, "IO", is_method=False)
register(_group_output, GROUP_OUTPUT, "IO", is_method=False)


@dataclass
class GroupSpec:
    kind: str
    name: str
    inputs: list[PortSpec]       # interface inputs that feed a frame/expr/series/array port
    params: list[ParamSpec]      # the other interface inputs (wire-or-literal, like any param)
    outputs: list[PortSpec]
    graph: dict                  # inner backend graph doc
    gi: str | None               # id of the io.group_input node
    go: str                      # id of the io.group_output node
    definition: dict = field(default_factory=dict)
    doc: str = ""
    is_method: bool = False

    def invoke(self, inbound: dict[str, list], params: dict) -> Any:
        g = Graph.from_dict(self.graph)   # fresh per call: re-entrant, never mutates the definition
        cache: dict[str, Any] = {}
        if self.gi:
            vals = {p.name: params.get(p.name, p.default) for p in self.params}
            vals.update({p.name: inbound[p.name][0] for p in self.inputs if inbound.get(p.name)})
            cache[self.gi] = vals
        for nid in g.topo():
            if nid in (self.gi, self.go):
                continue
            n = g.nodes[nid]
            try:
                cache[nid] = evaluate(g, n, cache)
            except Exception as e:
                raise RuntimeError(f"inner node {nid!r} ({n.kind}) failed: {type(e).__name__}: {e}") from e
        refs = g.nodes[self.go].inputs
        out = {}
        for p in self.outputs:
            if refs.get(p.name):
                src, port = refs[p.name][0]
                out[p.name] = port_value(g, cache, src, port)
            else:
                warnings.warn(f"output {p.name!r} is not wired inside the group")
                out[p.name] = None
        return out if len(out) > 1 else out[self.outputs[0].name]

    def public(self) -> dict:
        return {
            "kind": self.kind,
            "category": "User generated",
            "label": self.name,
            "tier": "common",
            "doc": self.doc,
            "examples": "",
            "doc_url": None,
            "inputs": [_port_json(p) for p in self.inputs],
            "params": [vars(p) for p in self.params],
            "outputs": [_port_json(p) for p in self.outputs],
        }


def _slug(s: str) -> str:
    return re.sub(r"[^a-z0-9_]+", "_", s.strip().lower()).strip("_") or "node"


def build_group(defn: dict) -> GroupSpec:
    """Definition -> GroupSpec (validated, not registered). Raises ValueError with what is wrong."""
    if "interface" not in defn:
        raise ValueError("not a group definition (no `interface`; v1 composites are no longer supported)")
    name = defn.get("name") or "Group"
    kind = defn.get("kind") or f"composite.{_slug(name)}"
    if not kind.startswith("composite."):
        raise ValueError(f"group kind {kind!r} must start with 'composite.'")
    gdoc = nota_to_graph_doc(defn)
    g = Graph.from_dict(gdoc)
    g.topo()   # raises on a cycle
    ends = {k: [n.id for n in g.nodes.values() if n.kind == k] for k in (GROUP_INPUT, GROUP_OUTPUT)}
    for k, ids in ends.items():
        if len(ids) > 1:
            raise ValueError(f"group {kind!r} has {len(ids)} {k} nodes; one is allowed")
    gi, go = (ends[GROUP_INPUT] or [None])[0], (ends[GROUP_OUTPUT] or [None])[0]
    for n in g.nodes.values():
        if n.kind.startswith("composite."):
            raise ValueError(f"group {kind!r}: groups inside groups are not supported yet (node {n.id!r})")
        if n.kind not in REGISTRY:
            raise ValueError(f"group {kind!r}: node {n.id!r} uses unknown kind {n.kind!r}")

    face = defn["interface"]
    ins, outs = face.get("inputs", []), face.get("outputs", [])
    for side in (ins, outs):
        names = [x["name"] for x in side]
        if len(set(names)) != len(names):
            raise ValueError(f"group {kind!r}: duplicate interface names {names}")
    if not outs or go is None:
        raise ValueError(f"group {kind!r} has no output")

    # where each interface input goes: the first inner (node, port-or-param) wired from Group Input
    targets: dict[str, tuple] = {}
    for n in g.nodes.values():
        for port, refs in n.inputs.items():
            for src, out in refs:
                if src == gi:
                    if out not in {x["name"] for x in ins}:
                        raise ValueError(f"group {kind!r}: node {n.id!r} reads undeclared input {out!r}")
                    targets.setdefault(out, (n, port))
    stray = set(g.nodes[go].inputs) - {x["name"] for x in outs}
    if stray:
        raise ValueError(f"group {kind!r}: Group Output has undeclared outputs {sorted(stray)}")

    inputs, params = [], []
    for x in ins:
        pname, doc, n_port = x["name"], x.get("doc", ""), targets.get(x["name"])
        spec = REGISTRY[n_port[0].kind] if n_port else None
        port = next((p for p in spec.inputs if p.name == n_port[1]), None) if spec else None
        par = next((p for p in spec.params if p.name == n_port[1]), None) if spec else None
        typ = x.get("type") or (port.type if port else "scalar" if par else "any")
        if port and port.type in _STRUCT:   # a table/expr never goes into a param, even a port-or-literal one
            inputs.append(PortSpec(pname, typ, doc=doc or port.doc))
        elif par:   # R5: the instance shows the inner param's editor (widget, choices)
            current = n_port[0].params.get(par.name, par.default)
            params.append(replace(par, name=pname, default=x.get("default", current), required=False,
                                  doc=doc or par.doc))
        else:
            params.append(ParamSpec(pname, typ, x.get("default"), False, doc=doc))

    outputs = []
    for x in outs:
        refs = g.nodes[go].inputs.get(x["name"])
        sspec = REGISTRY.get(g.nodes[refs[0][0]].kind) if refs and refs[0][0] in g.nodes else None
        sport = next((p for p in sspec.outputs if p.name == refs[0][1]), None) if sspec else None
        if sspec and len(sspec.outputs) == 1:
            sport = sspec.outputs[0]   # a single-output source: the wire's port name doesn't matter
        base = sport or PortSpec(x["name"], x.get("type") or "any")
        outputs.append(replace(base, name=x["name"], variadic=False, optional=False, doc=x.get("doc", base.doc)))

    return GroupSpec(kind=kind, name=name, inputs=inputs, params=params, outputs=outputs, graph=gdoc,
                     gi=gi, go=go, definition={**defn, "kind": kind}, doc=defn.get("doc", ""))


def register_groups(defs: dict[str, dict]) -> list[str]:
    """Register the groups a graph doc carries (`groups: {kind: definition}`); they shadow library ones.
    ponytail: rebuilt on every request (cheap: no data is touched); cache by definition hash if it ever shows."""
    for kind, d in defs.items():
        spec = build_group({**d, "kind": kind})
        REGISTRY[spec.kind] = spec
    return list(defs)


def group_info(definition: dict) -> dict:
    """Validate + register one definition; return the manifest entry its instances are drawn from."""
    spec = build_group(definition)
    REGISTRY[spec.kind] = spec
    return spec.public()


def save_group(definition: dict, overwrite: bool = False) -> dict:
    """Validate a definition and write it to the library as `<kind>.json` (2.1). Refuses to replace a different
    library copy unless `overwrite`. Returns the manifest entry plus `library` (the saved definition)."""
    spec = build_group(definition)
    if not _SAFE_KIND.fullmatch(spec.kind):
        raise ValueError(f"library kind {spec.kind!r} must be 'composite.' + lowercase letters, digits, _")
    d = spec.definition
    if spec.kind in LIBRARY and LIBRARY[spec.kind] != d and not overwrite:
        raise ValueError(f"the library already has a different {spec.kind!r}")
    folder = user_nodes_dir()
    folder.mkdir(parents=True, exist_ok=True)
    (folder / f"{spec.kind}.json").write_text(json.dumps(d, indent=2), encoding="utf-8")
    LIBRARY[spec.kind] = d
    REGISTRY[spec.kind] = spec
    return {**spec.public(), "library": d}


def user_nodes_dir() -> Path:
    return Path(os.environ.get("NOTA_USER_NODES") or Path.home() / ".nota" / "nodes")


def load_user_nodes(directory: str | Path | None = None) -> list[str]:
    """Register every group definition in the user dir. Called at startup. Returns loaded kinds."""
    d = Path(directory) if directory else user_nodes_dir()
    if not d.exists():
        return []
    loaded = []
    for f in sorted(d.glob("*.json")):
        if f.name == "imports.json":   # imported-function paths (registry.py), not a group
            continue
        try:
            spec = build_group(json.loads(f.read_text(encoding="utf-8")))
            REGISTRY[spec.kind] = spec
            LIBRARY[spec.kind] = spec.definition
            loaded.append(spec.kind)
        except Exception as e:  # noqa: BLE001 -- one bad file shouldn't sink startup
            loggr.warning("skip user node %s: %s", f.name, e)
    return loaded
