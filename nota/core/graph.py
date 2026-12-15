"""Headless graph: plain-Python nodes + edges, topological run, JSON round-trip.

Knows nothing about DPG or any GUI. Values flowing on edges are whatever the
node kinds return -- LazyFrame, Expr, scalar. The graph doc IS the save file.
"""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from typing import Any

from .registry import REGISTRY


@dataclass
class GNode:
    id: str
    kind: str
    params: dict = field(default_factory=dict)
    # port name -> list of (src_node_id, src_out_port); list allows variadic ports
    inputs: dict[str, list[tuple[str, str]]] = field(default_factory=dict)


@dataclass
class Graph:
    nodes: dict[str, GNode] = field(default_factory=dict)

    def add(
        self, id: str, kind: str, params: dict | None = None, inputs: dict[str, list[tuple[str, str]]] | None = None
    ) -> Graph:
        self.nodes[id] = GNode(id, kind, params or {}, inputs or {})
        return self

    def connect(self, src: str, dst: str, port: str | None = None, out: str = "out") -> Graph:
        """Wire src.<out> -> dst.<port>, like dragging a link in the editor.

        port=None auto-picks when dst has exactly one input port. Variadic ports
        accumulate (connect again to add another wire); single ports get replaced.
        """
        for nid in (src, dst):
            if nid not in self.nodes:
                raise ValueError(f"no node {nid!r} in graph")
        spec = REGISTRY.get(self.nodes[dst].kind)
        ports = {p.name: p for p in spec.inputs} if spec else {}
        params = {p.name for p in spec.params} - set(ports) if spec else set()  # a wire may also feed a param
        if port is None:
            if len(ports) != 1:
                raise ValueError(f"{dst!r} has ports {list(ports)}; name one")
            port = next(iter(ports))
        elif ports and port not in ports and port not in params:
            raise ValueError(f"{dst!r} ({self.nodes[dst].kind}) has no port or param {port!r}; ports: {list(ports)}")

        # type check: block a clear mismatch (e.g. Expr wired into a frame port).
        # "scalar" is our fuzzy fallback -> stay permissive, only block strict!=strict.
        src_spec = REGISTRY.get(self.nodes[src].kind)
        src_out = next((o for o in src_spec.outputs if o.name == out), None) if src_spec else None
        strict = {"expr", "frame", "series", "array"}
        if src_out and ports.get(port):
            a, b = src_out.type, ports[port].type
            if a in strict and b in strict and a != b:
                raise ValueError(f"type mismatch: {src}.{out} is {a}, but {dst!r} port {port!r} wants {b}")
        if port in params and src_out and src_out.type in strict:
            raise ValueError(f"param {port!r} of {dst!r} takes a value, not a {src_out.type} ({src}.{out})")

        refs = self.nodes[dst].inputs
        if port in ports and ports[port].variadic:
            refs.setdefault(port, []).append((src, out))
        else:
            refs[port] = [(src, out)]  # single input: newest wire wins
        return self

    def disconnect(self, src: str, dst: str, port: str | None = None, out: str = "out") -> Graph:
        """Remove the src.<out> -> dst.<port> wire, like deleting a link in the editor.

        port=None removes the wire from every port of dst. Idempotent: removing a
        wire that isn't there is a no-op. Empty ports are cleaned up.
        """
        if dst not in self.nodes:
            raise ValueError(f"no node {dst!r} in graph")
        refs = self.nodes[dst].inputs
        for p in [port] if port is not None else list(refs):
            if p in refs:
                refs[p] = [r for r in refs[p] if r != (src, out)]
                if not refs[p]:
                    del refs[p]
        return self

    def remove(self, id: str) -> Graph:
        """Delete a node and every wire touching it, like deleting a box in the editor.

        Its own inputs go with it; any downstream wire fed by it is stripped too.
        """
        if id not in self.nodes:
            raise ValueError(f"no node {id!r} in graph")
        del self.nodes[id]
        for n in self.nodes.values():
            for p in list(n.inputs):
                n.inputs[p] = [r for r in n.inputs[p] if r[0] != id]
                if not n.inputs[p]:
                    del n.inputs[p]
        return self

    def topo(self) -> list[str]:
        indeg = {nid: 0 for nid in self.nodes}
        children: dict[str, list[str]] = {nid: [] for nid in self.nodes}
        for nid, n in self.nodes.items():
            deps = {src for refs in n.inputs.values() for (src, _) in refs}
            indeg[nid] = len(deps)
            for src in deps:
                children[src].append(nid)
        queue = [nid for nid, d in indeg.items() if d == 0]
        order: list[str] = []
        while queue:
            nid = queue.pop()
            order.append(nid)
            for c in children[nid]:
                indeg[c] -= 1
                if indeg[c] == 0:
                    queue.append(c)
        if len(order) != len(self.nodes):
            raise ValueError("graph has a cycle")
        return order

    def upto(self, nid: str) -> Graph:
        """The sub-graph of `nid` and its ancestors -- what a 'run to here' needs.

        Raises KeyError on an unknown `nid` (the caller turns it into an error response).
        """
        keep: set[str] = set()
        stack = [nid]
        while stack:
            x = stack.pop()
            if x in keep:
                continue
            keep.add(x)
            stack.extend(src for refs in self.nodes[x].inputs.values() for src, _ in refs)
        return Graph({k: self.nodes[k] for k in self.nodes if k in keep})

    def to_dict(self) -> dict:
        return {
            "nodes": [
                {
                    "id": n.id,
                    "kind": n.kind,
                    "params": n.params,
                    "inputs": {p: [list(r) for r in refs] for p, refs in n.inputs.items()},
                }
                for n in self.nodes.values()
            ]
        }

    @classmethod
    def from_dict(cls, d: dict) -> Graph:
        g = cls()
        for n in d["nodes"]:
            g.add(
                n["id"],
                n["kind"],
                dict(n.get("params") or {}),
                {p: [tuple(r) for r in refs] for p, refs in n.get("inputs", {}).items()},
            )
        return g

    def to_json(self) -> str:
        return json.dumps(self.to_dict(), indent=2)

    @classmethod
    def from_json(cls, s: str) -> Graph:
        return cls.from_dict(json.loads(s))


def port_value(graph: Graph, cache: dict[str, Any], src: str, out: str) -> Any:
    """The value a wire from `src`'s port `out` carries. A multi-output node caches a dict {port: value}; a
    single-output node its value, whatever the port name."""
    v = cache[src]
    if graph.nodes[src].kind == "io.group_input":  # a group's inputs: one dict, one port per name (composite.py)
        if out not in v:
            raise ValueError(f"the group has no input {out!r}")
        return v[out]
    spec = REGISTRY.get(graph.nodes[src].kind)
    if spec is None or len(spec.outputs) < 2 or v is None:
        return v
    if out not in v:
        raise ValueError(f"node {src!r} has no output {out!r} (outputs: {', '.join(p.name for p in spec.outputs)})")
    return v[out]


def nota_to_graph_doc(doc: dict) -> dict:
    """Frontend .nota (nodes + edges) -> backend graph doc (edges as `inputs` on targets); `groups` carried over.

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
    return {"nodes": list(nodes.values()), **({"groups": doc["groups"]} if doc.get("groups") else {})}


def evaluate(graph: Graph, n: GNode, cache: dict[str, Any]) -> Any:
    """Run one node on its upstream values. The one place a wire becomes a value and an output is checked:
    run(), composites and server._run_capture all use it."""
    spec = REGISTRY[n.kind]
    ports = {p.name for p in spec.inputs}
    wired = {p.name: p for p in spec.params if p.name not in ports}  # a wire into a param overrides its value
    inbound, params = {}, dict(n.params)  # n.params keeps the typed value: unwiring restores it
    for name, refs in n.inputs.items():
        vals = [port_value(graph, cache, src, out) for src, out in refs]
        if name in wired and vals:
            params[name] = _param_value(wired[name], vals[0])
        else:
            inbound[name] = vals
    v = spec.invoke(inbound, params)
    if len(spec.outputs) > 1:
        got = list(v) if isinstance(v, dict) else []
        for p in spec.outputs:
            if p.name not in got:
                raise ValueError(f"{n.kind} returned no {p.name!r} output (got: {', '.join(map(str, got)) or type(v).__name__})")
    return v


def _param_value(p, v: Any) -> Any:
    """A wired param value: a plain value, and one of the dropdown's options if it has them (checked only here,
    at run time: a wire can't know its value in advance)."""
    if type(v).__module__.startswith(("polars", "xarray")):  # LazyFrame, DataFrame, Series, Expr, DataArray
        raise ValueError(f"param {p.name!r} takes a value, got a {type(v).__name__}")
    choices = getattr(p, "choices", None)
    if choices and v not in choices:
        raise ValueError(f"param {p.name!r}: {v!r} is not one of {choices}")
    return v


def run(graph: Graph) -> dict[str, Any]:
    """Evaluate every node once in topological order. Returns node_id -> output value."""
    cache: dict[str, Any] = {}
    for nid in graph.topo():
        cache[nid] = evaluate(graph, graph.nodes[nid], cache)
    return cache
