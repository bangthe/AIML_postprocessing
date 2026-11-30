"""Motion-quality metrics as used in video-based 3D human motion papers, computed from per-frame joint dumps.

Input : Logs/BlazeDance/report/<run>_frames.csv  (written by Tools > BlazePose Dance > Analysis > Measure Report Metrics)
        columns: mode (rest|original|improved), frame, floor, <joint>_x/_y/_z ..., hips_qx/qy/qz/qw
        positions are in the character root's space = metres of the character (1.59 m tall).

Metrics (no ground truth needed):
  accel      mean joint acceleration |p[t+1]-2p[t]+p[t-1]| * fps^2           m/s^2   (smoothness; HMMR / VIBE line of work)
  jitter     mean joint jerk |third difference| * fps^3, in units of 10 m/s^3       (WHAM, CVPR 2024)
  skate      mean horizontal displacement of foot joints that touch the ground
             in two adjacent frames, mm                                              (PhysDiff, ICCV 2023; WHAM "FS")
  penetrate  mean depth of the lowest foot point below the ground (5 mm tolerance), mm (PhysDiff)
  float      mean height of the lowest foot point above the ground (5 mm tolerance), mm (PhysDiff)
  flip_frames  frames in which the pelvis turns more than 30 deg in one frame (global orientation jump)
Foot points are the ankle and toe joints, each measured relative to its own height in the rest pose
(the character standing on the floor), so "0" means "this joint is where it is when the foot is flat on the floor".
A foot joint "touches the ground" when it is less than 5 cm above that height (joint-based, as in SimDiff).
"""
import csv
import json
import sys
from pathlib import Path

import numpy as np

FPS = 30.0
TOL = 0.005          # PhysDiff tolerance
CONTACT = 0.05       # contact height threshold
FOOT_JOINTS = ("LeftFoot", "RightFoot", "LeftToes", "RightToes")


def load(path):
    with open(path, newline="", encoding="utf-8") as handle:
        rows = list(csv.DictReader(handle))
    joints = sorted({key[:-2] for key in rows[0] if key.endswith("_x")})
    out = {}
    for mode in ("rest", "original", "improved"):
        selected = [r for r in rows if r["mode"] == mode]
        if not selected:
            continue
        positions = np.array([[[float(r[f"{j}_{a}"]) for a in "xyz"] for j in joints] for r in selected])
        quats = np.array([[float(r[f"hips_q{a}"]) for a in "xyzw"] for r in selected])
        floor = np.array([float(r["floor"]) for r in selected])
        out[mode] = {"pos": positions, "quat": quats, "floor": floor}
    return joints, out


def quat_angle_deg(a, b):
    dot = np.abs(np.sum(a * b, axis=1)).clip(0, 1)
    return np.degrees(2 * np.arccos(dot))


def metrics(joints, data, mode):
    d = data[mode]
    p = d["pos"]
    accel = np.linalg.norm(p[2:] - 2 * p[1:-1] + p[:-2], axis=2) * FPS ** 2
    jerk = np.linalg.norm(p[3:] - 3 * p[2:-1] + 3 * p[1:-2] - p[:-3], axis=2) * FPS ** 3
    index = {j: i for i, j in enumerate(joints)}
    rest = data["rest"]["pos"][0]
    rest_floor = data["rest"]["floor"][0]
    feet = [index[j] for j in FOOT_JOINTS]
    # height of each foot joint above its own flat-foot height
    height = (p[:, feet, 1] - d["floor"][:, None]) - (rest[feet, 1] - rest_floor)
    lowest = height.min(axis=1)
    penetrate = np.maximum(-lowest - TOL, 0)
    floating = np.maximum(lowest - TOL, 0)
    contact = height < CONTACT
    both = contact[1:] & contact[:-1]
    step = np.linalg.norm((p[1:, feet] - p[:-1, feet])[:, :, [0, 2]], axis=2)
    turns = quat_angle_deg(d["quat"][1:], d["quat"][:-1])
    hands = [index[j] for j in ("LeftHand", "RightHand")]
    return {
        "accel_ms2": float(accel.mean()),
        "accel_hands_ms2": float(accel[:, hands].mean()),
        "jitter_10ms3": float(jerk.mean() / 10),
        "jitter_hands_10ms3": float(jerk[:, hands].mean() / 10),
        "skate_mm": float(step[both].mean() * 1000) if both.any() else 0.0,
        "contact_ratio": float(contact.any(axis=1).mean()),
        "penetrate_mm": float(penetrate.mean() * 1000),
        "float_mm": float(floating.mean() * 1000),
        "flip_frames_30deg": int((turns > 30).sum()),
        "max_pelvis_turn_deg": float(turns.max()),
    }


