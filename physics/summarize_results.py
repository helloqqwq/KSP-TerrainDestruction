#!/usr/bin/env python3
"""Collect solver/analysis metrics from a result tree into a CSV table."""

import argparse
import csv
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("root")
    parser.add_argument("--csv", default=None)
    args = parser.parse_args()
    root = Path(args.root)
    rows = []
    for metrics_path in sorted(root.glob("*/metrics.json")):
        case_dir = metrics_path.parent
        metrics = json.load(open(metrics_path, encoding="utf-8"))
        cfg = metrics["config"]
        imp = cfg.get("impactor", {})
        mat = cfg.get("material", {})
        fd = metrics.get("final_diagnostics", {})
        idg = metrics.get("initial_impact_diagnostics", {})
        a_path = case_dir / "analysis" / "analysis.json"
        ana = json.load(open(a_path, encoding="utf-8")) if a_path.exists() else {}
        row = {
            "case": case_dir.name,
            "shape": imp.get("shape"),
            "extents": "x".join(str(x) for x in imp.get("extents", [])),
            "mass": imp.get("mass"),
            "speed": imp.get("speed"),
            "angle_deg": imp.get("angle_deg"),
            "young_modulus": mat.get("young_modulus"),
            "dx": cfg.get("dx"),
            "impact_time": cfg.get("impact_time"),
            "initial_energy": idg.get("total_energy"),
            "final_energy": fd.get("total_energy"),
            "final_kinetic_energy": fd.get("total_kinetic_energy"),
            "active_particles": fd.get("active_particles"),
            "lost_particles": fd.get("lost_particles"),
            "mass": fd.get("mass"),
            "depth_estimate_m": ana.get("depth_estimate_m"),
            "rim_estimate_m": ana.get("rim_height_estimate_m"),
            "crater_area_m2": ana.get("crater_area_m2"),
            "rigid_ke_final": fd.get("rigid_kinetic_energy"),
        }
        rows.append(row)
    path = Path(args.csv) if args.csv else root / "summary.csv"
    if rows:
        with open(path, "w", newline="", encoding="utf-8") as fh:
            writer = csv.DictWriter(fh, fieldnames=list(rows[0].keys()))
            writer.writeheader()
            writer.writerows(rows)
    print(f"wrote {path} ({len(rows)} cases)")
    for row in rows:
        print(row["case"], "depth", row["depth_estimate_m"], "area", row["crater_area_m2"],
              "lost", row["lost_particles"])


if __name__ == "__main__":
    main()
