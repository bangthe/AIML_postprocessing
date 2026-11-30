"""[분석용] PPT 3·4장 수치: 캐릭터에서 잰 움직임 품질 (원본 vs 강화, 단계별 기여도).

먼저 Unity에서 Play를 누른 뒤  Tools > BlazePose Dance > Analysis > Measure Report Metrics  를 실행해
Logs/BlazeDance/report/ 에 측정 파일을 만든다. 그다음  python analysis/measure_visualization.py
결과: 화면 출력 + analysis/output/visualization_metrics.md
"""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "AI_ML_Python_Final" / "final_project" / "scripts"))
import auto_setup  # first run: installs requirements.txt into ~/.blazedance_env and reruns this script there
auto_setup.ensure()

import numpy as np  # noqa: E402
import standard_metrics as sm  # noqa: E402

REPORT = ROOT / "AI_ML_Unity_Final" / "UnityProject" / "Logs" / "BlazeDance" / "report"
OUT = Path(__file__).resolve().parent / "output"

METRICS = [("accel_ms2", "Accel (m/s²)"), ("jitter_10ms3", "Jitter (10 m/s³)"), ("skate_mm", "Skate (mm)"),
           ("penetrate_mm", "Penetrate (mm)"), ("float_mm", "Float (mm)"), ("flip_frames_30deg", "골반 급회전 >30° (프레임)"),
           ("fidelity_deg", "입력 방향 차이 (°)")]
ABLATION = [("no_temporal_smoothing", "시간축 스무딩"), ("no_outlier_removal", "이상치 제거"), ("no_flip_repair", "좌우·깊이 뒤집힘 복원"),
            ("no_confidence_weight", "신뢰도(visibility) 가중"), ("no_occlusion_tuck", "가려진 팔 처리"), ("no_depth_recovery", "깊이 복원"),
            ("no_level_floor", "바닥 수평 맞춤"), ("no_foot_contact", "발 접지 고정"), ("no_root_motion", "골반 이동 복원"),
            ("no_rotation_smoothing", "회전 스무딩"), ("no_head_hands", "머리·손 방향"), ("core_only", "솔버 핵심만 (위 단계 모두 끔)")]


def improved_fidelity(run):
    """Mean segment direction error of the improved character against the input CSV (matching report, ALL row)."""
    text = (REPORT / f"{run}_report.txt").read_text(encoding="utf-8")
    return float(re.findall(r"^\s+ALL\s+([\d.]+)(?:\s+([\d.]+))?\s*$", text, re.M)[0][1])


def original_fidelity(run):
    """Mean of the Original column in the 'as stored' segment direction section of comparison.txt."""
    lines = (REPORT / f"{run}_comparison.txt").read_text(encoding="utf-8").splitlines()
    start = next(i for i, l in enumerate(lines) if l.startswith("segment direction error against the CSV exactly as stored"))
    values = []
    for line in lines[start + 2:]:
        if not line.strip():
            break
        values.append(float(line.split()[-2]))
    return float(np.mean(values))


def evaluate(run):
    joints, data = sm.load(REPORT / f"{run}_frames.csv")
    out = {mode: sm.metrics(joints, data, mode) for mode in ("original", "improved") if mode in data}
    out["improved"]["fidelity_deg"] = improved_fidelity(run)
    if "original" in out:
        out["original"]["fidelity_deg"] = original_fidelity(run)
    return out


def fmt(v):
    return f"{v:.0f}" if abs(v) >= 100 else f"{v:.1f}"


def main():
    if not (REPORT / "ours_frames.csv").is_file():
        sys.exit(f"{REPORT} 에 측정 파일이 없다. Unity에서 Play 후 Tools > BlazePose Dance > Analysis > Measure Report Metrics 를 먼저 실행할 것.")
    given, ours = evaluate("given"), evaluate("ours")
    lines = ["# 시각화 단계 측정 (PPT 3·4장)", "", "862프레임 전체, 캐릭터 자신의 크기(키 1.59 m) 기준. 낮을수록 좋다(입력 방향 차이는 후처리의 대가).", "",
             "## 3장: 원본 vs 강화", "",
             "| 지표 | 원본 코드 (높이 보정 + 원본 Unity) | 원본 데이터 + 강화 후처리 | 강화 시각화 데이터 + 강화 후처리 |",
             "|---|---:|---:|---:|"]
    for key, label in METRICS:
        lines.append(f"| {label} | {fmt(given['original'][key])} | {fmt(given['improved'][key])} | {fmt(ours['improved'][key])} |")

    lines += ["", "## 4장: 단계별 기여도 (강화버전에서 한 단계씩 빼고 다시 측정, 괄호는 전체 대비 변화)", "",
              "| 뺀 단계 | " + " | ".join(label for _, label in METRICS) + " |", "|---|" + "---:|" * len(METRICS)]
    full = ours["improved"]
    lines.append("| 없음 (강화버전 전체) | " + " | ".join(fmt(full[k]) for k, _ in METRICS) + " |")
    for run, label in ABLATION:
        if not (REPORT / f"{run}_frames.csv").is_file():
            continue
        m = evaluate(run)["improved"]
        cells = []
        for key, _ in METRICS:
            if full[key] > 0:
                cells.append(f"{fmt(m[key])} ({(m[key] / full[key] - 1) * 100:+.0f}%)")
            else:
                cells.append(fmt(m[key]) + (" (생김)" if m[key] > 0 else ""))
        lines.append(f"| {label} | " + " | ".join(cells) + " |")
    lines.append("| 원본 Unity 시각화 (같은 데이터) | " + " | ".join(fmt(ours["original"][k]) for k, _ in METRICS) + " |")

    OUT.mkdir(exist_ok=True)
    (OUT / "visualization_metrics.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
