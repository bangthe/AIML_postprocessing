using System;
using System.Collections;
using System.Collections.Generic;
//using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.TextCore.Text;
//using System.Diagnostics;

public class BlazeDataExtraction : RealTimeAnimation
{
    // Original: the per-frame direction retargeting this project shipped with (kept untouched for comparison).
    // Improved: BlazePoseMotionFilter + BlazePoseHumanoidSolver, baked for the whole clip and played with interpolation.
    public enum RetargetMode { Original, Improved }
    // Where the BlazePose landmark figure (joint cubes + capsules) is shown.
    public enum LandmarkFigure { Hidden, Beside, Overlay }

    public bool b_play = false;
    public int StartFrame = 1;
    public BlazePoseDataFile _BlazeMotionData;
    public Actor Character;

    // joint root cubes
    public Transform jointRoot;
    public float cube_scale = 0.02f;
    public float human_size_scale = 5f;
    public float bone_size = 0.12f;

    public GameObject capsulePrefab;     // 기본 캡슐 프리팹
    [SerializeField]
    public List<GameObject> capsules = new List<GameObject>();
    public float capsuleRadius = 0.15f;


    private List<GameObject> jointCubes = new List<GameObject>();
    public BlazePoseSkeletonBuilder skel_build_bp;

    // ------------------------------------------------------------------ dance visualization (added)
    [Tooltip("Original = the retargeting this project shipped with. Improved = cleaned landmarks + full-body solver.")]
    public RetargetMode retargetMode = RetargetMode.Improved;

    [Tooltip("CSV that is played when no folder was picked with the CSV Loader. Relative paths start at the project folder.")]
    public string defaultCsvPath = "Assets/Data/BlazePoseCSV/vPuIWaUvCb4_target.csv";

    [Tooltip("Start dancing as soon as Play mode starts.")]
    public bool playOnStart = true;
    public bool loop = true;
    [Range(0.1f, 3f)] public float playbackSpeed = 1f;
    [Tooltip("Frame rate of the video the landmarks were extracted from.")]
    public float dataFps = 30f;

    public BlazePoseMotionFilter.Settings smoothing = new BlazePoseMotionFilter.Settings();
    public BlazePoseHumanoidSolver.Settings retargeting = new BlazePoseHumanoidSolver.Settings();

    public enum CueHands { Both, Left, Right }

    /// <summary>A hand shape held over a stretch of the video. BlazePose has no finger joints, so fingers are posed by cue.</summary>
    [Serializable]
    public class FingerCue
    {
        [Tooltip("Time in the video (seconds) from which the hand shape is fully formed.")]
        public float startSeconds = 5.6f;
        [Tooltip("Time in the video (seconds) at which the hand starts to open again.")]
        public float endSeconds = 7.3f;
        [Tooltip("The dancer's own left / right hand.")]
        public CueHands hands = CueHands.Both;
        public BlazePoseHumanoidSolver.HandShape shape = BlazePoseHumanoidSolver.HandShape.GunTwoFingers;
        [Tooltip("Seconds the fingers take to close before the start and to open after the end.")]
        public float blendSeconds = 0.15f;
    }

    [Tooltip("Finger poses by time. Outside of these stretches the fingers keep the model's rest pose (the landmarks carry no finger data).")]
    public List<FingerCue> fingerCues = new List<FingerCue> { new FingerCue() };

    [Tooltip("Find the floor under the character with a raycast, so the soles rest on its surface.")]
    public bool detectFloor = true;

    [Tooltip("BlazePose landmark figure: joint_root cubes joined by the Capsules.")]
    public LandmarkFigure landmarkFigure = LandmarkFigure.Beside;
    [Tooltip("Show the landmarks after clean-up. Off = exactly as stored in the CSV.")]
    public bool figureUsesCleanedData = true;
    [Tooltip("Size the landmark figure like the character. Off = use human_scale.")]
    public bool autoFigureScale = true;
    [Tooltip("Distance of the landmark figure from the character, in world units (to the character's left when positive).")]
    public float figureSideOffset = 5.5f;

    [Tooltip("Draw where the dancer's joints lie when laid out with the character's bone lengths (magenta), on top of the character.")]
    public bool showTargetMarkers = true;
    [Tooltip("Frame counter and matching numbers in the Game view.")]
    public bool showInfo = true;
    [Tooltip("Draw the info box in the top-right corner instead of the top-left (when two drivers share a scene).")]
    public bool infoTopRight = false;
    [Tooltip("Original mode only: show the same video frame as this (Improved) driver instead of counting frames on its own, so two characters side by side stay in step.")]
    public BlazeDataExtraction syncWith;
    [Tooltip("Original mode only: apply the 5-frame moving average when the CSV is imported. Off = play the CSV values exactly as stored (no post-processing at all).")]
    public bool originalImportSmoothing = true;

    [NonSerialized] public BlazePoseHumanoidSolver solver = new BlazePoseHumanoidSolver();
    [NonSerialized] public float playTime;            // seconds into the clip (Improved mode)
    [NonSerialized] public float figureScale = 5f;    // world units per BlazePose metre actually used for the landmark figure
    [NonSerialized] public float floorLocalY;
    private bool autoStarted = false;
    private bool rebakeRequested = false;
    private Transform capsuleRootTransform;
    private readonly Vector3[] figurePoints = new Vector3[BlazePoseHumanoidSolver.LandmarkCount];
    private GUIStyle infoStyle;

    // 회전 리타게팅용 캐시
    private Dictionary<int, Quaternion> boneRestRotations = new Dictionary<int, Quaternion>();
    private Dictionary<int, Vector3> boneRestDir = new Dictionary<int, Vector3>(); // 본이 바라보는 기본 방향
    private bool restPoseCaptured = false;

    // Blaze index별로 "어느 자식을 보고 방향을 잡을지" 정의
    // (부모 Blaze → 자식 Blaze)
    private static readonly Dictionary<int, int> directionChildMap = new Dictionary<int, int>
    {
        {11, 13}, // LeftUpperArm  -> LeftElbow
        {13, 15}, // LeftLowerArm  -> LeftWrist
        {12, 14}, // RightUpperArm -> RightElbow
        {14, 16}, // RightLowerArm -> RightWrist
        {23, 25}, // LeftUpperLeg  -> LeftKnee
        {25, 27}, // LeftLowerLeg  -> LeftAnkle
        {24, 26}, // RightUpperLeg -> RightKnee
        {26, 28}, // RightLowerLeg -> RightAnkle
        {27, 31}, // LeftFoot -> LeftToes
        {28, 32}, // RightFoot -> RightToes
    };

    protected override void Setup()
    {
        _BlazeMotionData = ScriptableObject.CreateInstance<BlazePoseDataFile>();
        b_play = false;
        cube_scale = 0.02f;
        autoStarted = false;
    }
    protected override void Close()
    {

    }

    //feed functions
    Vector3 ConvertBlazeToUnity(Vector3 bp)
    {
        // y축 반전, z축 방향 전환 (필요 시)
        return new Vector3(-bp.x, bp.y, -bp.z);
    }
    public void UpdateCubes(Transform jointRoot, Vector3[] currentPose)
    {
        if (jointRoot == null)
        {
            Debug.LogWarning(" joint_root is null. Please assign it first.");
            return;
        }

        if (currentPose == null || currentPose.Length == 0)
        {
            Debug.LogWarning("currentPose is empty.");
            return;
        }

        // joint_root 아래의 자식들 중 joint_i 이름을 가진 오브젝트를 찾아 업데이트
        for (int i = 0; i < currentPose.Length; i++)
        {
            Transform joint = jointRoot.Find($"joint_{i}");
            if (joint != null)
            {
                Vector3 position_blaze_to_unity = ConvertBlazeToUnity(currentPose[i])*human_size_scale;
                joint.localPosition = position_blaze_to_unity;
                joint.transform.localScale = new Vector3(capsuleRadius, capsuleRadius, capsuleRadius);

            }
            else
            {
                Debug.LogWarning($"⚠️ joint_{i} not found under {jointRoot.name}");
            }
        }
    }
    public Quaternion ComputeRotation(Vector3[] worldJointPos)
    {
        // 1. compute forward
        Vector3 leftShoulder = worldJointPos[11];
        Vector3 rightShoulder = worldJointPos[12];
        Vector3 leftHip = worldJointPos[23];
        Vector3 rightHip = worldJointPos[24];
        // 1.1. right vector
        Vector3 right_axis = rightShoulder - leftShoulder;
        right_axis[1] = 0; // horizontal projection of shoulder vector
        right_axis = right_axis.normalized;
        // 1.2. up vector
        Vector3 shoulder_center = (leftShoulder + rightShoulder)/2;
        Vector3 hip_center      = (leftHip + rightHip)/2;
        Vector3 up = (shoulder_center - hip_center).normalized;
        // 1.3. compute forward & orthogonalized up axis
        Vector3 forward_axis = Vector3.Cross(right_axis,up).normalized;
        Vector3 up_axis = Vector3.Cross(forward_axis,right_axis).normalized;

        // 2. compute rotation
        Matrix4x4 rotMatrix = Matrix4x4.identity;
        rotMatrix.SetColumn(0, new Vector4(right_axis.x, right_axis.y, right_axis.z, 0f));     // X axis
        rotMatrix.SetColumn(1, new Vector4(up_axis.x,    up_axis.y,    up_axis.z,    0f));     // Y axis
        rotMatrix.SetColumn(2, new Vector4(forward_axis.x, forward_axis.y, forward_axis.z, 0f)); // Z axis
        rotMatrix.SetColumn(3, new Vector4(0,0,0,1));

        return rotMatrix.rotation;
    }
    Vector3 ToPelvisLocal(Vector3 worldJoint, Quaternion pelvisRot, Vector3 pelvisPos)
    {
        // 1) translation 제거
        Vector3 p = worldJoint - pelvisPos;

        // 2) rotation 역변환 적용
        //   world → local 이므로 inverse 회전 적용
        return Quaternion.Inverse(pelvisRot) * p;
    }

    public void ComputeLocalPositions(Vector3[] worldJointPos, out Matrix4x4 origin, out Vector3[] localJointPos)
    {
        int hipL = 23;
        int hipR = 24;
        // pelvis position
        Vector3 hipPos = (worldJointPos[hipL] + worldJointPos[hipR]) * 0.5f;
        // pelvis rotation
        Quaternion hipRot = ComputeRotation(worldJointPos);
        // pelvis world origin
        Matrix4x4 pelvis = Matrix4x4.identity;
        pelvis.SetTRS(hipPos,hipRot,pelvis.GetScale());
        origin = pelvis;
        // compute local positions
        Vector3[] _localJntPos = new Vector3[worldJointPos.Length];
        for (int i=0; i <worldJointPos.Length; i++)
        {
            _localJntPos[i] = ToPelvisLocal(worldJointPos[i],hipRot,hipPos);
        }
        localJointPos = _localJntPos;

    }
    public void UpdateBlazePose(BlazePoseSkeletonBuilder skel_bp, Vector3[] currentPose)
    {
        if (currentPose == null || currentPose.Length == 0) return;
        if (skel_bp == null || skel_bp.boneMap == null || skel_bp.boneMap.Count == 0) return;
        if (Character == null || Character.Bones == null) return;

        // 첫 프레임에 아직 캡처 안 했으면 T-pose 기준 정보 저장
        if (!restPoseCaptured)
        {
            CaptureRestPose(skel_bp);
        }

        // 1) BlazePose 좌표를 Unity 좌표로 모두 변환
        Vector3[] worldJointPos = new Vector3[currentPose.Length];
        for (int i = 0; i < currentPose.Length; i++)
        {
            worldJointPos[i] = ConvertBlazeToUnity(currentPose[i]) * human_size_scale;
        }

        // 2) compute pelvis origin
        Matrix4x4 pelvis = Matrix4x4.identity;
        Vector3[] local_positions = new Vector3[currentPose.Length];
        ComputeLocalPositions(worldJointPos,out pelvis,out local_positions);
        // The landmarks are hip-centred: place them relative to where the character stands in the scene
        // (the root sits at the origin in a single-character scene, which keeps the original placement).
        Character.Bones[2].Transform.SetPositionAndRotation(Character.transform.position + pelvis.GetPosition(),pelvis.rotation);

        // 3) 각 본의 회전을 방향 벡터 기반으로 갱신
        foreach (var kv in skel_bp.boneMap)
        {
            int parentBlaze = kv.Key;
            int parentBone = kv.Value;

            int childBlaze;
            if (!directionChildMap.TryGetValue(parentBlaze, out childBlaze))
                continue;

            if (parentBlaze < 0 || parentBlaze >= worldJointPos.Length) continue;
            if (childBlaze < 0 || childBlaze >= worldJointPos.Length) continue;

            if (!boneRestRotations.ContainsKey(parentBone) ||
                !boneRestDir.ContainsKey(parentBone))
                continue;

            // BlazePose 기준 현재 방향 (부모 -> 자식)
            Vector3 targetDir = worldJointPos[childBlaze] - worldJointPos[parentBlaze];
            if (targetDir.sqrMagnitude < 1e-6f) continue;
            targetDir.Normalize();

            // 캐릭터 기본 포즈에서의 방향 / 회전
            Vector3 restDir = boneRestDir[parentBone];
            Quaternion restRot = boneRestRotations[parentBone];

            // 기본 방향 -> 현재 방향으로 회전 델타 계산
            Quaternion delta = Quaternion.FromToRotation(pelvis.rotation * restDir, targetDir);

            // 최종 회전 = 델타 * 기본 회전
            Character.Bones[parentBone].Transform.rotation = delta * pelvis.rotation * restRot;
        }
    }


    public void DrawBlazeSkel(BlazePoseSkeletonBuilder skel_bp, float boneSize, Color boneColor)
    {
        // 1. boneMap이 없거나 비어있으면 바로 리턴
        if (skel_bp == null || skel_bp.boneMap == null || skel_bp.boneMap.Count == 0)
        {
            Debug.LogWarning("[DrawBlazeSkel] boneMap is not initialized — skipping draw.");
            return;
        }

        // 2. blazePoseBones도 체크
        if (skel_bp.blazePoseBones == null || skel_bp.blazePoseBones.GetLength(0) == 0)
        {
            Debug.LogWarning("[DrawBlazeSkel] blazePoseBones is not defined — skipping draw.");
            return;
        }

        UltiDraw.Begin();

        for (int i = 0; i < skel_bp.blazePoseBones.GetLength(0); i++)
        {
            int parent = skel_bp.blazePoseBones[i, 0];
            int child = skel_bp.blazePoseBones[i, 1];

            int map_parent = skel_bp.boneMap[parent];
            int map_child = skel_bp.boneMap[child];

            if (parent < 0 || parent >= Character.Bones.Length) continue;
            if (child < 0 || child >= Character.Bones.Length) continue;
            if (Character.Bones[map_parent] == null || Character.Bones[map_child] == null) continue;

            Vector3 parentPos = Character.Bones[map_parent].Transform.position;
            Vector3 childPos = Character.Bones[map_child].Transform.position;

            float length = Vector3.Distance(parentPos, childPos);

            //UltiDraw.DrawLine(parentPos, childPos,boneSize, boneColor);

            UltiDraw.DrawBone(
                parentPos,
                Quaternion.FromToRotation(Vector3.forward, (childPos - parentPos).normalized),
                12.5f * boneSize * length,
                length,
                Color.grey
            ); // boneColor.Transparent(1f)
        }

        UltiDraw.End();
    }

    // Capsule visualization
    public void BuildCapsules(BlazePoseSkeletonBuilder skel_bp)
    {
        // 이전 캡슐 제거
        foreach (var cap in capsules)
            DestroyImmediate(cap);
        capsules.Clear();

        if (capsulePrefab == null)
        {
            capsulePrefab = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            capsulePrefab.name = "CapsulePrefab";
            capsulePrefab.SetActive(true); // 템플릿용
        }

        GameObject capsuleRoot = new GameObject("Capsules");
        // 캡슐 생성
        for (int i = 0; i < skel_bp.blazePoseBones.GetLength(0); i++)
        {
            GameObject capsule = Instantiate(capsulePrefab, capsuleRoot.transform);
            capsule.name = $"Capsule_{i}";
            capsule.transform.localScale = new Vector3(capsuleRadius, 0.05f, capsuleRadius);
            capsules.Add(capsule);
        }
    }

    public void EnsureCapsulesExist(BlazePoseSkeletonBuilder skel_bp)
    {
        if (capsules == null)
            capsules = new List<GameObject>();

        // 리스트 길이, null 요소까지 모두 체크해서 이상하면 재빌드
        bool needRebuild = false;

        int expectedCount = skel_bp.blazePoseBones.GetLength(0);

        if (capsules.Count != expectedCount)
        {
            needRebuild = true;
        }
        else
        {
            for (int i = 0; i < capsules.Count; i++)
            {
                if (capsules[i] == null)
                {
                    needRebuild = true;
                    break;
                }
            }
        }

        if (needRebuild)
        {
            Debug.Log("Capsules are missing or invalid — rebuilding.");
            BuildCapsules(skel_build_bp);
        }
        else
        {
            Debug.Log("Using existing capsules from Inspector.");
        }
    }


    public void UpdateCapsules(BlazePoseSkeletonBuilder skel_bp, Actor actor)
    {
        // 안전장치
        if (skel_bp == null || skel_bp.boneMap == null) return;
        if (capsules == null || capsules.Count == 0) return;

        for (int i = 0; i < skel_bp.blazePoseBones.GetLength(0); i++)
        {
            int parent = skel_bp.blazePoseBones[i, 0];
            int child = skel_bp.blazePoseBones[i, 1];

            // boneMap에 인덱스가 없으면 그냥 스킵
            if (!skel_bp.boneMap.ContainsKey(parent) ||
                !skel_bp.boneMap.ContainsKey(child))
            {
                continue;
            }

            int map_parent = skel_bp.boneMap[parent];
            int map_child = skel_bp.boneMap[child];

            if (parent < 0 || parent >= actor.Bones.Length) continue;
            if (child < 0 || child >= actor.Bones.Length) continue;
            if (actor.Bones[map_parent] == null || actor.Bones[map_child] == null) continue;

            // 캡슐 null 체크 방어코드
            if (i >= capsules.Count || capsules[i] == null) continue;

            Vector3 parentPos = actor.Bones[map_parent].Transform.position;
            Vector3 childPos = actor.Bones[map_child].Transform.position;

            bool isHand = false;
            UpdateCapsuleTransform(capsules[i], parentPos, childPos, isHand);
        }
    }


    // ============================
    // ③ 캡슐 위치/회전 업데이트
    // ============================
    private void UpdateCapsuleTransform(GameObject capsule, Vector3 start, Vector3 end, bool isHand)
    {
        Vector3 offset = end - start;
        Vector3 position = start + offset / 2.0f;
        capsule.transform.position = position;
        capsule.transform.rotation = Quaternion.FromToRotation(Vector3.up, offset);

        float length = offset.magnitude;
        capsule.transform.localScale = new Vector3(capsuleRadius, length / 2.0f + 0.03f, capsuleRadius);

        if (isHand && capsule.transform.childCount > 0)
        {
            Transform hand = capsule.transform.GetChild(0);
            if (hand != null)
            {
                hand.localScale = new Vector3(capsuleRadius, 1.0f, capsuleRadius);
                hand.localRotation = Quaternion.FromToRotation(Vector3.up, offset);
                hand.position = end;
            }
        }
    }

    /// <summary>
    /// 캐릭터 T-pose 상태에서
    /// - 각 본의 기본 회전
    /// - 각 본이 바라보는 기본 방향(부모→자식)
    /// 을 한 번만 저장
    /// </summary>
    public void CaptureRestPose(BlazePoseSkeletonBuilder skel_bp)
    {
        boneRestRotations.Clear();
        boneRestDir.Clear();
        restPoseCaptured = false;

        if (Character == null || Character.Bones == null)
        {
            Debug.LogWarning("[BlazeDataExtraction] Character is null, cannot capture rest pose.");
            return;
        }

        if (skel_bp == null || skel_bp.boneMap == null || skel_bp.boneMap.Count == 0)
        {
            Debug.LogWarning("[BlazeDataExtraction] skel_bp / boneMap not ready.");
            return;
        }

        // 1) 각 본의 월드 기준 기본 회전 저장
        foreach (var kv in skel_bp.boneMap)
        {
            int boneIndex = kv.Value;
            if (boneIndex < 0 || boneIndex >= Character.Bones.Length) continue;

            Transform t = Character.Bones[boneIndex].Transform;
            boneRestRotations[boneIndex] = t.rotation;
        }

        // 2) 각 본이 바라보는 방향 저장
        foreach (var kv in skel_bp.boneMap)
        {
            int parentBlaze = kv.Key;
            int parentBone = kv.Value;

            int childBlaze;
            if (!directionChildMap.TryGetValue(parentBlaze, out childBlaze))
                continue; // Blaze joint는 방향을 정의X

            if (!skel_bp.boneMap.ContainsKey(childBlaze))
                continue; // 자식 Blaze가 매핑돼 있지 않으면 스킵

            int childBone = skel_bp.boneMap[childBlaze];

            Transform tParent = Character.Bones[parentBone].Transform;
            Transform tChild = Character.Bones[childBone].Transform;

            Vector3 dir = tChild.position - tParent.position;
            if (dir.sqrMagnitude < 1e-6f) continue;
            dir.Normalize();

            boneRestDir[parentBone] = dir;
        }


        restPoseCaptured = true;
        Debug.Log("[BlazeDataExtraction] Rest pose captured.");
    }

    // =====================================================================
    //  Dance visualization (added)
    // =====================================================================

    /// <summary>Current position in the clip, in video frames (fractional in Improved mode).</summary>
    public float CurrentFrame
    {
        get { return retargetMode == RetargetMode.Improved ? playTime * dataFps : Frame; }
    }

    void EnsureData()
    {
        if (_BlazeMotionData == null) _BlazeMotionData = ScriptableObject.CreateInstance<BlazePoseDataFile>();
        if (skel_build_bp == null) skel_build_bp = ScriptableObject.CreateInstance<BlazePoseSkeletonBuilder>();
        _BlazeMotionData.smoothOnImport = originalImportSmoothing;
    }

    /// <summary>Absolute path of defaultCsvPath.</summary>
    public string ResolveDefaultCsvPath()
    {
        if (string.IsNullOrEmpty(defaultCsvPath)) return "";
        if (Path.IsPathRooted(defaultCsvPath)) return defaultCsvPath;
        return Path.GetFullPath(Path.Combine(Directory.GetParent(Application.dataPath).FullName, defaultCsvPath));
    }

    // Without a folder picked in the CSV Loader, fall back to the folder of defaultCsvPath.
    void EnsureCsvSelected()
    {
        EnsureData();
        if (_BlazeMotionData.FileCount > 0) return;
        string path = ResolveDefaultCsvPath();
        if (!string.IsNullOrEmpty(path) && !File.Exists(path))
        {
            // The Python steps (p1 -> p1_2) may have processed another video: play the newest *_target.csv in that folder.
            string folder = Path.GetDirectoryName(path);
            if (Directory.Exists(folder))
            {
                string newest = null;
                DateTime newestTime = DateTime.MinValue;
                foreach (string candidate in Directory.GetFiles(folder, "*_target.csv"))
                {
                    DateTime time = File.GetLastWriteTimeUtc(candidate);
                    if (time > newestTime) { newestTime = time; newest = candidate; }
                }
                if (newest != null)
                {
                    Debug.Log("[BlazeDataExtraction] " + Path.GetFileName(path) + " not found, playing " + Path.GetFileName(newest) + " from the same folder.");
                    path = newest;
                }
            }
        }
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Debug.LogWarning("[BlazeDataExtraction] Default CSV not found: " + path
                + ". Run p1_create_raw_keypoints.py and then p1_2_post_processing.py in AI_ML_Python_Final/final_project/scripts first, or pick a folder with 'CSV Loader'.");
            return;
        }
        _BlazeMotionData.SetCSVDirectory(Path.GetDirectoryName(path), Path.GetFileName(path));
    }

    /// <summary>Selects another CSV of the loaded folder by file name and restarts.</summary>
    public bool SelectCsv(string fileName)
    {
        EnsureCsvSelected();
        for (int i = 0; i < _BlazeMotionData.FileCount; i++)
        {
            if (string.Equals(Path.GetFileName(_BlazeMotionData.GetFilePath(i)), fileName, StringComparison.OrdinalIgnoreCase))
            {
                _BlazeMotionData.selectedData = i;
                return true;
            }
        }
        return false;
    }

    /// <summary>Loads the selected CSV and starts playing it from StartFrame (the "reset &amp; play animation" button).</summary>
    public void StartPlayback()
    {
        EnsureData();
        if (Character == null)
        {
            Debug.LogWarning("[BlazeDataExtraction] Assign a Source Actor first.");
            return;
        }

        Animator anim = Character.GetComponentInChildren<Animator>();
        bool humanoid = anim != null && anim.isHuman;

        // Both retargeting paths measure the character while it stands in its T-pose.
        if (humanoid)
        {
            if (!solver.IsCalibrated || solver.Root != anim.transform) solver.Calibrate(anim);
            else
            {
                solver.RestoreRestPose();
                restPoseCaptured = false;
            }
        }

        if (retargetMode == RetargetMode.Improved && !(humanoid && solver.IsCalibrated))
        {
            Debug.LogWarning("[BlazeDataExtraction] Improved retargeting needs a Humanoid character. Falling back to Original.");
            retargetMode = RetargetMode.Original;
        }

        if (retargetMode == RetargetMode.Original)
        {
            SetFigureActive(false);
            if (humanoid)
            {
                // 휴머노이드 캐릭터라면 자동 Humanoid 매핑 사용
                skel_build_bp.BuildHumanoidMapping(Character, anim);
            }
            else
            {
                // 아니면 기존 매핑 사용
                skel_build_bp.BuildMapping(Character);
            }
            Frame = StartFrame;
            b_play = true;
            return;
        }

        EnsureCsvSelected();
        _BlazeMotionData.ImportCSVData(_BlazeMotionData.selectedData, 1.0f);
        if (_BlazeMotionData.FrameCount < 2)
        {
            Debug.LogError("[BlazeDataExtraction] No motion data loaded.");
            b_play = false;
            return;
        }

        if (!Rebake())
        {
            b_play = false;
            return;
        }
        playTime = Mathf.Clamp(StartFrame, 0, solver.FrameCount - 1) / dataFps;
        Frame = StartFrame;
        b_play = true;
        ApplyCurrentPose();
    }

    /// <summary>Re-solves the loaded clip with the current smoothing / retargeting settings.</summary>
    public bool Rebake()
    {
        rebakeRequested = false;
        if (_BlazeMotionData == null || _BlazeMotionData.FrameCount < 2 || !solver.IsCalibrated) return false;

        int frameCount = _BlazeMotionData.FrameCount;
        var stage = new Vector3[frameCount][];
        for (int f = 0; f < frameCount; f++)
        {
            stage[f] = new Vector3[BlazePoseHumanoidSolver.LandmarkCount];
            for (int j = 0; j < BlazePoseHumanoidSolver.LandmarkCount; j++) stage[f][j] = ConvertBlazeToUnity(_BlazeMotionData.rawPositions[f][j]);
        }

        floorLocalY = DetectFloorLocalY(solver.Root);
        if (!solver.Bake(stage, _BlazeMotionData.visibility, dataFps, smoothing, retargeting, floorLocalY))
        {
            Debug.LogError("[BlazeDataExtraction] Retargeting failed.");
            return false;
        }
        TotalFrames = solver.FrameCount;

        // Size of the landmark figure: as tall as the character from the floor to the shoulders.
        float sourceLeg = 0.5f * (solver.MedianSourceLength(23, 25) + solver.MedianSourceLength(25, 27)
            + solver.MedianSourceLength(24, 26) + solver.MedianSourceLength(26, 28));
        float sourceTorso = 0f;
        {
            var lengths = new float[frameCount];
            for (int f = 0; f < frameCount; f++)
                lengths[f] = (0.5f * (solver.GetLandmark(f, 11, true) + solver.GetLandmark(f, 12, true))).magnitude;
            Array.Sort(lengths);
            sourceTorso = lengths[frameCount / 2];
        }
        float matched = solver.Root.lossyScale.y * (solver.CharacterLegLength + solver.CharacterTorsoLength) / Mathf.Max(0.01f, sourceLeg + sourceTorso);
        figureScale = autoFigureScale ? matched : human_size_scale;

        BlazePoseHumanoidSolver.Report r = solver.LastReport;
        Debug.Log(string.Format(CultureInfo.InvariantCulture,
            "[BlazeDataExtraction] Baked {0} frames of '{1}': segment direction error {2:F2} deg (mean), joint error {3:F2} cm, "
            + "glitch frames {4}, spikes {5}, deepest sole {6:F2} cm below the floor.",
            r.frames, Path.GetFileName(_BlazeMotionData.loadedFilePath), r.meanDirectionErrorDeg, r.meanJointErrorCm,
            r.filter.glitchFrames, r.filter.spikeSamples, r.maxFootPenetrationCm));
        return true;
    }

    /// <summary>Asks for a re-solve on the next frame (used by the Inspector when a setting changes during Play).</summary>
    public void RequestRebake()
    {
        rebakeRequested = true;
    }

    /// <summary>Jumps to a frame of the clip (Improved mode) and poses the character there.</summary>
    public void SetPlayhead(float frame, bool pause)
    {
        if (!solver.IsBaked) return;
        playTime = Mathf.Clamp(frame, 0f, solver.FrameCount - 1) / dataFps;
        if (pause) b_play = false;
        ApplyCurrentPose();
    }

    /// <summary>
    /// Switches to the Original retargeting, loads the CSV and stops on the T-pose, so that single frames
    /// can be posed with PoseOriginalFrame (used to compare both methods frame by frame).
    /// </summary>
    public bool PrepareOriginalForScrubbing()
    {
        retargetMode = RetargetMode.Original;
        StartPlayback();
        b_play = false;
        EnsureCsvSelected();
        _BlazeMotionData.ImportCSVData(_BlazeMotionData.selectedData, 1.0f);
        return _BlazeMotionData.frameDict != null && _BlazeMotionData.frameDict.Count > 0;
    }

    /// <summary>Poses the character with the Original retargeting at one frame of the loaded CSV.</summary>
    public bool PoseOriginalFrame(int frame)
    {
        if (_BlazeMotionData == null || _BlazeMotionData.frameDict == null || !_BlazeMotionData.frameDict.ContainsKey(frame)) return false;
        UpdateBlazePose(skel_build_bp, _BlazeMotionData.frameDict[frame].ToArray());
        Frame = frame;
        return true;
    }

    void ApplyCurrentPose()
    {
        if (retargetMode != RetargetMode.Improved || !solver.IsBaked) return;
        float frame = playTime * dataFps;
        Frame = Mathf.RoundToInt(frame);
        solver.Apply(frame);
        ApplyFingerCues(playTime);
        UpdateLandmarkFigure(frame);
    }

    // Fingers: the strongest cue at this moment shapes each hand; with no cue the fingers return to their rest pose.
    void ApplyFingerCues(float seconds)
    {
        for (int side = 0; side < 2; side++)
        {
            if (!solver.HasFingers(side)) continue;
            float weight = 0f;
            BlazePoseHumanoidSolver.HandShape shape = BlazePoseHumanoidSolver.HandShape.GunTwoFingers;
            if (fingerCues != null)
            {
                foreach (FingerCue cue in fingerCues)
                {
                    if (cue == null || cue.endSeconds <= cue.startSeconds) continue;
                    if ((cue.hands == CueHands.Left && side != 0) || (cue.hands == CueHands.Right && side != 1)) continue;
                    float blend = Mathf.Max(0.001f, cue.blendSeconds);
                    float w = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(cue.startSeconds - blend, cue.startSeconds, seconds))
                        * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(cue.endSeconds, cue.endSeconds + blend, seconds)));
                    if (w > weight)
                    {
                        weight = w;
                        shape = cue.shape;
                    }
                }
            }
            // An arm that is folded out of sight closes its hand, so that no fingers stick out from behind the body.
            float hidden = solver.GetArmHidden(seconds * dataFps, side);
            if (hidden > weight)
            {
                weight = hidden;
                shape = BlazePoseHumanoidSolver.HandShape.Fist;
            }
            solver.PoseFingers(side, shape, weight);
        }
    }

    void LateUpdate()
    {
        if (retargetMode != RetargetMode.Improved || !solver.IsBaked) return;
        if (rebakeRequested) Rebake();

        if (b_play)
        {
            playTime += Time.deltaTime * playbackSpeed;
            float start = Mathf.Clamp(StartFrame, 0, solver.FrameCount - 2) / dataFps;
            float end = (solver.FrameCount - 1) / dataFps;
            if (playTime >= end)
            {
                if (loop) playTime = start + Mathf.Repeat(playTime - end, Mathf.Max(0.001f, end - start));
                else
                {
                    playTime = end;
                    b_play = false;
                }
            }
        }
        ApplyCurrentPose();
    }

    // Height of the floor under the character, in the character root's own space.
    float DetectFloorLocalY(Transform root)
    {
        if (!detectFloor || root == null) return 0f;
        float reach = Mathf.Max(0.5f, solver.RestHipsHeight) * root.lossyScale.y;
        Vector3 origin = root.position + root.up * reach;
        RaycastHit[] hits = Physics.RaycastAll(origin, -root.up, reach * 3f, ~0, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        Vector3 point = root.position;
        foreach (RaycastHit hit in hits)
        {
            Transform t = hit.collider.transform;
            if (t.IsChildOf(root)) continue;
            if (IsFigureObject(t)) continue;
            if (hit.distance < best)
            {
                best = hit.distance;
                point = hit.point;
            }
        }
        return best < float.MaxValue ? root.InverseTransformPoint(point).y : 0f;
    }

    bool IsFigureObject(Transform t)
    {
        if (jointRoot != null && t.IsChildOf(jointRoot)) return true;
        if (capsuleRootTransform != null && t.IsChildOf(capsuleRootTransform)) return true;
        if (capsulePrefab != null && t == capsulePrefab.transform) return true;
        if (t.name.StartsWith("Capsule_") || t.name.StartsWith("joint_")) return true;
        return false;
    }

    // Collects the joint cubes (joint_root) and the capsules that already exist in the scene.
    void EnsureFigureObjects()
    {
        if (jointRoot == null)
        {
            GameObject found = GameObject.Find("joint_root");
            if (found != null) jointRoot = found.transform;
        }

        bool valid = capsules != null && capsules.Count == skel_build_bp.blazePoseBones.GetLength(0);
        if (valid)
        {
            foreach (GameObject capsule in capsules) if (capsule == null) { valid = false; break; }
        }
        if (!valid)
        {
            if (capsules == null) capsules = new List<GameObject>();
            capsules.Clear();
            GameObject capsuleRoot = GameObject.Find("Capsules");
            if (capsuleRoot != null)
            {
                int expected = skel_build_bp.blazePoseBones.GetLength(0);
                for (int i = 0; i < expected; i++)
                {
                    Transform child = capsuleRoot.transform.Find("Capsule_" + i);
                    if (child == null) break;
                    capsules.Add(child.gameObject);
                }
                if (capsules.Count != expected) capsules.Clear();
            }
            if (capsules.Count == 0)
            {
                if (capsulePrefab != null && !capsulePrefab.activeSelf) capsulePrefab = null;   // an inactive template would give invisible copies
                BuildCapsules(skel_build_bp);
            }
        }
        if (capsules.Count > 0 && capsules[0] != null) capsuleRootTransform = capsules[0].transform.parent;
    }

    void SetFigureActive(bool active)
    {
        if (jointRoot == null)
        {
            GameObject found = GameObject.Find("joint_root");
            if (found != null) jointRoot = found.transform;
        }
        if (jointRoot != null && jointRoot.gameObject.activeSelf != active) jointRoot.gameObject.SetActive(active);
        if (capsuleRootTransform == null)
        {
            GameObject capsuleRoot = GameObject.Find("Capsules");
            if (capsuleRoot != null) capsuleRootTransform = capsuleRoot.transform;
        }
        if (capsuleRootTransform != null && capsuleRootTransform.gameObject.activeSelf != active) capsuleRootTransform.gameObject.SetActive(active);
    }

    // Shows the BlazePose landmarks themselves with the joint cubes and capsules of the scene:
    // beside the character (same size, same floor) or right on top of it.
    void UpdateLandmarkFigure(float frame)
    {
        if (landmarkFigure == LandmarkFigure.Hidden || !solver.IsBaked)
        {
            SetFigureActive(false);
            return;
        }
        EnsureData();
        SetFigureActive(true);
        EnsureFigureObjects();

        Transform root = solver.Root;
        float scale = autoFigureScale ? figureScale : human_size_scale;
        Vector3 hipsWorld;
        if (landmarkFigure == LandmarkFigure.Overlay)
        {
            Animator anim = Character.GetComponentInChildren<Animator>();
            hipsWorld = 0.5f * (anim.GetBoneTransform(HumanBodyBones.LeftUpperLeg).position + anim.GetBoneTransform(HumanBodyBones.RightUpperLeg).position);
        }
        else
        {
            Vector3 travel = solver.GetRootTravel(frame);
            Vector3 floorPoint = root.TransformPoint(new Vector3(travel.x, floorLocalY, travel.z));
            hipsWorld = floorPoint - root.right * figureSideOffset + root.up * (solver.GetSourceHipHeight(frame) * scale);
        }

        for (int i = 0; i < figurePoints.Length; i++)
            figurePoints[i] = hipsWorld + root.rotation * (solver.GetLandmark(frame, i, figureUsesCleanedData) * scale);

        if (jointRoot != null)
        {
            float size = capsuleRadius * 1.25f;
            for (int i = 0; i < figurePoints.Length; i++)
            {
                Transform joint = jointRoot.Find("joint_" + i);
                if (joint == null) continue;
                joint.position = figurePoints[i];
                joint.localScale = new Vector3(size, size, size);
            }
        }
        int boneCount = skel_build_bp.blazePoseBones.GetLength(0);
        for (int i = 0; i < boneCount && i < capsules.Count; i++)
        {
            if (capsules[i] == null) continue;
            if (!capsules[i].activeSelf) capsules[i].SetActive(true);
            UpdateCapsuleTransform(capsules[i], figurePoints[skel_build_bp.blazePoseBones[i, 0]], figurePoints[skel_build_bp.blazePoseBones[i, 1]], false);
        }
    }

    // Magenta: where the dancer's joints lie when the dancer's segment directions are laid out with the
    // character's own bone lengths. The character's joints should sit on these points.
    void DrawTargetMarkers()
    {
        if (!showTargetMarkers || retargetMode != RetargetMode.Improved || !solver.IsBaked || solver.Root == null) return;
        Transform root = solver.Root;
        float frame = playTime * dataFps;
        float unit = root.lossyScale.y;
        Color line = new Color(1f, 0.1f, 0.9f, 0.9f);
        Color dot = new Color(1f, 0.95f, 0.2f, 1f);

        UltiDraw.Begin();
        for (int i = 0; i < BlazePoseHumanoidSolver.TargetLinks.GetLength(0); i++)
        {
            Vector3 a = root.TransformPoint(solver.GetTargetJoint(frame, BlazePoseHumanoidSolver.TargetLinks[i, 0]));
            Vector3 b = root.TransformPoint(solver.GetTargetJoint(frame, BlazePoseHumanoidSolver.TargetLinks[i, 1]));
            UltiDraw.DrawLine(a, b, 0.012f * unit, line);
        }
        for (int i = 0; i < BlazePoseHumanoidSolver.TargetNames.Length; i++)
        {
            UltiDraw.DrawSphere(root.TransformPoint(solver.GetTargetJoint(frame, i)), Quaternion.identity, 0.035f * unit, dot);
        }
        UltiDraw.End();
    }

    void DrawInfo()
    {
        if (!showInfo) return;
        if (infoStyle == null)
        {
            infoStyle = new GUIStyle(GUI.skin.label);
            infoStyle.fontSize = 14;
            infoStyle.normal.textColor = Color.white;
            infoStyle.richText = true;
        }

        var sb = new StringBuilder();
        string file = (_BlazeMotionData != null && !string.IsNullOrEmpty(_BlazeMotionData.loadedFilePath)) ? Path.GetFileName(_BlazeMotionData.loadedFilePath) : "-";
        if (retargetMode == RetargetMode.Improved && solver.IsBaked)
        {
            BlazePoseHumanoidSolver.Report r = solver.LastReport;
            float frame = playTime * dataFps;
            sb.AppendFormat(CultureInfo.InvariantCulture, "<b>Improved</b>  {0}\nframe {1:F0} / {2}   {3:F2} s   x{4:F2}{5}\n",
                file, frame, solver.FrameCount - 1, playTime, playbackSpeed, b_play ? "" : "   (paused)");
            sb.AppendFormat(CultureInfo.InvariantCulture, "segment direction error {0:F2} deg   joint error {1:F2} cm\n", r.meanDirectionErrorDeg, r.meanJointErrorCm);
            sb.AppendFormat(CultureInfo.InvariantCulture, "landmark clean-up moved points {0:F1} cm on average", r.filter.meanShiftCm);
        }
        else
        {
            int total = (_BlazeMotionData != null && _BlazeMotionData.frameDict != null) ? _BlazeMotionData.frameDict.Count : 0;
            sb.AppendFormat(CultureInfo.InvariantCulture, "<b>Original</b>  {0}\nframe {1} / {2}{3}", file, Frame, Mathf.Max(0, total - 1), b_play ? "" : "   (stopped)");
        }

        string text = sb.ToString();
        Vector2 size = infoStyle.CalcSize(new GUIContent(text));
        Rect box = new Rect(infoTopRight ? Screen.width - size.x - 32f : 12f, 12f, size.x + 20f, size.y + 14f);
        Color previous = GUI.color;
        GUI.color = new Color(0f, 0f, 0f, 0.55f);
        GUI.DrawTexture(box, Texture2D.whiteTexture);
        GUI.color = previous;
        GUI.Label(new Rect(box.x + 10f, box.y + 7f, size.x, size.y), text, infoStyle);
    }


    protected override void Feed()
    {
        if (!autoStarted)
        {
            autoStarted = true;
            if (playOnStart && !b_play) StartPlayback();
        }

        // Improved mode follows real time in LateUpdate (interpolated between video frames).
        if (retargetMode == RetargetMode.Improved) return;

        // Side by side with an Improved driver: pose the frame it is showing (the pose itself is still the Original retargeting).
        if (b_play && syncWith != null && syncWith != this && syncWith.retargetMode == RetargetMode.Improved && syncWith.solver.IsBaked)
        {
            if (_BlazeMotionData.frameDict == null || _BlazeMotionData.frameDict.Count == 0)
            {
                EnsureCsvSelected();
                _BlazeMotionData.ImportCSVData(_BlazeMotionData.selectedData, 1.0f);
                EnsureCapsulesExist(skel_build_bp);
                if (_BlazeMotionData.frameDict == null || _BlazeMotionData.frameDict.Count == 0) return;
            }
            int shown = Mathf.Clamp(Mathf.RoundToInt(syncWith.CurrentFrame), 0, _BlazeMotionData.frameDict.Count - 1);
            if (_BlazeMotionData.frameDict.ContainsKey(shown))
            {
                UpdateBlazePose(skel_build_bp, _BlazeMotionData.frameDict[shown].ToArray());
                Frame = shown;
            }
            return;
        }

        // Vector3 vector = _BlazeMotionData.frameDict[0][0];
        // Debug.Log("see " + vector);
        if (b_play)
        {

            // import single data from csvList;
            if (Frame == StartFrame)
            {
                EnsureCsvSelected();
                _BlazeMotionData.ImportCSVData(_BlazeMotionData.selectedData, 1.0f);
                EnsureCapsulesExist(skel_build_bp);
            }

            // initialize the data
            if (_BlazeMotionData.frameDict == null || Frame >= _BlazeMotionData.frameDict.Count)
            {
                if (loop && _BlazeMotionData.frameDict != null && _BlazeMotionData.frameDict.Count > StartFrame + 2)
                {
                    Frame = StartFrame + 1;
                }
                else
                {
                    b_play = false;
                }
                return;
            }
            else
            {
                Vector3[] currentPose = _BlazeMotionData.frameDict[Frame].ToArray();

                //Debug.Log($" Frame : {Frame} , currentPose {currentPose[0]} / {currentPose.Length}");
                UpdateBlazePose(skel_build_bp, currentPose);

                Frame++;
            }
        }

    }
    protected override void Read()
    {
    }
    protected override void Postprocess()
    { }
    protected override void OnGUIDerived()
    {
        DrawInfo();
    }
    protected override void OnRenderObjectDerived()
    {
        //DrawBlazeSkel(skel_build_bp, bone_size, Color.cyan);
        DrawTargetMarkers();
    }


    [CustomEditor(typeof(BlazeDataExtraction), true)]
    public class BlazeDataExtraction_Editor : Editor
    {
        public BlazeDataExtraction Target;
        private bool showSmoothing = true;
        private bool showRetargeting = false;
        private bool showReport = true;

        public void Awake()
        {
            Target = (BlazeDataExtraction)target;
            //Target.is_random = true;
            if (Target.skel_build_bp == null)
                Target.skel_build_bp = ScriptableObject.CreateInstance<BlazePoseSkeletonBuilder>();
        }
        public override void OnInspectorGUI()
        {
            Inspector();
        }
        private void Inspector()
        {
            if (Target == null) Target = (BlazeDataExtraction)target;
            Utility.ResetGUIColor();
            Utility.SetGUIColor(UltiDraw.LightGrey);

            EditorGUI.BeginChangeCheck();

            // Assigning Target Avatar
            EditorGUILayout.BeginVertical();
            Target.Character = (Actor)EditorGUILayout.ObjectField("Source Actor", Target.Character, typeof(Actor), true);
            EditorGUILayout.EndVertical();

            if (Target._BlazeMotionData != null)
            {
                //BlazeData
                Target._BlazeMotionData.MotionCSVFile_Inspector(Target.Character);
            }

            Target.human_size_scale = EditorGUILayout.FloatField("human_scale", Target.human_size_scale);

            if (EditorGUI.EndChangeCheck() && !Application.isPlaying) EditorUtility.SetDirty(Target);

            EditorGUILayout.Space(10);
            DanceInspector();
            EditorGUILayout.Space(10);

            // play button
            if (Utility.GUIButton("reset & play animation", Color.white, Color.red))
            {
                if (Application.isPlaying) Target.StartPlayback();
                else Debug.Log("[BlazeDataExtraction] Enter Play mode first.");
            }

            if (Application.isPlaying)
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button(Target.b_play ? "Pause" : "Resume")) Target.b_play = !Target.b_play;
                if (GUILayout.Button("Re-solve")) Target.RequestRebake();
                EditorGUILayout.EndHorizontal();

                if (Target.retargetMode == RetargetMode.Improved && Target.solver.IsBaked)
                {
                    float frame = Target.CurrentFrame;
                    float picked = EditorGUILayout.Slider("Frame", frame, 0f, Target.solver.FrameCount - 1);
                    if (Mathf.Abs(picked - frame) > 0.001f) Target.SetPlayhead(picked, true);
                    ReportInspector();
                }
                Repaint();
            }
        }

        private void DanceInspector()
        {
            Utility.ResetGUIColor();
            serializedObject.Update();
            EditorGUILayout.LabelField("Dance visualization", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("retargetMode"));
            bool modeChanged = EditorGUI.EndChangeCheck();

            EditorGUILayout.PropertyField(serializedObject.FindProperty("defaultCsvPath"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("playOnStart"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("loop"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("playbackSpeed"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("StartFrame"));

            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("dataFps"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("detectFloor"));
            showSmoothing = EditorGUILayout.Foldout(showSmoothing, "Smoothing (landmark clean-up)", true);
            if (showSmoothing) DrawChildren(serializedObject.FindProperty("smoothing"));
            showRetargeting = EditorGUILayout.Foldout(showRetargeting, "Retargeting (joint matching)", true);
            if (showRetargeting) DrawChildren(serializedObject.FindProperty("retargeting"));
            bool solveChanged = EditorGUI.EndChangeCheck();

            // Finger poses are applied live every frame, so editing them needs no re-solve.
            EditorGUILayout.PropertyField(serializedObject.FindProperty("fingerCues"), new GUIContent("Finger Cues (hand shapes by time)"), true);

            EditorGUILayout.LabelField("Display", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("landmarkFigure"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("figureUsesCleanedData"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("autoFigureScale"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("figureSideOffset"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("showTargetMarkers"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("showInfo"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("infoTopRight"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("syncWith"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("originalImportSmoothing"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("Framerate"), new GUIContent("Render Frame Rate"));
            bool displayChanged = EditorGUI.EndChangeCheck();

            serializedObject.ApplyModifiedProperties();
            if (Application.isPlaying)
            {
                if (modeChanged) Target.StartPlayback();
                else if (solveChanged || displayChanged) Target.RequestRebake();
            }
        }

        private static void DrawChildren(SerializedProperty parent)
        {
            if (parent == null) return;
            EditorGUI.indentLevel++;
            SerializedProperty end = parent.GetEndProperty();
            SerializedProperty child = parent.Copy();
            bool enter = true;
            while (child.NextVisible(enter) && !SerializedProperty.EqualContents(child, end))
            {
                EditorGUILayout.PropertyField(child, true);
                enter = false;
            }
            EditorGUI.indentLevel--;
        }

        private void ReportInspector()
        {
            BlazePoseHumanoidSolver.Report r = Target.solver.LastReport;
            if (r == null) return;
            showReport = EditorGUILayout.Foldout(showReport, "Matching report", true);
            if (!showReport) return;
            CultureInfo c = CultureInfo.InvariantCulture;
            EditorGUILayout.HelpBox(string.Format(c,
                "Segment direction, character vs dancer: {0:F2} deg mean ({1:F2} deg against the unsmoothed CSV)\n"
                + "Joint position, character vs dancer laid out with the character's bone lengths: {2:F2} cm mean\n"
                + "Clean-up: {3} glitch frames bridged, {4} spikes removed, points moved {5:F1} cm on average\n"
                + "Floor: deepest sole {6:F2} cm below, hips travel {7:F0} cm sideways\n"
                + "Found in the clip: camera tilt {9:F1} deg (removed), head pitch offset {8:F1} deg",
                r.meanDirectionErrorDeg, r.meanRawDirectionErrorDeg, r.meanJointErrorCm, r.filter.glitchFrames, r.filter.spikeSamples,
                r.filter.meanShiftCm, r.maxFootPenetrationCm, r.rootTravelCm, r.headPitchBiasDeg, r.cameraTiltDeg), MessageType.None);
            for (int i = 0; i < r.segmentNames.Length; i++)
            {
                EditorGUILayout.LabelField(r.segmentNames[i], string.Format(c, "{0:F2} deg mean   {1:F2} deg p95", r.segmentMeanDeg[i], r.segmentP95Deg[i]), EditorStyles.miniLabel);
            }
            for (int i = 0; i < r.jointNames.Length; i++)
            {
                EditorGUILayout.LabelField(r.jointNames[i], string.Format(c, "{0:F2} cm mean   {1:F2} cm p95", r.jointMeanCm[i], r.jointP95Cm[i]), EditorStyles.miniLabel);
            }
        }

    }
}
