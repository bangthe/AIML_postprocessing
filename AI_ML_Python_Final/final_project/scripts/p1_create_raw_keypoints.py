import argparse
from pathlib import Path

import auto_setup  # first run: installs requirements.txt into final_project/.venv and reruns this script there
auto_setup.ensure()

import cv2
import mediapipe as mp
import numpy as np
from tqdm import tqdm


ROOT = Path(__file__).resolve().parent.parent
RAW_VIDEO_DIR = ROOT / "data" / "raw_videos"
RAW_KEYPOINT_DIR = ROOT / "data" / "raw_keypoints"
BUNDLED_VIDEO = RAW_VIDEO_DIR / "vPuIWaUvCb4.mp4"


def download_youtube(url):
    from pytubefix import YouTube

    youtube = YouTube(url)
    video_id = youtube.video_id
    path = RAW_VIDEO_DIR / f"{video_id}.mp4"
    if path.is_file() and path.stat().st_size:
        return path, video_id

    RAW_VIDEO_DIR.mkdir(parents=True, exist_ok=True)
    partial = path.with_suffix(".part")
    try:
        streams = youtube.streams.filter(file_extension="mp4")
        stream = streams.filter(res="480p", only_video=True).first()
        stream = stream or streams.filter(res="360p", only_video=True).first()
        stream = stream or streams.filter(progressive=True).order_by("resolution").first()
        if stream is None:
            raise ValueError("No suitable MP4 stream found")
        stream.download(output_path=str(RAW_VIDEO_DIR), filename=partial.name, skip_existing=False)
        partial.replace(path)
    except Exception as error:
        partial.unlink(missing_ok=True)
        raise SystemExit(
            f"YouTube download failed: {error}. Use --video with a local MP4 of the selected clip."
        ) from error

    print(f"Downloaded {path}")
    return path, video_id


def extract_3d_keypoints(video_path, dir_path=RAW_KEYPOINT_DIR, name="Data", model_complexity=1):
    cap = cv2.VideoCapture(str(video_path))
    rows = []
    frame_count = 0
    try:
        if not cap.isOpened():
            raise SystemExit(f"Could not open video: {video_path}")
        fps = cap.get(cv2.CAP_PROP_FPS)
        if not np.isfinite(fps) or fps <= 0:
            raise SystemExit(f"Could not read video FPS: {video_path}")
        reported_frames = int(cap.get(cv2.CAP_PROP_FRAME_COUNT))
        with mp.solutions.pose.Pose(
            static_image_mode=False,
            model_complexity=model_complexity,
            smooth_landmarks=True,
            enable_segmentation=False,
            min_detection_confidence=0.5,
            min_tracking_confidence=0.5,
        ) as pose, tqdm(total=reported_frames or None, desc="Extracting BlazePose 3D", ascii=True) as progress:
            while True:
                read, frame = cap.read()
                if not read:
                    break
                height, width = frame.shape[:2]
                if max(height, width) > 640:
                    scale = 640 / max(height, width)
                    frame = cv2.resize(
                        frame, (round(width * scale), round(height * scale)), interpolation=cv2.INTER_AREA
                    )
                result = pose.process(cv2.cvtColor(frame, cv2.COLOR_BGR2RGB))
                if result.pose_world_landmarks:
                    for index, landmark in enumerate(result.pose_world_landmarks.landmark):
                        rows.append((frame_count, index, landmark.x, -landmark.y, landmark.z, landmark.visibility))
                frame_count += 1
                progress.update()
    finally:
        cap.release()

    if not rows:
        raise SystemExit(f"No 3D poses detected in {frame_count} frames: {video_path}")
    output = Path(dir_path) / f"{name}.npz"
    output.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(
        output,
        data=np.asarray(rows),
        fps=fps,
        frame_count=frame_count,
        video_path=str(Path(video_path).resolve()),
        model_complexity=model_complexity,
    )
    print(f"Saved {len(rows) // 33}/{frame_count} detected frames at {fps:.3f} FPS to {output}")


def main():
    parser = argparse.ArgumentParser(description="Extract BlazePose 3D from the selected clip.")
    parser.add_argument("--video", type=Path, help="Use a local MP4 of the selected clip.")
    parser.add_argument("--model-complexity", type=int, choices=(0, 1, 2), default=1)
    args = parser.parse_args()
    if args.video is None and BUNDLED_VIDEO.is_file():
        # The clip is bundled with the project because YouTube often blocks scripted downloads.
        args.video = BUNDLED_VIDEO
    if args.video is not None:
        extract_3d_keypoints(args.video, name=args.video.stem, model_complexity=args.model_complexity)
        return

    url_list=["https://youtube.com/shorts/vPuIWaUvCb4?si=uAN5vplxe0-6rsaw"]
    for url in url_list:
        video_path, name = download_youtube(url)
        extract_3d_keypoints(video_path, RAW_KEYPOINT_DIR, name, args.model_complexity)


if __name__ == "__main__":
    main()
