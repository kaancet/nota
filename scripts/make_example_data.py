"""Regenerate the made-up, seeded data in examples/data. Run from the repo root.

training.csv: 36 subjects, 3 groups of 12, 5 sessions each; scores rise faster with more training.
trials.csv: 300 trials, half under a drug; brighter stimuli (contrast) give faster reactions (rt_ms), the drug
    slows them; lick latency is skewed,
    pupil size is normal.
accuracy_grid.csv: share of correct trials for every contrast x delay pair (a 10 x 10 grid).
"""

import csv
import math
import random
from pathlib import Path


def write(name: str, header: tuple, rows: list) -> None:
    out = Path("examples/data") / name
    out.parent.mkdir(parents=True, exist_ok=True)
    with out.open("w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f, lineterminator="\n")
        writer.writerow(header)
        writer.writerows(rows)
    print(f"wrote {out} ({len(rows)} rows)")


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

write("training.csv", ("subject", "group", "session", "score"), rows)

rng = random.Random(11)
trials = []
for trial in range(1, 301):
    condition = "drug" if trial % 2 else "saline"  # alternating sessions
    contrast = rng.uniform(0.05, 1.0)
    rt = 620 - 260 * contrast + (70 if condition == "drug" else 0) + rng.gauss(0, 45)  # brighter -> faster, drug -> slower
    lick = rng.expovariate(1 / 180)  # waiting time: mostly short, a few long
    pupil = rng.gauss(3.5, 0.4)  # normal
    trials.append((trial, condition, round(contrast, 3), round(rt, 1), round(lick, 1), round(pupil, 2)))
write("trials.csv", ("trial", "condition", "contrast", "rt_ms", "lick_latency_ms", "pupil_mm"), trials)

grid = []
for i in range(10):
    contrast = round(0.1 * (i + 1), 1)
    for j in range(10):
        delay = round(0.5 * (j + 1), 1)
        # psychometric curve over contrast; the longer the delay, the closer to chance (0.5)
        accuracy = 0.5 + 0.48 * math.exp(-delay / 8) / (1 + math.exp(-(contrast - 0.35) * 12))
        grid.append((contrast, delay, round(accuracy, 3)))
write("accuracy_grid.csv", ("contrast", "delay_s", "accuracy"), grid)
