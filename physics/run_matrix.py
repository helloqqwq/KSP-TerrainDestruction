#!/usr/bin/env python3
"""Run a parameter matrix of offline MPM impact cases.

Each case runs in its own process so that Taichi can allocate the grid/particle
fields for that resolution and avoid any stale compiled-kernel state.
"""

import argparse
import copy
import json
import subprocess
import sys
from pathlib import Path


def set_dotted(cfg, dotted, value):
    parts = dotted.split(".")
    cur = cfg
    for p in parts[:-1]:
        cur = cur[p]
    cur[parts[-1]] = value


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-config", required=True)
    parser.add_argument("--matrix", required=True)
    parser.add_argument("--out-root", required=True)
    parser.add_argument("--arch", default="gpu", choices=["gpu", "cpu"])
    parser.add_argument("--analyze", action="store_true")
    parser.add_argument("--skip-existing", action="store_true")
    args = parser.parse_args()

    base = json.load(open(args.base_config, encoding="utf-8"))
    matrix = json.load(open(args.matrix, encoding="utf-8"))
    cases = matrix["cases"] if isinstance(matrix, dict) else matrix
    root = Path(args.out_root)
    root.mkdir(parents=True, exist_ok=True)
    here = Path(__file__).resolve().parent
    solver = here / "mpm_impact.py"
    analyzer = here / "analyze_result.py"

    for i, item in enumerate(cases):
        label = item.get("label", f"case_{i:03d}")
        cfg = copy.deepcopy(base)
        for k, v in item.get("overrides", {}).items():
            set_dotted(cfg, k, v)
        cfg["name"] = label
        out_dir = root / label
        out_dir.mkdir(parents=True, exist_ok=True)
        cfg_path = out_dir / "input_config.json"
        with open(cfg_path, "w", encoding="utf-8") as fh:
            json.dump(cfg, fh, indent=2)

        if args.skip_existing and (out_dir / "metrics.json").exists():
            print(f"[skip] {label}")
            continue

        print(f"[run] {label}", flush=True)
        with open(out_dir / "solver.log", "w", encoding="utf-8") as log:
            r = subprocess.run(
                [sys.executable, str(solver), "--config", str(cfg_path),
                 "--output", str(out_dir), "--arch", args.arch],
                stdout=log, stderr=subprocess.STDOUT,
            )
        if r.returncode != 0:
            print(f"[failed] {label} returncode={r.returncode}")
            continue
        if args.analyze:
            with open(out_dir / "analysis.log", "w", encoding="utf-8") as log:
                subprocess.run(
                    [sys.executable, str(analyzer), "--case-dir", str(out_dir)],
                    stdout=log, stderr=subprocess.STDOUT,
                )
        print(f"[done] {label}", flush=True)


if __name__ == "__main__":
    main()
