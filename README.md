# 3D Motion Data Post-Processing (BlazePose → Unity)

댄스 영상에서 MediaPipe BlazePose로 3D 관절을 추출하고(Python), Unity에서 캐릭터에 입혀 재생한다.

## 1. 데이터 추출 (Python)

```
cd AI_ML_Python_Final/final_project/scripts
python p1_create_raw_keypoints.py
python p1_2_post_processing.py
```

- 패키지를 미리 설치할 필요가 없다. 첫 실행 때 `requirements.txt`의 패키지가 사용자 폴더의 `.blazedance_env`에 자동으로 설치된다(인터넷 필요, 몇 분). 실행한 Python 자체에는 아무것도 설치하지 않는다.
- mediapipe 0.10.21은 Python 3.10~3.12에서만 설치된다. 다른 버전으로 실행하면 Windows에서는 전용 Python 3.12를 같은 폴더에 내려받아 사용한다.
- 영상은 `data/raw_videos/vPuIWaUvCb4.mp4`에 들어 있다. 결과는 `data/processed/vPuIWaUvCb4_target.csv`이고, Unity가 이 파일을 바로 읽는다.
- `p1_3_compare_motion.py`(보정 전후 그래프), `p1_4_refine_motion.py`(팔 스무딩 비교 실험)는 분석용이다. Unity 재생에는 필요 없다.

## 2. 시각화 (Unity 6000.6.0f1)

1. Unity Hub에서 `AI_ML_Unity_Final/UnityProject`를 추가해 연다. `BlazePose` 씬이 자동으로 열리고 두 캐릭터가 서 있다.
2. Play를 누르면 두 캐릭터가 같은 영상 프레임에 맞춰 춤춘다.
   - `World` (원점): 1버전. 1단계에서 만든 CSV에 추가 후처리를 적용한다.
   - `World_GivenCode` (x = −5.5): 원본 코드 방식. 주어진 높이 보정만 한 CSV를 원본 리타게팅으로 재생한다.
3. 메뉴 `Tools > BlazePose Dance > Compare Original vs Improved`로 두 방식의 지표를 다시 측정할 수 있다(결과는 `Logs/BlazeDance/`).
