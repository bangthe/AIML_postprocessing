"""[분석용] PPT 2장 "첫째": BlazePose 모델 복잡도 0/1/2 비교 (추출 속도, 놓친 프레임, 뼈 길이 편차).

같은 영상을 복잡도 0, 1, 2로 각각 추출한다(p1의 추출 함수 그대로). 몇 분 걸린다.
    python analysis/measure_complexity.py
결과: 화면 출력 + analysis/output/complexity_metrics.md (추출본은 analysis/output/complexity/)
속도는 PC마다 다르므로 절대값보다 복잡도 사이의 비율을 볼 것.
"""
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "AI_ML_Python_Final" / "final_project"
sys.path.insert(0, str(PROJECT / "scripts"))
import auto_setup  # first run: installs requirements.txt into ~/.blazedance_env and reruns this script there
auto_setup.ensure()

import cv2  # noqa: E402
import numpy as np  # noqa: E402
import p1_create_raw_keypoints as p1  # noqa: E402
from p1_2_post_processing import load_pose_rows  # noqa: E402

VIDEO = PROJECT / "data" / "raw_videos" / "vPuIWaUvCb4.mp4"
OUT = Path(__file__).resolve().parent / "output"


def bone_deviation_pct(raw):
    """HumanScore-style bone-length consistency: mean relative L1 deviation from each bone's temporal median (%)."""
    bones = ((11, 13), (13, 15), (12, 14), (14, 16), (23, 25), (25, 27), (24, 26), (26, 28), (11, 12), (23, 24))
    values = []
    for a, b in bones:
        length = np.linalg.norm(raw[:, a] - raw[:, b], axis=1)
        median = np.median(length)
        values.append(np.mean(np.abs(length - median)) / median * 100)
    return float(np.mean(values))


def main():
    capture = cv2.VideoCapture(str(VIDEO))
    total = int(capture.get(cv2.CAP_PROP_FRAME_COUNT))
    video_fps = capture.get(cv2.CAP_PROP_FPS)
    capture.release()
    folder = OUT / "complexity"
    folder.mkdir(parents=True, exist_ok=True)
    lines = ["# 추출 모델 복잡도 비교 (PPT 2장)", "", f"영상 {total}프레임, {video_fps:.0f} fps. 속도는 이 PC에서 잰 값.", "",
             "| 복잡도 | 추출 속도 (fps) | 검출 프레임 | 뼈 길이 편차 (%) |", "|---:|---:|---:|---:|"]
    for c in (0, 1, 2):
        start = time.perf_counter()
        p1.extract_3d_keypoints(VIDEO, folder, f"c{c}", model_complexity=c)
        seconds = time.perf_counter() - start
        rows = load_pose_rows(folder / f"c{c}.npz")
        line = f"| {c} | {total / seconds:.1f} | {len(rows)}/{total} | {bone_deviation_pct(rows[:, :, 2:5]):.1f} |"
        lines.append(line)
        print(line, flush=True)
    (OUT / "complexity_metrics.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
