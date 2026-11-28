import argparse
from pathlib import Path
import sys

import auto_setup  # first run: installs requirements.txt into final_project/.venv and reruns this script there
auto_setup.ensure()

import numpy as np
import pandas as pd


ROOT = Path(__file__).resolve().parent.parent
RAW_KEYPOINTS_DIR = ROOT / "data" / "raw_keypoints"
OUT_DIR = ROOT / "data" / "processed"
COLUMNS = ["frame", "landmark", "x", "y", "z", "visibility"]


def load_pose_rows(npz_path):
    """Return the landmark table sorted by source frame and landmark (T, 33, 6)."""
    with np.load(npz_path) as archive:
        data = archive["data"]
    if data.ndim != 2 or data.shape[1] != 6 or not len(data) or len(data) % 33:
        raise ValueError(f"Invalid landmark table in {npz_path}: {data.shape}")
    if not np.isfinite(data).all():
        raise ValueError(f"Non-finite landmark data in {npz_path}")
    rows = data[np.lexsort((data[:, 1], data[:, 0]))].reshape(-1, 33, 6)
    frames = rows[:, 0, 0]
    if (
        np.any(rows[:, :, 1] != np.arange(33))
        or np.any(rows[:, :, 0] != frames[:, None])
        or np.any(frames < 0)
        or np.any(frames != np.floor(frames))
        or np.any(np.diff(frames) <= 0)
    ):
        raise ValueError(f"Invalid frame or landmark IDs in {npz_path}")
    return rows


def load_raw_keypoints(npz_path):
    """Load BlazePose XYZ data (T, 33, 3)."""
    return load_pose_rows(npz_path)[:, :, 2:5]


def create_height_corrected_target(raw_seq):
    """Use the lower foot index as the per-frame floor, then clamp negative Y."""
    seq = raw_seq.copy()
    ground_y = np.minimum(seq[:, 31, 1], seq[:, 32, 1])
    seq[:, :, 1] -= ground_y[:, None]
    seq[:, :, 1] = np.maximum(seq[:, :, 1], 0)
    return seq


def export_unity_csv(motion, output_path, frame_ids=None, visibility=None):
    frame_count, landmark_count, _ = motion.shape
    if frame_ids is None:
        frame_ids = np.arange(frame_count)
    if visibility is None:
        visibility = np.ones((frame_count, landmark_count))

    table = pd.DataFrame(motion.reshape(-1, 3), columns=["x", "y", "z"])
    table["frame"] = np.repeat(frame_ids, landmark_count)
    table["landmark"] = np.tile(np.arange(landmark_count), frame_count)
    table["visibility"] = visibility.ravel()
    output_path = Path(output_path)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    table.to_csv(output_path, columns=COLUMNS, index=False)
    print(f"Saved {len(table)} landmark rows to {output_path}")


def main():
    parser = argparse.ArgumentParser(description="Apply the supplied height correction.")
    parser.add_argument("input", nargs="?", type=Path, help="Process a single raw NPZ file.")
    parser.add_argument("--preview", action="store_true", help="Compare detected frames in Viser.")
    parser.add_argument("--fps", type=float, help="Source FPS override for Viser or older archives.")
    args = parser.parse_args()
    paths = [args.input] if args.input is not None else sorted(RAW_KEYPOINTS_DIR.glob("*.npz"))
    if not paths:
        parser.exit(1, f"No raw NPZ files in {RAW_KEYPOINTS_DIR}. Run p1_create_raw_keypoints.py first.\n")

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    for path in paths:
        rows = load_pose_rows(path)
        raw = rows[:, :, 2:5]
        corrected = create_height_corrected_target(raw)
        frame_ids = rows[:, 0, 0].astype(int)
        visibility = rows[:, :, 5]
        for label, motion in (("raw", raw), ("target", corrected)):
            name = f"{path.stem}_{label}"
            np.save(OUT_DIR / f"{name}.npy", motion)
            export_unity_csv(motion, OUT_DIR / f"{name}.csv", frame_ids, visibility)

    if args.preview:
        with np.load(path) as archive:
            fps = args.fps if args.fps is not None else archive.get("fps")
        if fps is None or not np.isfinite(fps) or fps <= 0:
            parser.error("--preview requires valid source FPS metadata or --fps")
        sys.path.insert(0, str(ROOT))
        from utils.viser_test import PoseViser

        if len(frame_ids) != frame_ids[-1] - frame_ids[0] + 1:
            print("Viser preview plays detected frames only. Use CSV frame IDs for source alignment.")
        PoseViser(fps=float(fps)).play_two_sequences(raw, corrected)


if __name__ == "__main__":
    main()

