import argparse
import json
from pathlib import Path
import sys

import auto_setup  # first run: installs requirements.txt into final_project/.venv and reruns this script there
auto_setup.ensure()

import cv2
import matplotlib
import numpy as np

from p1_2_post_processing import OUT_DIR, ROOT, load_pose_rows

sys.path.insert(0, str(ROOT))
from utils.viser_test import POSE_CONNECTIONS

matplotlib.use("Agg")
from matplotlib import pyplot as plt


def compare_heights(times, raw, target, frame_ids, representative, output):
    figure, axes = plt.subplots(2, 1, figsize=(10, 6), sharex=True, sharey=True, layout="constrained")
    for axis, motion, title in zip(axes, (raw, target), ("Raw - hip-relative", "After supplied height correction")):
        for landmark, label, color in ((31, "Left foot index", "#b74116"), (32, "Right foot index", "#146f8c")):
            heights = np.full(len(times), np.nan)
            heights[frame_ids] = motion[:, landmark, 1]
            axis.plot(times, heights, label=label, color=color, linewidth=1)
        axis.axhline(0, color="#596472", linestyle="--", linewidth=0.8)
        for frame in representative:
            axis.axvline(times[frame], color="#838d98", linewidth=0.7)
        axis.set(title=title, ylabel="Y (m)")
        axis.grid(alpha=0.18)
        axis.legend(loc="upper right")
    axes[-1].set_xlabel("Source video time (s)")
    figure.savefig(output, dpi=150)
    plt.close(figure)


def compare_frames(video, fps, raw, target, indices, frame_ids, output):
    figure = plt.figure(figsize=(10, 4 * len(indices)), layout="constrained")
    poses = np.concatenate((raw[indices], target[indices]))
    left, bottom, back = poses.min(axis=(0, 1))
    right, top, front = poses.max(axis=(0, 1))
    xlim = (left - 0.1, right + 0.1)
    ylim = (min(bottom, 0) - 0.08, max(top, 0) + 0.08)
    zlim = (back - 0.1, front + 0.1)
    floor_x, floor_z = np.meshgrid(xlim, zlim)

    cap = cv2.VideoCapture(str(video))
    try:
        for row, index in enumerate(indices):
            frame = int(frame_ids[index])
            image_axis = figure.add_subplot(len(indices), 3, row * 3 + 1)
            image_axis.axis("off")
            image_axis.set_title(f"Source frame {frame} / {frame / fps:.2f} s")
            cap.set(cv2.CAP_PROP_POS_FRAMES, frame)
            read, image = cap.read()
            if read:
                image_axis.imshow(cv2.cvtColor(image, cv2.COLOR_BGR2RGB))
            else:
                image_axis.text(0.5, 0.5, "Source frame unavailable", ha="center")
            for column, (motion, title, color) in enumerate(
                ((raw, "Raw", "#b74116"), (target, "Height corrected", "#087f86")), start=2
            ):
                axis = figure.add_subplot(len(indices), 3, row * 3 + column, projection="3d", proj_type="ortho")
                axis.plot_surface(floor_x, floor_z, np.zeros_like(floor_x), color="#9dabbd", alpha=0.24)
                pose = motion[index]
                for first, second in POSE_CONNECTIONS:
                    xyz = pose[[first, second]]
                    axis.plot(xyz[:, 0], xyz[:, 2], xyz[:, 1], color=color, linewidth=2)
                axis.scatter(pose[31:33, 0], pose[31:33, 2], pose[31:33, 1], color="#222831", s=26)
                axis.set(xlim=xlim, ylim=zlim, zlim=ylim, xticks=[], yticks=[], zlabel="Y (m)", title=title)
                axis.set_box_aspect((np.ptp(xlim), np.ptp(zlim), np.ptp(ylim)))
                axis.view_init(elev=14, azim=-72)
    finally:
        cap.release()
    figure.savefig(output, dpi=150)
    plt.close(figure)


def main():
    parser = argparse.ArgumentParser(description="Measure and visualize the extracted 3D motion before and after correction.")
    parser.add_argument("input", type=Path, nargs="?", default=ROOT / "data" / "raw_keypoints" / "vPuIWaUvCb4.npz",
                        help="Raw NPZ with video FPS and frame count (default: the bundled clip).")
    parser.add_argument("--video", type=Path, help="Override the source MP4 path stored in the NPZ.")
    args = parser.parse_args()

    rows = load_pose_rows(args.input)
    frame_ids = rows[:, 0, 0].astype(int)
    raw = rows[:, :, 2:5]
    target = np.load(OUT_DIR / f"{args.input.stem}_target.npy")
    with np.load(args.input) as archive:
        fps = float(archive["fps"])
        frame_count = int(archive["frame_count"])
        complexity = int(archive["model_complexity"])
        video = args.video or Path(str(archive["video_path"]))
    ground_y = raw[:, 31:33, 1].min(axis=1)
    if (
        target.shape != raw.shape
        or not np.array_equal(target[:, :, (0, 2)], raw[:, :, (0, 2)])
        or not np.array_equal(target[:, :, 1], np.maximum(raw[:, :, 1] - ground_y[:, None], 0))
    ):
        raise ValueError("Saved output does not match the supplied height correction")
    if frame_ids[-1] >= frame_count or not np.isfinite(fps) or fps <= 0:
        raise ValueError("Invalid source video metadata")

    clamped = raw[:, :, 1] < ground_y[:, None]
    foot_visibility = rows[:, 31:33, 5].min(axis=1)
    # Select the largest downward clipping and the least visible foot pair.
    indices = sorted({int(np.argmax(clamped.sum(axis=1))), int(np.argmin(foot_visibility))})
    representative = [int(frame_ids[index]) for index in indices]
    output = ROOT / "data" / "output" / args.input.stem
    output.mkdir(parents=True, exist_ok=True)
    compare_heights(
        np.arange(frame_count) / fps, raw, target, frame_ids, representative, output / "foot_heights.png",
    )
    compare_frames(video, fps, raw, target, indices, frame_ids, output / "pose_comparison.png")

    metrics = {
        "fps": fps,
        "video_frames": frame_count,
        "detected_frames": len(frame_ids),
        "missing_frames": frame_count - len(frame_ids),
        "model_complexity": complexity,
        "raw_lower_toe_y_m_min": float(ground_y.min()),
        "raw_lower_toe_y_m_median": float(np.median(ground_y)),
        "raw_lower_toe_y_m_max": float(ground_y.max()),
        "corrected_lower_toe_abs_y_m_max": float(np.max(np.abs(target[:, 31:33, 1].min(axis=1)))),
        "frames_with_clamping": int(clamped.any(axis=1).sum()),
        "clamped_landmarks": int(clamped.sum()),
        "frames_with_foot_visibility_below_0_5": int((foot_visibility < 0.5).sum()),
        "representative_frames": [
            {
                "frame": int(frame_ids[index]),
                "seconds": float(frame_ids[index] / fps),
                "raw_lower_toe_y_m": float(ground_y[index]),
                "lowest_foot_visibility": float(foot_visibility[index]),
                "clamped_landmarks": int(clamped[index].sum()),
            }
            for index in indices
        ],
    }
    (output / "metrics.json").write_text(json.dumps(metrics, indent=2) + "\n", encoding="utf-8")
    print(f"Saved comparison and metrics to {output}")


if __name__ == "__main__":
    main()
