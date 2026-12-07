"""Regenerate examples/data/training.csv (made-up, seeded). Run from the repo root.

36 subjects, 3 groups of 12, 5 sessions each; scores rise faster with more training.
"""

import csv
import random
from pathlib import Path

SLOPE = {"control": 0.3, "low": 1.5, "high": 3.0}  # points gained per session

rng = random.Random(7)
rows = []
for g, (group, slope) in enumerate(SLOPE.items()):
    for i in range(12):
        subject = f"R{g * 12 + i + 1:02d}"
        baseline = rng.gauss(50, 5)  # each subject has its own level
        for session in range(1, 6):
            score = baseline + slope * (session - 1) + rng.gauss(0, 3)
            rows.append((subject, group, session, round(score, 1)))

out = Path("examples/data/training.csv")
out.parent.mkdir(parents=True, exist_ok=True)
with out.open("w", newline="", encoding="utf-8") as f:
    writer = csv.writer(f, lineterminator="\n")
    writer.writerow(("subject", "group", "session", "score"))
    writer.writerows(rows)
print(f"wrote {out} ({len(rows)} rows)")
