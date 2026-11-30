"""[분석용] PPT 2장 수치: 후처리 단계(캐릭터에 입히기 전 관절 데이터)의 품질과 단계별 기여.

먼저 Unity에서 Play를 누른 뒤  Tools > BlazePose Dance > Analysis > Measure Report Metrics  를 실행해
Logs/BlazeDance/filtered_landmarks.csv 를 만든다. 그다음  python analysis/measure_postprocessing.py
결과: 화면 출력 + analysis/output/postprocessing_metrics.md
"""
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "AI_ML_Python_Final" / "final_project" / "scripts"))
import auto_setup  # first run: installs requirements.txt into ~/.blazedance_env and reruns this script there
auto_setup.ensure()

import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402

UNITY = ROOT / "AI_ML_Unity_Final" / "UnityProject"
DUMP = UNITY / "Logs" / "BlazeDance" / "filtered_landmarks.csv"
GIVEN_CSV = UNITY / "Assets" / "Data" / "BlazePoseCSV_Given" / "vPuIWaUvCb4_given_target.csv"
OUT = Path(__file__).resolve().parent / "output"
FPS = 30.0

BODY = [11, 12, 13, 14, 15, 16, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32]       # torso, limbs, feet (no face / fingers)
BONES = [(11, 13), (13, 15), (12, 14), (14, 16), (23, 25), (25, 27), (24, 26), (26, 28)]


def load_dump():
    df = pd.read_csv(DUMP)
    clips = {}
    for (src, var), g in df.groupby(["source", "variant"], sort=False):
        g = g.sort_values(["frame", "landmark"])
        n = g["frame"].nunique()
        clips[(src, var)] = (g[["x", "y", "z"]].to_numpy().reshape(n, 33, 3), g["visibility"].to_numpy().reshape(n, 33))
    return clips


def given_moving_average():
    """The original BlazePoseDataFile import: 5-frame moving average written back in place (frame order)."""
    df = pd.read_csv(GIVEN_CSV).sort_values(["frame", "landmark"])
    n = df["frame"].nunique()
    p = df[["x", "y", "z"]].to_numpy().reshape(n, 33, 3).astype(np.float64)
    for f in range(n):                                   # in place, like the original loop
        lo, hi = max(0, f - 2), min(n - 1, f + 2)
        p[f] = p[lo:hi + 1].mean(axis=0)
    p = p * np.array([-1.0, 1.0, -1.0])                  # same axes as the Unity dump
    p -= 0.5 * (p[:, 23:24] + p[:, 24:25])
    return p


def torso_rotation(p):
    right = p[:, 24] - p[:, 23]
    up = 0.5 * (p[:, 11] + p[:, 12]) - 0.5 * (p[:, 23] + p[:, 24])
    x = right / np.linalg.norm(right, axis=1, keepdims=True)
    z = np.cross(x, up); z /= np.linalg.norm(z, axis=1, keepdims=True)
    y = np.cross(z, x)
    return np.stack([x, y, z], axis=2)


def metrics(p, reference=None):
    b = p[:, BODY]
    jerk = np.diff(b, 3, axis=0) * FPS ** 3
    lengths = np.stack([np.linalg.norm(p[:, a] - p[:, c], axis=1) for a, c in BONES], axis=1)
    med = np.median(lengths, axis=0)
    r = torso_rotation(p)
    rel = np.einsum("fij,fik->fjk", r[:-1], r[1:])
    ang = np.degrees(np.arccos(np.clip((np.trace(rel, axis1=1, axis2=2) - 1) / 2, -1, 1)))
    out = {
        "jitter_10ms3": float(np.linalg.norm(jerk, axis=2).mean() / 10),
        "bone_dev_pct": float((np.abs(lengths - med) / med).mean() * 100),
        "torso_turn_30deg_frames": int((ang > 30).sum()),
        "torso_turn_max_deg": float(ang.max()),
        "wrist_p99_speed_ms": float(np.percentile(np.linalg.norm(np.diff(p[:, [15, 16]], axis=0), axis=2) * FPS, 99)),
    }
    if reference is not None:
        out["shift_cm"] = float(np.linalg.norm(p[:, BODY] - reference[:, BODY], axis=2).mean() * 100)
    return out


def main():
    if not DUMP.is_file():
        sys.exit(f"{DUMP} 가 없다. Unity에서 Play 후 Tools > BlazePose Dance > Analysis > Measure Report Metrics 를 먼저 실행할 것.")
    clips = load_dump()
    given_in = clips[("World_GivenCode", "input")][0]
    ours_in = clips[("World", "input")][0]
    rows = {
        "원본: 높이 보정만": metrics(given_in, given_in),
        "원본: + Unity 5프레임 이동평균": metrics(given_moving_average(), given_in),
        "원본 데이터 + 강화 후처리": metrics(clips[("World_GivenCode", "full")][0], given_in),
        "강화버전 (복잡도 1)": metrics(clips[("World", "full")][0], ours_in),
    }
    cols = [("jitter_10ms3", "Jitter (10 m/s³)"), ("bone_dev_pct", "뼈 길이 편차 (%)"), ("torso_turn_30deg_frames", "몸통 급회전 >30° (프레임)"),
            ("torso_turn_max_deg", "최대 급회전 (°)"), ("wrist_p99_speed_ms", "손목 상위 1% 속도 (m/s)"), ("shift_cm", "입력에서 움직인 거리 (cm)")]
    lines = ["# 후처리 단계 측정 (PPT 2장)", "", "골반 중심 관절 좌표(캐릭터에 입히기 전), 몸통·팔다리·발 16관절, 30 fps.", "",
             "| 설정 | " + " | ".join(l for _, l in cols) + " |", "|---|" + "---:|" * len(cols)]
    for name, m in rows.items():
        lines.append(f"| {name} | " + " | ".join(f"{m[k]:.1f}" for k, _ in cols) + " |")

    steps = [("no_temporal_smoothing", "시간축 스무딩"), ("no_flip_repair", "뒤집힘 복원"), ("no_outlier_removal", "이상치 제거"),
             ("no_adaptive", "속도 적응"), ("no_confidence_weight", "가시도 가중")]
    lines += ["", "## 단계별 기여 (강화버전에서 하나씩 빼고 측정)", "", "| 뺀 단계 | Jitter | 급회전 >30° | 최대 급회전 (°) | 손목 상위 1% 속도 (m/s) |", "|---|---:|---:|---:|---:|"]
    full = rows["강화버전 (복잡도 1)"]
    lines.append(f"| 없음 (강화버전 전체) | {full['jitter_10ms3']:.1f} | {full['torso_turn_30deg_frames']} | {full['torso_turn_max_deg']:.0f} | {full['wrist_p99_speed_ms']:.1f} |")
    for var, label in steps:
        if ("World", var) not in clips:
            continue
        m = metrics(clips[("World", var)][0], ours_in)
        lines.append(f"| {label} | {m['jitter_10ms3']:.1f} | {m['torso_turn_30deg_frames']} | {m['torso_turn_max_deg']:.0f} | {m['wrist_p99_speed_ms']:.1f} |")

    OUT.mkdir(exist_ok=True)
    (OUT / "postprocessing_metrics.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
