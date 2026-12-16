import glob
import json
import os
import subprocess
import sys

from nota.cli import nota_to_graph_doc

exe = (
    os.path.abspath(sys.argv[1]) if os.path.isfile(sys.argv[1]) else sys.argv[1]
)  # relative exe path: resolve it (Windows)
p = subprocess.Popen([exe, *sys.argv[2:]], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)


def rpc(i, method, params):
    p.stdin.write(json.dumps({"id": i, "method": method, "params": params}) + "\n")
    p.stdin.flush()
    return json.loads(p.stdout.readline())


print("manifest kinds:", len(rpc(1, "get_manifest", {"tier": "all"})["result"]))
bad = 0
for i, f in enumerate(sorted(glob.glob("examples/**/*.nota", recursive=True)), 2):
    res = rpc(i, "run_graph", {"graph": nota_to_graph_doc(json.load(open(f, encoding="utf-8"))), "n": 20}).get(
        "result", {}
    )
    nodes = res.get("nodes", res)
    errs = [k for k, v in nodes.items() if isinstance(v, dict) and "error" in v]
    bad += bool(errs)
    print(f"{f}: {len(nodes)} nodes, {len(errs)} errors", errs[:3] if errs else "")
p.stdin.close()

# the same binary as a command line: `nota-server run file.nota`
f = sorted(glob.glob("examples/tutorial/*.nota"))[0]
cli = subprocess.run([exe, *sys.argv[2:], "run", f], capture_output=True, text=True)
print(f"cli run {f}: exit {cli.returncode}", cli.stderr[-500:] if cli.returncode else "")
bad += cli.returncode != 0
sys.exit(1 if bad else 0)
