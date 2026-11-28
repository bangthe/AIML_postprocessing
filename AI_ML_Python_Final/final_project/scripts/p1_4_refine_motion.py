"""Compare CPU-only arm refinement on the selected choreography clip."""

import argparse
import json
import sys
from pathlib import Path

import auto_setup  # first run: installs requirements.txt into final_project/.venv and reruns this script there
auto_setup.ensure()

import cv2
import matplotlib
import numpy as np
import pandas as pd

from p1_2_post_processing import (
    ROOT, RAW_KEYPOINTS_DIR, create_height_corrected_target, export_unity_csv, load_pose_rows,
)

sys.path.insert(0, str(ROOT))
from utils.viser_test import POSE_CONNECTIONS

matplotlib.use("Agg")
from matplotlib import pyplot as plt

ARMS = (11, 12, 13, 14, 15, 16)
SEGMENTS = ((11, 13), (13, 15), (12, 14), (14, 16))
HANDS = {15: (17, 19, 21), 16: (18, 20, 22)}
RIGHT_ELBOW, RIGHT_WRIST = 14, 16
WINDOWS = {
    "gesture": (3.17, 3.83),
    "quiet_motion": (8.13, 8.67),
    "overlap": (14.66, 16.19),
    "occlusion": (21.10, 25.76),
}
COLORS = {"A": "#52677d", "B": "#b06c16", "Weighted": "#735ab0", "C": "#008272"}


def runs(mask, frames):
    indices = np.flatnonzero(mask)
    if not len(indices):
        return []
    breaks = (np.diff(indices) != 1) | (np.diff(frames[indices]) != 1)
    return np.split(indices, np.flatnonzero(breaks) + 1)


def smooth(raw, visibility, frames, uncertain, radius=2, weighted=False):
    result = raw.copy()
    for block in runs(np.ones(len(frames), dtype=bool), frames):
        for position, index in enumerate(block):
            neighbors = block[max(0, position - radius):position + radius + 1]
            if not weighted:
                result[index, ARMS, :] = raw[neighbors][:, ARMS].mean(axis=0)
                continue
            offsets = frames[neighbors] - frames[index]
            design = np.vander(offsets, N=min(2, radius) + 1, increasing=True)
            for joint in ARMS:
                if uncertain[index, joint]:
                    continue
                usable = ~uncertain[neighbors, joint]
                if usable.sum() < 3 or (visibility[neighbors[usable], joint] >= 0.5).sum() < 2:
                    continue
                # Multiplying both sides makes the least-squares weight visibility squared.
                weights = visibility[neighbors[usable], joint, None]
                values = raw[neighbors[usable], joint]
                result[index, joint] = np.linalg.lstsq(
                    design[usable] * weights, values * weights, rcond=None
                )[0][0]
    return result


def carry_wrist_offsets(raw, refined):
    """Keep each BlazePose hand landmark's original offset from its wrist."""
    for wrist, fingers in HANDS.items():
        refined[:, fingers] = raw[:, fingers] + (refined[:, wrist] - raw[:, wrist])[:, None, :]


def forearm_lengths(poses):
    return np.linalg.norm(poses[:, RIGHT_WRIST] - poses[:, RIGHT_ELBOW], axis=1)


def constrain_forearm(poses, visibility, uncertain, reference, tolerance=0.08, strength=0.65):
    result = poses.copy()
    direction = poses[:, RIGHT_WRIST] - poses[:, RIGHT_ELBOW]
    lengths = np.linalg.norm(direction, axis=1)
    safe = (lengths > 1e-8) & ~uncertain[:, [RIGHT_ELBOW, RIGHT_WRIST]].any(axis=1)
    confidence = visibility[:, [RIGHT_ELBOW, RIGHT_WRIST]].min(axis=1)
    weight = np.clip((confidence - 0.35) / 0.35, 0, 1)
    error = reference - lengths
    excess = np.sign(error) * np.maximum(np.abs(error) - tolerance * reference, 0)
    shift = np.clip(strength * weight[safe] * excess[safe], -0.05, 0.05)
    result[safe, RIGHT_WRIST] += direction[safe] / lengths[safe, None] * shift[:, None]
    return result


def elbow_angles(poses):
    upper = poses[:, 12] - poses[:, RIGHT_ELBOW]
    lower = poses[:, RIGHT_WRIST] - poses[:, RIGHT_ELBOW]
    return np.degrees(np.arctan2(np.linalg.norm(np.cross(upper, lower), axis=1),
                                 np.einsum("ij,ij->i", upper, lower)))


def measure(poses, frames, times, target_mask):
    wrist = poses[:, RIGHT_WRIST] - poses[:, [23, 24]].mean(axis=1)
    movement = np.linalg.norm(np.diff(wrist, axis=0), axis=1)
    lengths = forearm_lengths(poses)
    xy_length = np.linalg.norm((poses[:, RIGHT_WRIST] - poses[:, RIGHT_ELBOW])[:, :2], axis=1)
    angles = elbow_angles(poses)
    gesture = np.flatnonzero(target_mask["gesture"])
    peak = gesture[np.argmin(angles[gesture])]
    quiet = target_mask["quiet_motion"]
    overlap = target_mask["overlap"]
    return {
        "quiet_wrist_step_median_mm": float(np.median(movement[quiet[:-1] & quiet[1:] & (np.diff(frames) == 1)]) * 1000),
        "gesture_min_elbow_angle_deg": float(angles[peak]),
        "gesture_peak_frame": int(frames[peak]),
        "gesture_peak_seconds": float(times[peak]),
        "overlap_forearm_median_cm": float(np.median(lengths[overlap]) * 100),
        "overlap_forearm_p05_cm": float(np.quantile(lengths[overlap], .05) * 100),
        "overlap_front_xy_median_cm": float(np.median(xy_length[overlap]) * 100),
    }


def plot_evidence(times, poses, visibility, uncertain, reference, output):
    fig, axes = plt.subplots(2, 2, figsize=(10.4, 6.8), layout="constrained")
    gesture, overlap, depth, occlusion = axes.flat
    for label, motion in poses.items():
        color = COLORS[label]
        gesture.plot(times, elbow_angles(motion), label=label, color=color, linewidth=1.5)
        overlap.plot(times, forearm_lengths(motion) * 100, color=color, linewidth=1.5)
    overlap.axhline(reference * 100, linestyle="--", linewidth=1, color="#626971", label="Reference")
    overlap.legend(loc="lower right")
    for label in ("A", "C"):
        motion = poses[label]
        delta = motion[:, RIGHT_WRIST] - motion[:, RIGHT_ELBOW]
        depth.plot(times, np.linalg.norm(delta, axis=1) * 100, color=COLORS[label], label=f"{label} XYZ")
        depth.plot(times, np.linalg.norm(delta[:, :2], axis=1) * 100, color=COLORS[label],
                   linestyle="--", label=f"{label} XY")
    for axis, region, title, ylabel in (
        (gesture, "gesture", "Fast elbow bend", "Angle (deg)"),
        (overlap, "overlap", "Right forearm while hands overlap", "3D length (cm)"),
        (depth, "overlap", "Front-plane length vs. 3D length", "Length (cm)"),
        (occlusion, "occlusion", "Right wrist visibility", "Visibility"),
    ):
        first, last = WINDOWS[region]
        axis.set(xlim=(first, last), xlabel="Source video time (s)", ylabel=ylabel, title=title)
        axis.grid(alpha=0.2)
    gesture.legend(ncols=2, loc="best", fontsize=8)
    depth.legend(ncols=2, loc="best", fontsize=8)
    occlusion.plot(times, visibility[:, RIGHT_WRIST], color=COLORS["A"])
    occlusion.axhline(0.5, linestyle="--", linewidth=1, color="#626971")
    occlusion.fill_between(times, 0, 1, where=uncertain[:, RIGHT_WRIST], color="#c97a1d", alpha=0.22)
    occlusion.set_ylim(0, 1)
    fig.savefig(output, dpi=165)
    plt.close(fig)


def plot_views(video, frame, time_s, raw, refined, output):
    """Put front and oblique projections of the same pose next to the source."""
    figure, axes = plt.subplots(1, 4, figsize=(11.2, 4.3), layout="constrained")
    cap = cv2.VideoCapture(str(video))
    try:
        cap.set(cv2.CAP_PROP_POS_FRAMES, frame)
        read, image = cap.read()
    finally:
        cap.release()
    if not read:
        plt.close(figure)
        raise ValueError(f"Could not read source video frame {frame}")

    axes[0].imshow(cv2.cvtColor(image, cv2.COLOR_BGR2RGB))
    axes[0].set_title(f"Original | {time_s:.2f}s")
    axes[0].axis("off")
    focus = [joint for joint in range(11, 33) if joint not in range(17, 23)]
    hip = raw[[23, 24]].mean(axis=0)
    panels = (
        (raw, 0, "A | Front projection", "A"),
        (raw, 60, "A | 60° view", "A"),
        (refined, 60, "C | 60° view", "C"),
    )
    projections = []
    for pose, angle, _, _ in panels:
        radians = np.deg2rad(angle)
        horizontal = (pose[:, 0] - hip[0]) * np.cos(radians) + (pose[:, 2] - hip[2]) * np.sin(radians)
        projections.append(np.column_stack((horizontal, pose[:, 1])))
    bounds = np.stack(projections)[:, focus]
    x_lo, y_lo = bounds.min(axis=(0, 1))
    x_hi, y_hi = bounds.max(axis=(0, 1))
    for axis, projected, (pose, _, title, name) in zip(axes[1:], projections, panels):
        axis.axhline(0, color="#c6ccd2", linewidth=0.9)
        for first, second in POSE_CONNECTIONS:
            emphasized = (first, second) == (RIGHT_ELBOW, RIGHT_WRIST)
            line = projected[[first, second]]
            axis.plot(*line.T, color=COLORS[name] if emphasized else "#9ca9b6",
                      linewidth=4 if emphasized else 1.6, solid_capstyle="round")
        axis.scatter(*projected[[RIGHT_ELBOW, RIGHT_WRIST]].T, color=COLORS[name], s=23, zorder=3)
        xyz = pose[RIGHT_WRIST] - pose[RIGHT_ELBOW]
        value = f"XY {np.linalg.norm(xyz[:2]) * 100:.1f} cm" if axis is axes[1] else f"XYZ {np.linalg.norm(xyz) * 100:.1f} cm"
        axis.set_title(f"{title}\n{value}")
        axis.set(xlim=(x_lo - .08, x_hi + .08), ylim=(y_lo - .06, y_hi + .1), aspect="equal")
        axis.axis("off")
    figure.suptitle("Hands overlap: view angle and estimated bone length", fontsize=15)
    figure.savefig(output, dpi=165)
    plt.close(figure)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--preview", action="store_true", help="Play A and C in the existing Viser viewer.")
    parser.add_argument("--video", type=Path, help="Override the source MP4 path stored in the NPZ.")
    args = parser.parse_args()
    path = RAW_KEYPOINTS_DIR / "vPuIWaUvCb4.npz"
    rows = load_pose_rows(path)
    frames = rows[:, 0, 0].astype(int)
    raw, visibility = rows[:, :, 2:5], rows[:, :, 5]
    with np.load(path) as archive:
        fps = float(archive["fps"])
        video = args.video or Path(str(archive["video_path"]))
    times = frames / fps
    regions = {name: (times >= start) & (times <= end) for name, (start, end) in WINDOWS.items()}
    uncertain = np.zeros(visibility.shape, dtype=bool)
    for joint in ARMS:
        for block in runs(visibility[:, joint] < 0.5, frames):
            if len(block) >= 10:
                uncertain[block, joint] = True

    calibration = ~np.logical_or.reduce(list(regions.values()))
    references = {}
    for joint_a, joint_b in SEGMENTS:
        reliable = calibration & (visibility[:, joint_a] >= 0.8) & (visibility[:, joint_b] >= 0.8)
        if not reliable.any():
            raise ValueError(f"No reliable calibration frames for segment {joint_a}-{joint_b}")
        distance = np.linalg.norm(raw[reliable, joint_a] - raw[reliable, joint_b], axis=1)
        references[f"{joint_a}-{joint_b}"] = float(np.median(distance))
    reference = references["14-16"]

    weighted = smooth(raw, visibility, frames, uncertain, weighted=True)
    methods = {
        "A": raw,
        "B": smooth(raw, visibility, frames, uncertain),
        "Weighted": weighted,
        "C": constrain_forearm(weighted, visibility, uncertain, reference),
    }
    for name, motion in methods.items():
        if name != "A":
            carry_wrist_offsets(raw, motion)
    poses = {name: create_height_corrected_target(motion) for name, motion in methods.items()}
    short_window = create_height_corrected_target(smooth(raw, visibility, frames, uncertain, radius=1, weighted=True))
    output = ROOT / "data" / "output" / path.stem / "bonus"
    output.mkdir(parents=True, exist_ok=True)
    metrics = {
        "fps": fps,
        "window_seconds": WINDOWS,
        "calibration_segment_medians_m": references,
        "right_wrist_long_low_visibility_frames": int(uncertain[:, RIGHT_WRIST].sum()),
        "methods": {name: measure(pose, frames, times, regions) for name, pose in poses.items()},
        "three_frame_linear_weighted_comparison": measure(short_window, frames, times, regions),
    }
    diagnostics = pd.DataFrame({
        "frame": frames, "time_s": times, "right_wrist_visibility": visibility[:, RIGHT_WRIST],
        "right_wrist_uncertain": uncertain[:, RIGHT_WRIST],
        "right_wrist_C_vs_A_mm": np.linalg.norm(poses["C"][:, RIGHT_WRIST] - poses["A"][:, RIGHT_WRIST], axis=1) * 1000,
    })
    for name, pose in poses.items():
        export_unity_csv(pose, output / f"{name}.csv", frames, visibility)
        diagnostics[f"{name}_forearm_cm"] = forearm_lengths(pose) * 100
        diagnostics[f"{name}_elbow_deg"] = elbow_angles(pose)
    diagnostics.to_csv(output / "frame_metrics.csv", index=False)
    (output / "metrics.json").write_text(json.dumps(metrics, indent=2) + "\n", encoding="utf-8")
    plot_evidence(times, poses, visibility, uncertain, reference, output / "motion_evidence.png")
    overlap = np.flatnonzero(regions["overlap"])
    lengths = forearm_lengths(poses["A"])[overlap]
    exemplar = overlap[np.argmin(np.abs(lengths - np.quantile(lengths, 0.05)))]
    if not video.is_file():
        video = ROOT / "data" / "raw_videos" / f"{path.stem}.mp4"
    plot_views(video, int(frames[exemplar]), times[exemplar], poses["A"][exemplar], poses["C"][exemplar],
               output / "overlap_views.png")
    print(f"Saved bonus comparison to {output}")
    if args.preview:
        from utils.viser_test import PoseViser

        PoseViser(fps=fps).play_two_sequences(poses["A"], poses["C"])


if __name__ == "__main__":
    main()
