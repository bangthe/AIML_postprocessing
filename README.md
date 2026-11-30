# 3D Motion Data Post-Processing (BlazePose → Unity)

댄스 영상에서 MediaPipe BlazePose로 3D 관절을 추출하고(Python), Unity에서 캐릭터에 입혀 재생한다.

## 실행 흐름

```
[1] Python 실행 → [2] 데이터 추출 → [3] 후처리 → [4] Unity 열기 → [5] Play
```

1. **환경 설정: 할 일 없음.** 아래 스크립트를 처음 실행하면 `requirements.txt`의 패키지가 사용자 폴더의 `~/.blazedance_env`에 자동 설치된다(인터넷 필요, 첫 회 몇 분, 약 1.1GB). 실행한 Python에는 아무것도 설치하지 않는다. Python이 3.10~3.12가 아니면 Python 3.12를 자동으로 내려받아 쓴다.
2. **데이터 추출**
   ```
   cd AI_ML_Python_Final/final_project/scripts
   python p1_create_raw_keypoints.py
   ```
   → `data/raw_keypoints/vPuIWaUvCb4.npz` (영상은 `data/raw_videos/`에 포함)
3. **후처리**
   ```
   python p1_2_post_processing.py
   ```
   → `data/processed/vPuIWaUvCb4_target.csv` (Unity가 이 파일을 바로 읽는다)
4. **Unity 6000.6.0f1**로 `AI_ML_Unity_Final/UnityProject`를 연다. `BlazePose` 씬이 자동으로 열리고 두 캐릭터가 서 있다.
5. **Play**를 누르면 두 캐릭터가 같은 영상 프레임에 맞춰 춤춘다.
   - `World` (원점): 강화버전. 3단계의 CSV에 강화 후처리·시각화를 적용한다.
   - `World_GivenCode` (x = −5.5): 원본 코드 방식. 주어진 높이 보정만 한 CSV를 원본 리타게팅으로 재생한다.

## 코드 구분

| 구분 | 파일 | 역할 |
|---|---|---|
| **실행 (필수)** | `AI_ML_Python_Final/final_project/scripts/p1_create_raw_keypoints.py` | 영상 → 3D 관절 추출 (복잡도 1) |
| | `.../scripts/p1_2_post_processing.py` | 높이 보정, 가시도·프레임 번호 보존, 검증 → Unity용 CSV |
| | `.../scripts/auto_setup.py` | 첫 실행 때 패키지 자동 설치 (모든 Python 스크립트가 사용) |
| | `AI_ML_Unity_Final/UnityProject/Assets/Scripts/` | 재생과 시각화. 강화 후처리 `DanceRetarget/BlazePoseMotionFilter.cs`, 강화 시각화 `DanceRetarget/BlazePoseHumanoidSolver.cs`, 재생 `ExtractingEditor/BlazeDataExtraction.cs` |
| | `.../Assets/Editor/OpenBlazePoseScene.cs` | 프로젝트를 처음 열 때 씬을 자동으로 연다 |
| **분석 (선택)** | `.../scripts/p1_3_compare_motion.py` | 보정 전후 그래프 |
| | `.../scripts/p1_4_refine_motion.py` | 팔 스무딩 방식 비교 (PPT 2장 작은 그래프) |
| | `analysis/measure_complexity.py` | 모델 복잡도 0/1/2 비교 (PPT 2장 "첫째") |
| | `analysis/measure_postprocessing.py` | 후처리 단계 지표와 단계별 기여 (PPT 2장) |
| | `analysis/measure_visualization.py`, `analysis/standard_metrics.py` | 캐릭터 지표, 원본 vs 강화, 단계별 기여도 (PPT 3·4장) |
| | `.../Assets/Editor/BlazeDanceAnalysis.cs`, `BlazeDanceDevTools.cs` | Unity 측정 메뉴 (`Tools > BlazePose Dance`) |

분석 코드는 재생에 필요 없다. 실행 흐름 1~5만으로 시각화까지 끝난다.

## PPT 수치 재현 (분석, 선택)

실행 흐름 1~4를 마친 뒤:

1. Unity에서 **Play**를 누르고, 메뉴 `Tools > BlazePose Dance > Analysis > Measure Report Metrics`를 실행한다(수십 초). 측정 파일이 `AI_ML_Unity_Final/UnityProject/Logs/BlazeDance/`에 생긴다. 씬 설정은 측정 후 원래대로 돌아간다.
2. 저장소 루트에서:
   ```
   python analysis/measure_postprocessing.py    # PPT 2장 표·그래프 수치
   python analysis/measure_visualization.py     # PPT 3·4장 수치
   python analysis/measure_complexity.py        # PPT 2장 복잡도 비교 (영상을 세 번 추출, 몇 분)
   ```
   결과는 화면과 `analysis/output/*.md`에 표로 나온다. 복잡도 비교의 추출 속도는 PC마다 다르므로 복잡도 사이의 비율을 본다.
