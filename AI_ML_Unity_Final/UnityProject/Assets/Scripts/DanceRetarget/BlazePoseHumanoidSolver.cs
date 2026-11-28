using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Turns a BlazePose clip (33 landmarks per frame) into a pose track for any Unity Humanoid character.
///
/// The character's proportions are never those of the dancer, so joint positions cannot be copied.
/// What is copied is the direction of every body segment and the plane in which each elbow and knee bends:
///
///   pelvis      hip line (left hip to right hip) + torso direction
///   spine       sideways bend at the first spine joint, twist spread over the spine, so that the middle of
///               the shoulders lands exactly on the dancer's hips-to-shoulders line
///   clavicles   shoulder-line tilt (one shoulder raised) + a share of the arm raise when both arms go up
///   arms, legs  segment direction; roll about the segment from the elbow / knee bend plane
///   hands       wrist, index and pinky knuckles
///   feet        heading from heel to toe, pitch from how far the ankle stands above the toes;
///               planted feet are kept flat, toes bend when the heel lifts
///   head        ear line + nose, relative to the chest
///   root        height from the lowest sole of the character, sideways travel from the planted foot;
///               a second foot that hovers just above the floor without travelling is planted by stretching its leg
///
/// Two things are repaired before any direction is read, because a single camera cannot measure them:
///   depth    a limb pointing at the camera comes out too short and too flat; it is pushed back out along the depth
///            axis until it reaches the length it shows when it lies across the image (depth recovery)
///   gravity  BlazePose coordinates follow the camera; if the camera looks down a little the floor slopes and the
///            dancer leans. The slope is read from the two feet and removed (level floor).
///
/// Everything is solved once for the whole clip (Bake), which makes zero-phase smoothing possible,
/// and then played back with interpolation between frames (Apply).
/// </summary>
public class BlazePoseHumanoidSolver
{
    public const int LandmarkCount = 33;
    public const int Nose = 0, LEar = 7, REar = 8, LShoulder = 11, RShoulder = 12, LElbow = 13, RElbow = 14, LWrist = 15, RWrist = 16;
    public const int LPinky = 17, RPinky = 18, LIndex = 19, RIndex = 20, LHip = 23, RHip = 24, LKnee = 25, RKnee = 26;
    public const int LAnkle = 27, RAnkle = 28, LHeel = 29, RHeel = 30, LToe = 31, RToe = 32;

    [Serializable]
    public class Settings
    {
        [Tooltip("BlazePose coordinates follow the camera, not gravity. A camera that looks slightly down makes the floor slope and the dancer lean towards it. Measure that tilt from the two feet and remove it.")]
        public bool levelFloor = true;

        [Tooltip("A single camera flattens limbs that point at it. Push them back out along the depth axis until they reach their real length. 0 = use the stored depth as it is.")]
        [Range(0f, 1f)] public float depthRecovery = 0.8f;

        [Tooltip("How much of the forward / backward lean of the torso the pelvis follows. The rest is bent in the spine.")]
        [Range(0f, 1f)] public float pelvisPitchFollow = 0.8f;

        [Tooltip("Final smoothing of the bone rotations, in video frames (Gaussian sigma). 0 = off.")]
        [Range(0f, 3f)] public float rotationSmoothing = 1f;

        [Tooltip("Drive neck and head from the ear and nose landmarks.")]
        public bool solveHead = true;
        [Range(0f, 1f)] public float headWeight = 1f;

        [Tooltip("Drive the wrists from the knuckle landmarks (they are the least reliable BlazePose points).")]
        public bool solveHands = true;
        [Range(0f, 1f)] public float handWeight = 0.85f;

        [Tooltip("An arm the camera cannot see for a third of a second or longer is only guessed by BlazePose and flails. Fold it out of sight instead: behind the body as the camera sees it, with the hand closed.")]
        public bool tuckHiddenArms = true;
        [Tooltip("How far behind the spine the wrist of such an arm rests, in shoulder widths.")]
        [Range(0.2f, 1.2f)] public float tuckDepth = 0.55f;
        [Tooltip("Height of that wrist on the line from the hips (0) to the shoulders (1).")]
        [Range(-0.3f, 1f)] public float tuckWristHeight = 0.15f;
        [Tooltip("Sideways place of that wrist, in half shoulder widths: 0 = behind the spine, positive = towards the arm's own side.")]
        [Range(-1f, 1f)] public float tuckWristSide = 0f;
        [Tooltip("How far the folded elbow is pulled across behind the spine instead of sticking out on its own side (0 = straight back).")]
        [Range(-1f, 1.5f)] public float tuckElbowSide = 0.4f;

        [Tooltip("Touch-ups for single moves that the landmarks get wrong (see LimbCue).")]
        public List<LimbCue> limbCues = new List<LimbCue> { new LimbCue() };

        [Tooltip("Share of the arm raise that lifts both clavicles when both arms go up.")]
        [Range(0f, 0.6f)] public float clavicleFollow = 0.3f;

        [Tooltip("Keep feet that rest on the floor flat.")]
        public bool flattenPlantedFeet = true;

        [Tooltip("Bend the toes when the heel lifts while the ball of the foot stays down.")]
        public bool bendToes = true;

        [Tooltip("Place the hips so that the lowest sole touches the floor in every frame.")]
        public bool groundFeet = true;

        [Tooltip("When the second foot hovers just above the floor without travelling, stretch its leg until it stands as well.")]
        public bool plantFeet = true;

        [Tooltip("BlazePose world landmarks are hip-centred, so the dancer never travels. Rebuild the sideways travel by keeping the planted foot still.")]
        public bool recoverRootMotion = true;

        [Tooltip("Rebuilt travel slowly returns to the start spot; this is the time scale in seconds (0 = never). Stops drifting away.")]
        [Range(0f, 10f)] public float rootDriftSeconds = 4f;

        [Tooltip("Extra height above the detected floor, in metres of the character's own scale.")]
        public float floorOffset = 0f;
    }

    /// <summary>Hand shapes that can be put on the fingers (BlazePose does not track fingers, so these are posed, not measured).</summary>
    public enum HandShape
    {
        [Tooltip("Index and middle finger point, thumb up, ring and little finger folded.")]
        GunTwoFingers,
        [Tooltip("Only the index finger points, thumb up, the other three fingers folded.")]
        GunOneFinger,
        [Tooltip("All four fingers folded.")]
        Fist,
    }

    public enum CueLimb { LeftArm, RightArm }

    /// <summary>
    /// A touch-up for one arm over a stretch of the video. In a fast sweep BlazePose's landmarks trail behind the picture
    /// and its depth guess points the arm at the camera, so the move shrinks to a flick. The cue lets that one arm take
    /// its time over the move (slowDown) and can pull it back towards the picture plane (depthScale), so that the path of
    /// the sweep can be followed. Everything else keeps the video's timing.
    /// </summary>
    [Serializable]
    public class LimbCue
    {
        [Tooltip("Stretch of the video (seconds) the touch-up may use. Outside of it nothing changes.")]
        public float startSeconds = 7.4f;
        public float endSeconds = 8.35f;
        [Tooltip("The dancer's own left / right arm.")]
        public CueLimb limb = CueLimb.RightArm;
        [Tooltip("When the move itself happens in the video (seconds).")]
        public float moveStartSeconds = 7.67f;
        public float moveEndSeconds = 7.9f;
        [Tooltip("The arm plays the move this many times slower, centred on the same moment, so that its path can be followed. The time it borrows is taken from the still moments before and after, inside the stretch above. 1 = as in the video.")]
        [Range(1f, 4f)] public float slowDown = 2.4f;
        [Tooltip("What is kept of the arm's depth (towards / away from the camera) during the move. 1 = as measured, 0 = flat in the picture plane.")]
        [Range(0f, 1f)] public float depthScale = 0.6f;
        [Tooltip("How many video frames the arm is moved ahead along its own motion, to make up for landmarks that trail behind.")]
        [Range(0f, 3f)] public float leadFrames = 0f;
        [Tooltip("Seconds over which depthScale and leadFrames fade in before the move and out after it.")]
        public float blendSeconds = 0.12f;

        /// <summary>First and last frame of the move as it is played back (stretched by slowDown, kept inside the cue).</summary>
        public void PlayedMove(float fps, out float first, out float last)
        {
            float m0 = moveStartSeconds * fps, m1 = moveEndSeconds * fps;
            float centre = 0.5f * (m0 + m1), half = 0.5f * (m1 - m0) * Mathf.Max(1f, slowDown);
            first = Mathf.Max(startSeconds * fps + 1f, centre - half);
            last = Mathf.Min(endSeconds * fps - 1f, centre + half);
        }

        public bool Valid(float fps)
        {
            return endSeconds > startSeconds && moveEndSeconds > moveStartSeconds
                && moveStartSeconds > startSeconds + 2f / fps && moveEndSeconds < endSeconds - 2f / fps;
        }
    }

    public class Report
    {
        public int frames;
        public float fps;
        public BlazePoseMotionFilter.Report filter = new BlazePoseMotionFilter.Report();
        public float headPitchBiasDeg;
        public float cameraTiltDeg;         // tilt of the BlazePose frame against gravity that was removed (0 when levelFloor is off)

        // Angle between a character segment and the same segment of the dancer.
        public string[] segmentNames;
        public float[] segmentMeanDeg;      // against the directions the solver aimed for
        public float[] segmentP95Deg;
        public float[] segmentRawMeanDeg;   // against the landmarks exactly as stored in the CSV
        public float[] segmentDepthMeanDeg; // how far depth recovery turned the segment
        public float meanDirectionErrorDeg;
        public float meanRawDirectionErrorDeg;

        // Distance between a character joint and where the dancer's joint lies once the dancer's
        // segment directions are laid out with the character's own bone lengths.
        public string[] jointNames;
        public float[] jointMeanCm;
        public float[] jointP95Cm;
        public float meanJointErrorCm;

        public float[] limbLengthsCm;       // reference lengths used by depth recovery: upper arm, forearm, thigh, shin
        public float footFlatDropCm;        // how far the ankle stands above the toes on a flat foot (dancer's scale)
        public int hiddenArmFrames;         // arm frames posed behind the back because the camera could not see the arm
        public int plantedFootFrames;       // frames in which a hovering second foot was lowered by more than a centimetre
        public float maxPlantDropCm;
        public float maxFootPenetrationCm;
        public float meanLowestSoleCm;
        public float rootTravelCm;          // widest sideways excursion of the hips
        public float wristAccelCm;          // mean second difference per frame of the wrists (lower = smoother)
        public float ankleAccelCm;
        public float headAccelDeg;
        public float characterHeightM;

        // Largest turn any driven bone makes between two neighbouring frames (a pop would show up here).
        public string[] boneNames;
        public float[] boneMaxStepDeg;
        public int[] boneMaxStepFrame;
        public string[] boneStepAround;     // the turns of the three frames before and after that frame
        public float[] bonePopDeg;          // largest turn that stands out above both neighbouring frames (a pop), per bone
        public int[] bonePopFrame;
    }

    enum Slot
    {
        Hips, Spine, Chest, UpperChest, Neck, Head, LClavicle, RClavicle, LUpperArm, RUpperArm, LLowerArm, RLowerArm, LHand, RHand,
        LUpperLeg, RUpperLeg, LLowerLeg, RLowerLeg, LFoot, RFoot, LToes, RToes, Count
    }

    static readonly HumanBodyBones[] SlotBone =
    {
        HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest, HumanBodyBones.Neck, HumanBodyBones.Head,
        HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder, HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm,
        HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm, HumanBodyBones.LeftHand, HumanBodyBones.RightHand,
        HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg,
        HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.LeftToes, HumanBodyBones.RightToes,
    };

    // Limb segments in the order used throughout: upper arms, forearms, thighs, shins (left then right).
    static readonly int[,] SegmentLandmarks =
    {
        { LShoulder, LElbow }, { RShoulder, RElbow }, { LElbow, LWrist }, { RElbow, RWrist },
        { LHip, LKnee }, { RHip, RKnee }, { LKnee, LAnkle }, { RKnee, RAnkle },
    };
    static readonly Slot[,] SegmentSlots =
    {
        { Slot.LUpperArm, Slot.LLowerArm }, { Slot.RUpperArm, Slot.RLowerArm }, { Slot.LLowerArm, Slot.LHand }, { Slot.RLowerArm, Slot.RHand },
        { Slot.LUpperLeg, Slot.LLowerLeg }, { Slot.RUpperLeg, Slot.RLowerLeg }, { Slot.LLowerLeg, Slot.LFoot }, { Slot.RLowerLeg, Slot.RFoot },
    };
    const int SegmentCount = 8;

    class Node
    {
        public Transform transform;
        public int parent = -1;            // index into nodes, -1 for the hips
        public Quaternion restRootRot;     // rest rotation in the character root's space
        public Vector3 restRootPos;
        public Quaternion restRelRot;      // rest rotation relative to the parent node
        public Vector3 restRelPos;         // rest offset from the parent, in the parent's rest frame
        public int slot = -1;              // driven slot, -1 when the node keeps its rest rotation
    }

    // ------------------------------------------------------------------ rig (filled by Calibrate)
    Animator animator;
    Transform root;
    readonly List<Node> nodes = new List<Node>();
    readonly int[] slotNode = new int[(int)Slot.Count];
    int[] spineSlots;                       // spine bones that exist, bottom to top
    Vector3 hipCentreOffset0;               // hips joint -> middle of the two hip joints
    Vector3 spineBaseOffset0;               // hips joint -> first spine joint
    Vector3 xHip0, xShoulder0, torsoUp0, spineAxis0;
    float hipWidth, shoulderWidth, torsoLength, spineRadius, clavicleGain;
    Quaternion pelvisFrame0Inverse, blockFrame0Inverse;
    readonly Vector3[] armUp0 = new Vector3[2], armLow0 = new Vector3[2], armNormal0 = new Vector3[2], clavicle0 = new Vector3[2];
    readonly Quaternion[] armUpRestInverse = new Quaternion[2], armLowRestInverse = new Quaternion[2], handRestInverse = new Quaternion[2];
    readonly float[] upperArmLength = new float[2], foreArmLength = new float[2], armReach = new float[2];
    readonly Vector3[] legUp0 = new Vector3[2], legLow0 = new Vector3[2], legNormal0 = new Vector3[2];
    readonly Quaternion[] legUpRestInverse = new Quaternion[2], legLowRestInverse = new Quaternion[2], footRestInverse = new Quaternion[2];
    readonly float[] thighLength = new float[2], shinLength = new float[2];
    readonly Vector3[] heelOffset0 = new Vector3[2], ballOffset0 = new Vector3[2], toeDirection0 = new Vector3[2];
    readonly bool[] hasToes = new bool[2];
    float restHipsHeight;

    // Fingers. BlazePose has no finger joints (only three knuckle points per hand), so fingers are never solved from the
    // data: they keep the rest pose of the model unless a hand shape is asked for with PoseFingers.
    class FingerJoint
    {
        public Transform transform;
        public Quaternion restLocal;
        public Vector3 foldAxis;            // in the parent's frame: turning about it folds the finger towards the palm
    }
    readonly FingerJoint[][][] fingers = new FingerJoint[2][][];    // [side][thumb, index, middle, ring, little][joint], null without finger bones
    readonly Quaternion[] thumbLift = new Quaternion[2];            // in the hand's frame: stands the thumb up across the fingers
    static readonly float[] FoldDegrees = { 78f, 96f, 62f };        // knuckle, middle joint, end joint of a folded finger

    // ------------------------------------------------------------------ baked clip
    Quaternion[][] localRotations;          // [frame][slot] rotation relative to the parent (root space for the hips)
    Vector3[] hipsPositions;                // [frame] hips joint in root space
    Vector3[][] jointPositions;             // [frame][node] root space
    Vector3[][] landmarks;                  // [frame][33] cleaned, relative to the middle of the hips
    Vector3[][] rawLandmarks;               // [frame][33] as stored, relative to the middle of the hips
    Vector3[][] targetJoints;               // [frame][12] see TargetNames
    float[] sourceHipHeight;                // [frame] height of the dancer's hips above the lowest foot landmark
    Vector3[] rootTravel;                   // [frame] rebuilt sideways travel in root space (x, 0, z)
    float[][] footDiagnostics;              // [frame] gap between the feet, their relative speed, -, pull, closed gap, joint heights
    float[][] hiddenArm;                    // [side][frame] 0..1: how far the arm is folded out of sight

    public bool IsCalibrated { get; private set; }
    public bool IsBaked { get; private set; }
    public int FrameCount { get; private set; }
    public float Fps { get; private set; }
    public Report LastReport { get; private set; }
    public Transform Root { get { return root; } }
    public float RestHipsHeight { get { return restHipsHeight; } }
    /// <summary>Rotation that takes camera-aligned BlazePose coordinates to the gravity-aligned ones used by the solver.</summary>
    public Quaternion GravityRotation { get; private set; }

    public static readonly string[] TargetNames =
    {
        "L shoulder", "R shoulder", "L elbow", "R elbow", "L wrist", "R wrist", "L hip", "R hip", "L knee", "R knee", "L ankle", "R ankle"
    };
    static readonly Slot[] TargetSlots =
    {
        Slot.LUpperArm, Slot.RUpperArm, Slot.LLowerArm, Slot.RLowerArm, Slot.LHand, Slot.RHand,
        Slot.LUpperLeg, Slot.RUpperLeg, Slot.LLowerLeg, Slot.RLowerLeg, Slot.LFoot, Slot.RFoot
    };
    // Pairs of target joints that are connected by a bone (for drawing).
    public static readonly int[,] TargetLinks = { { 0, 1 }, { 0, 2 }, { 2, 4 }, { 1, 3 }, { 3, 5 }, { 6, 7 }, { 6, 8 }, { 8, 10 }, { 7, 9 }, { 9, 11 }, { 0, 6 }, { 1, 7 } };

    // ================================================================== calibration

    /// <summary>Reads the rest pose. The character must stand in its T-pose (as a Humanoid model does before anything moves it).</summary>
    public bool Calibrate(Animator source)
    {
        IsCalibrated = false;
        IsBaked = false;
        if (source == null || !source.isHuman)
        {
            Debug.LogWarning("[BlazePoseHumanoidSolver] The character needs an Animator with a Humanoid avatar.");
            return false;
        }

        animator = source;
        root = source.transform;
        Transform hips = source.GetBoneTransform(HumanBodyBones.Hips);
        if (hips == null) return false;

        nodes.Clear();
        var index = new Dictionary<Transform, int>();
        Quaternion rootInverse = Quaternion.Inverse(root.rotation);
        foreach (Transform t in hips.GetComponentsInChildren<Transform>(true))
        {
            var node = new Node { transform = t };
            node.restRootRot = BlazeMath.Normalize(rootInverse * t.rotation);
            node.restRootPos = root.InverseTransformPoint(t.position);
            int parentIndex;
            if (t != hips && index.TryGetValue(t.parent, out parentIndex))
            {
                node.parent = parentIndex;
                Node parent = nodes[parentIndex];
                node.restRelRot = BlazeMath.Normalize(Quaternion.Inverse(parent.restRootRot) * node.restRootRot);
                node.restRelPos = Quaternion.Inverse(parent.restRootRot) * (node.restRootPos - parent.restRootPos);
            }
            else
            {
                node.restRelRot = node.restRootRot;
                node.restRelPos = node.restRootPos;
            }
            index[t] = nodes.Count;
            nodes.Add(node);
        }

        for (int s = 0; s < (int)Slot.Count; s++)
        {
            Transform t = source.GetBoneTransform(SlotBone[s]);
            int nodeIndex;
            slotNode[s] = (t != null && index.TryGetValue(t, out nodeIndex)) ? nodeIndex : -1;
            if (slotNode[s] >= 0) nodes[slotNode[s]].slot = s;
        }

        Slot[] required =
        {
            Slot.Hips, Slot.Spine, Slot.Head, Slot.LUpperArm, Slot.RUpperArm, Slot.LLowerArm, Slot.RLowerArm, Slot.LHand, Slot.RHand,
            Slot.LUpperLeg, Slot.RUpperLeg, Slot.LLowerLeg, Slot.RLowerLeg, Slot.LFoot, Slot.RFoot
        };
        foreach (Slot s in required)
        {
            if (slotNode[(int)s] < 0)
            {
                Debug.LogWarning("[BlazePoseHumanoidSolver] Humanoid bone missing: " + SlotBone[(int)s]);
                return false;
            }
        }

        var spine = new List<int> { (int)Slot.Spine };
        if (slotNode[(int)Slot.Chest] >= 0) spine.Add((int)Slot.Chest);
        if (slotNode[(int)Slot.UpperChest] >= 0) spine.Add((int)Slot.UpperChest);
        spineSlots = spine.ToArray();

        Vector3 hipsPos = Rest(Slot.Hips);
        restHipsHeight = hipsPos.y;

        // ---- torso
        Vector3 hipL = Rest(Slot.LUpperLeg), hipR = Rest(Slot.RUpperLeg);
        Vector3 shoulderL = Rest(Slot.LUpperArm), shoulderR = Rest(Slot.RUpperArm);
        Vector3 hipCentre = 0.5f * (hipL + hipR), shoulderCentre = 0.5f * (shoulderL + shoulderR);
        Vector3 spineBase = Rest(Slot.Spine);
        hipCentreOffset0 = hipCentre - hipsPos;
        spineBaseOffset0 = spineBase - hipsPos;
        hipWidth = (hipR - hipL).magnitude;
        shoulderWidth = (shoulderR - shoulderL).magnitude;
        xHip0 = BlazeMath.SafeNormalize(hipR - hipL, Vector3.right);
        xShoulder0 = BlazeMath.SafeNormalize(shoulderR - shoulderL, Vector3.right);
        torsoLength = (shoulderCentre - hipCentre).magnitude;
        torsoUp0 = BlazeMath.SafeNormalize(shoulderCentre - hipCentre, Vector3.up);
        spineRadius = (shoulderCentre - spineBase).magnitude;
        spineAxis0 = BlazeMath.SafeNormalize(shoulderCentre - spineBase, Vector3.up);
        blockFrame0Inverse = Quaternion.Inverse(BlazeMath.FrameYExact(spineAxis0, xShoulder0));
        // pelvisFrame0Inverse depends on the pitch-follow setting and is built at bake time.

        // ---- arms and hands (0 = left, 1 = right)
        Slot[] upperArm = { Slot.LUpperArm, Slot.RUpperArm }, lowerArm = { Slot.LLowerArm, Slot.RLowerArm }, hand = { Slot.LHand, Slot.RHand };
        Slot[] clavicle = { Slot.LClavicle, Slot.RClavicle };
        HumanBodyBones[] indexBone = { HumanBodyBones.LeftIndexProximal, HumanBodyBones.RightIndexProximal };
        HumanBodyBones[] littleBone = { HumanBodyBones.LeftLittleProximal, HumanBodyBones.RightLittleProximal };
        HumanBodyBones[] middleBone = { HumanBodyBones.LeftMiddleProximal, HumanBodyBones.RightMiddleProximal };
        float clavicleReach = 0f;
        for (int side = 0; side < 2; side++)
        {
            Vector3 shoulder = Rest(upperArm[side]), elbow = Rest(lowerArm[side]), wrist = Rest(hand[side]);
            upperArmLength[side] = (elbow - shoulder).magnitude;
            foreArmLength[side] = (wrist - elbow).magnitude;
            armUp0[side] = BlazeMath.SafeNormalize(elbow - shoulder, side == 0 ? Vector3.left : Vector3.right);
            armLow0[side] = BlazeMath.SafeNormalize(wrist - elbow, armUp0[side]);
            // An elbow folds towards the front of the body: that fixes the hinge axis in the T-pose.
            armNormal0[side] = BlazeMath.OrthogonalUnit(Vector3.Cross(armUp0[side], Vector3.forward), armUp0[side]);
            armUpRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(armUp0[side], armNormal0[side]));
            armLowRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(armLow0[side], armNormal0[side]));
            if (slotNode[(int)clavicle[side]] >= 0)
            {
                Vector3 offset = shoulder - Rest(clavicle[side]);
                clavicle0[side] = BlazeMath.SafeNormalize(offset, armUp0[side]);
                clavicleReach += 0.5f * Mathf.Abs(Vector3.Dot(offset, xShoulder0));
            }
            else
            {
                clavicle0[side] = armUp0[side];
            }

            Transform index1 = source.GetBoneTransform(indexBone[side]);
            Transform little1 = source.GetBoneTransform(littleBone[side]);
            Transform middle1 = source.GetBoneTransform(middleBone[side]);
            Vector3 handForward = armLow0[side];
            Vector3 across = Vector3.forward;     // in the T-pose the thumb side of the palm faces forward
            if (index1 != null && little1 != null)
            {
                Vector3 indexPos = root.InverseTransformPoint(index1.position), littlePos = root.InverseTransformPoint(little1.position);
                handForward = BlazeMath.SafeNormalize(0.5f * (indexPos + littlePos) - wrist, handForward);
                across = indexPos - littlePos;
            }
            else if (middle1 != null)
            {
                handForward = BlazeMath.SafeNormalize(root.InverseTransformPoint(middle1.position) - wrist, handForward);
            }
            handRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(handForward, Vector3.Cross(handForward, across)));
            // shoulder to knuckles with the arm straight
            float palm = (index1 != null && little1 != null)
                ? (0.5f * (root.InverseTransformPoint(index1.position) + root.InverseTransformPoint(little1.position)) - wrist).magnitude
                : 0.35f * foreArmLength[side];
            armReach[side] = upperArmLength[side] + foreArmLength[side] + palm;
        }
        // Turning a clavicle by an angle a lifts its shoulder joint by about reach * a; tilting the shoulder line by an angle t
        // needs a lift of half the shoulder width * t.
        clavicleGain = clavicleReach > 1e-4f ? 0.5f * shoulderWidth / clavicleReach : 0f;

        // ---- legs and feet
        Slot[] upperLeg = { Slot.LUpperLeg, Slot.RUpperLeg }, lowerLeg = { Slot.LLowerLeg, Slot.RLowerLeg };
        Slot[] foot = { Slot.LFoot, Slot.RFoot }, toes = { Slot.LToes, Slot.RToes };
        for (int side = 0; side < 2; side++)
        {
            Vector3 hip = Rest(upperLeg[side]), knee = Rest(lowerLeg[side]), ankle = Rest(foot[side]);
            thighLength[side] = (knee - hip).magnitude;
            shinLength[side] = (ankle - knee).magnitude;
            legUp0[side] = BlazeMath.SafeNormalize(knee - hip, Vector3.down);
            legLow0[side] = BlazeMath.SafeNormalize(ankle - knee, Vector3.down);
            // A knee folds the shin backwards: that fixes the hinge axis (it points to the character's right).
            legNormal0[side] = BlazeMath.OrthogonalUnit(Vector3.Cross(legUp0[side], Vector3.back), legUp0[side]);
            legUpRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(legUp0[side], legNormal0[side]));
            legLowRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(legLow0[side], legNormal0[side]));

            hasToes[side] = slotNode[(int)toes[side]] >= 0;
            Vector3 ball = hasToes[side] ? Rest(toes[side]) : ankle + new Vector3(0f, -ankle.y, 0.12f);
            Vector3 tip = ball + new Vector3(0f, 0f, 0.06f);
            if (hasToes[side])
            {
                Transform toeTransform = nodes[slotNode[(int)toes[side]]].transform;
                if (toeTransform.childCount > 0) tip = root.InverseTransformPoint(toeTransform.GetChild(0).position);
            }
            Vector3 footForward = ball - ankle;
            footForward.y = 0f;
            footForward = BlazeMath.SafeNormalize(footForward, Vector3.forward);
            footRestInverse[side] = Quaternion.Inverse(BlazeMath.Look(footForward, Vector3.up));
            Vector3 toeFlat = tip - ball;
            toeFlat.y = 0f;
            toeDirection0[side] = BlazeMath.SafeNormalize(toeFlat, footForward);

            // Contact points of the sole on the floor (the model stands on y = 0 of its root).
            float footLength = Vector3.Dot(tip - ankle, footForward);
            Vector3 heel = new Vector3(ankle.x, 0f, ankle.z) - footForward * (0.28f * footLength);
            heelOffset0[side] = heel - ankle;
            ballOffset0[side] = new Vector3(ball.x, 0f, ball.z) - ankle;
        }

        CalibrateFingers(source, index);

        IsCalibrated = true;
        return true;
    }

    // Finds the finger bones and, from the rest pose alone, the axis each joint folds about and the turn that stands the
    // thumb up. Nothing here depends on how the model names or orients its bones.
    void CalibrateFingers(Animator source, Dictionary<Transform, int> index)
    {
        for (int side = 0; side < 2; side++)
        {
            fingers[side] = null;
            thumbLift[side] = Quaternion.identity;
            int first = (int)(side == 0 ? HumanBodyBones.LeftThumbProximal : HumanBodyBones.RightThumbProximal);
            var set = new FingerJoint[5][];
            var nodeOf = new int[5][];
            bool complete = true;
            for (int finger = 0; finger < 5 && complete; finger++)
            {
                set[finger] = new FingerJoint[3];
                nodeOf[finger] = new int[3];
                for (int joint = 0; joint < 3; joint++)
                {
                    // HumanBodyBones lists the fingers as thumb, index, middle, ring, little with three joints each.
                    Transform t = source.GetBoneTransform((HumanBodyBones)(first + finger * 3 + joint));
                    int nodeIndex;
                    if (t == null || !index.TryGetValue(t, out nodeIndex) || nodes[nodeIndex].parent < 0) { complete = false; break; }
                    nodeOf[finger][joint] = nodeIndex;
                    set[finger][joint] = new FingerJoint { transform = t, restLocal = nodes[nodeIndex].restRelRot };
                }
            }
            if (!complete) continue;

            // Palm frame in the rest pose: fingers point 'forward', the thumb side is 'across', the palm faces 'palmOut'.
            Vector3 wrist = nodes[slotNode[(int)(side == 0 ? Slot.LHand : Slot.RHand)]].restRootPos;
            Vector3 indexPos = nodes[nodeOf[1][0]].restRootPos, littlePos = nodes[nodeOf[4][0]].restRootPos;
            Vector3 forward = BlazeMath.SafeNormalize(0.5f * (indexPos + littlePos) - wrist, armLow0[side]);
            Vector3 across = BlazeMath.OrthogonalUnit(indexPos - littlePos, forward);
            Vector3 palmOut = Vector3.Cross(forward, across) * (side == 0 ? -1f : 1f);      // mirrored between the two hands

            for (int finger = 0; finger < 5; finger++)
            {
                Vector3 direction = forward;
                for (int joint = 0; joint < 3; joint++)
                {
                    Node node = nodes[nodeOf[finger][joint]];
                    Vector3 next = node.restRootPos + direction;
                    int tipIndex;
                    if (joint < 2) next = nodes[nodeOf[finger][joint + 1]].restRootPos;
                    else if (node.transform.childCount > 0 && index.TryGetValue(node.transform.GetChild(0), out tipIndex)) next = nodes[tipIndex].restRootPos;
                    direction = BlazeMath.SafeNormalize(next - node.restRootPos, direction);
                    // Turning 'direction' about (direction x palmOut) takes it towards the palm.
                    Vector3 axis = BlazeMath.SafeNormalize(Vector3.Cross(direction, palmOut), Vector3.Cross(forward, palmOut));
                    set[finger][joint].foldAxis = Quaternion.Inverse(nodes[node.parent].restRootRot) * axis;
                }
            }

            // Thumb: from wherever it rests to standing up on the thumb side, like the hammer of a pistol.
            Node thumb = nodes[nodeOf[0][0]];
            Node thumbEnd = nodes[nodeOf[0][2]];
            Vector3 thumbTip = thumbEnd.restRootPos;
            int thumbTipIndex;
            if (thumbEnd.transform.childCount > 0 && index.TryGetValue(thumbEnd.transform.GetChild(0), out thumbTipIndex)) thumbTip = nodes[thumbTipIndex].restRootPos;
            Vector3 thumbNow = BlazeMath.SafeNormalize(thumbTip - thumb.restRootPos, across);
            Vector3 thumbUp = (0.92f * across + 0.30f * forward - 0.10f * palmOut).normalized;
            Quaternion parentRest = nodes[thumb.parent].restRootRot;
            thumbLift[side] = BlazeMath.Normalize(Quaternion.Inverse(parentRest) * Quaternion.FromToRotation(thumbNow, thumbUp) * parentRest);

            fingers[side] = set;
        }
    }

    public bool HasFingers(int side)
    {
        return side >= 0 && side < 2 && fingers[side] != null;
    }

    /// <summary>0..1: how far the arm (0 = left, 1 = right) is folded out of sight at this frame of the baked clip.</summary>
    public float GetArmHidden(float frame, int side)
    {
        if (!IsBaked || hiddenArm == null || side < 0 || side > 1 || hiddenArm[side] == null || hiddenArm[side].Length == 0) return 0f;
        float[] track = hiddenArm[side];
        frame = Mathf.Clamp(frame, 0f, track.Length - 1);
        int a = (int)frame, b = Mathf.Min(a + 1, track.Length - 1);
        return Mathf.Lerp(track[a], track[b], frame - a);
    }

    /// <summary>Shapes the fingers of one hand (0 = left, 1 = right). weight 0 = the model's rest pose, 1 = the full shape.</summary>
    public void PoseFingers(int side, HandShape shape, float weight)
    {
        if (!IsCalibrated || !HasFingers(side)) return;
        weight = Mathf.Clamp01(weight);
        // thumb 0, index 1, middle 2, ring 3, little 4
        int firstFolded = shape == HandShape.Fist ? 1 : shape == HandShape.GunOneFinger ? 2 : 3;
        bool liftThumb = shape != HandShape.Fist;
        FingerJoint[][] hand = fingers[side];
        for (int finger = 0; finger < 5; finger++)
        {
            for (int joint = 0; joint < 3; joint++)
            {
                FingerJoint j = hand[finger][joint];
                if (j.transform == null) continue;
                Quaternion local = j.restLocal;
                if (weight > 0f)
                {
                    if (finger == 0)
                    {
                        if (joint == 0 && liftThumb) local = Quaternion.Slerp(Quaternion.identity, thumbLift[side], weight) * j.restLocal;
                    }
                    else if (finger >= firstFolded)
                    {
                        local = Quaternion.AngleAxis(FoldDegrees[joint] * weight, j.foldAxis) * j.restLocal;
                    }
                }
                j.transform.localRotation = local;
            }
        }
    }

    Vector3 Rest(Slot slot)
    {
        return nodes[slotNode[(int)slot]].restRootPos;
    }

    /// <summary>Puts every bone back into the rest pose captured by Calibrate.</summary>
    public void RestoreRestPose()
    {
        if (!IsCalibrated) return;
        for (int i = 0; i < nodes.Count; i++)
        {
            Node node = nodes[i];
            if (node.transform == null) continue;
            if (node.parent < 0)
            {
                node.transform.SetPositionAndRotation(root.TransformPoint(node.restRootPos), root.rotation * node.restRootRot);
            }
            else if (node.slot >= 0)
            {
                node.transform.localRotation = node.restRelRot;
            }
        }
        PoseFingers(0, HandShape.GunTwoFingers, 0f);
        PoseFingers(1, HandShape.GunTwoFingers, 0f);
    }

    // ================================================================== baking

    /// <param name="stagePositions">[frame][33] landmarks with x = character right, y = up, z = character forward
    /// (the camera depth axis), in BlazePose metres. The origin does not matter.</param>
    /// <param name="floorLocalY">Height of the floor in the character root's space.</param>
    public bool Bake(Vector3[][] stagePositions, float[][] visibility, float fps, BlazePoseMotionFilter.Settings filterSettings, Settings settings, float floorLocalY)
    {
        IsBaked = false;
        if (!IsCalibrated || stagePositions == null || stagePositions.Length < 2) return false;
        if (settings == null) settings = new Settings();

        int frameCount = stagePositions.Length;
        var report = new Report { frames = frameCount, fps = fps };

        // ---- 1. hip-centred landmarks, then temporal clean-up
        rawLandmarks = new Vector3[frameCount][];
        for (int f = 0; f < frameCount; f++)
        {
            Vector3 centre = 0.5f * (stagePositions[f][LHip] + stagePositions[f][RHip]);
            rawLandmarks[f] = new Vector3[LandmarkCount];
            for (int j = 0; j < LandmarkCount; j++) rawLandmarks[f][j] = stagePositions[f][j] - centre;
        }
        float[][] cleanedVisibility;
        landmarks = BlazePoseMotionFilter.Process(rawLandmarks, visibility, fps, filterSettings, report.filter, out cleanedVisibility);
        visibility = cleanedVisibility;     // left and right are exchanged in the frames the clean-up mirrored back
        for (int f = 0; f < frameCount; f++)
        {
            Vector3 centre = 0.5f * (landmarks[f][LHip] + landmarks[f][RHip]);
            for (int j = 0; j < LandmarkCount; j++) landmarks[f][j] -= centre;
        }

        ApplyLimbTiming(landmarks, fps, settings.limbCues);

        // ---- 2. limb segments, with the depth a single camera loses put back (still in the camera's frame)
        var segment = new Vector3[SegmentCount][];
        var facing = new float[frameCount];     // > 0 while the dancer's front points along +z
        for (int s = 0; s < SegmentCount; s++) segment[s] = new Vector3[frameCount];
        for (int f = 0; f < frameCount; f++)
        {
            Vector3[] p = landmarks[f];
            for (int s = 0; s < SegmentCount; s++) segment[s][f] = p[SegmentLandmarks[s, 1]] - p[SegmentLandmarks[s, 0]];
            facing[f] = Vector3.Cross(p[RHip] - p[LHip], 0.5f * (p[LShoulder] + p[RShoulder])).z;
        }
        report.limbLengthsCm = RecoverDepth(segment, visibility, facing, fps, settings.depthRecovery);
        ApplyLimbCues(segment, fps, settings.limbCues);

        // ---- 3. from the camera's frame to a gravity-aligned one
        report.cameraTiltDeg = settings.levelFloor ? EstimateCameraTilt(landmarks) : 0f;
        GravityRotation = Quaternion.AngleAxis(-report.cameraTiltDeg, Vector3.right);
        if (Mathf.Abs(report.cameraTiltDeg) > 0.01f)
        {
            for (int f = 0; f < frameCount; f++)
            {
                for (int j = 0; j < LandmarkCount; j++)
                {
                    landmarks[f][j] = GravityRotation * landmarks[f][j];
                    rawLandmarks[f][j] = GravityRotation * rawLandmarks[f][j];
                }
                for (int s = 0; s < SegmentCount; s++) segment[s][f] = GravityRotation * segment[s][f];
            }
        }

        // Height of the dancer's own hips above the lowest foot point (used to stand the landmark figure on the floor).
        sourceHipHeight = new float[frameCount];
        var sourceGround = new float[frameCount];
        {
            var lowest = new float[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                Vector3[] p = landmarks[f];
                sourceGround[f] = Mathf.Min(Mathf.Min(p[LHeel].y, p[RHeel].y), Mathf.Min(p[LToe].y, p[RToe].y));
                lowest[f] = -sourceGround[f];
            }
            BlazePoseMotionFilter.GaussianSmooth(lowest, sourceHipHeight, 0.07f * fps);
        }

        // ---- 4. per-frame frames of reference
        Vector3 uprightRest = BlazeMath.OrthogonalUnit(Vector3.up, xHip0);
        Vector3 fullRest = BlazeMath.OrthogonalUnit(torsoUp0, xHip0);
        pelvisFrame0Inverse = Quaternion.Inverse(BlazeMath.FrameXExact(xHip0, Vector3.Slerp(uprightRest, fullRest, settings.pelvisPitchFollow)));

        int slotCount = (int)Slot.Count;
        var delta = new Quaternion[slotCount][];        // [slot][frame] rotation from the rest pose, in root space
        for (int s = 0; s < slotCount; s++)
        {
            delta[s] = new Quaternion[frameCount];
            for (int f = 0; f < frameCount; f++) delta[s][f] = Quaternion.identity;
        }
        var pelvis = delta[(int)Slot.Hips];
        var block = new Quaternion[frameCount];           // rigid upper-chest block
        var shoulderTilt = new float[frameCount];         // degrees, positive = right shoulder higher
        var headRelative = new Quaternion[frameCount];
        var headPitch = new float[frameCount];

        var armUp = new Vector3[2][]; var armLow = new Vector3[2][]; var armSwingNormal = new Vector3[2][];
        var armPhi = new float[2][]; var armConfidence = new float[2][];
        var legUp = new Vector3[2][]; var legLow = new Vector3[2][]; var legSwingNormal = new Vector3[2][];
        var legPhi = new float[2][]; var legConfidence = new float[2][];
        var footNear = new float[2][]; var footDrop = new float[2][]; var footPitch = new float[2][];
        for (int side = 0; side < 2; side++)
        {
            armUp[side] = new Vector3[frameCount]; armLow[side] = new Vector3[frameCount]; armSwingNormal[side] = new Vector3[frameCount];
            armPhi[side] = new float[frameCount]; armConfidence[side] = new float[frameCount];
            legUp[side] = new Vector3[frameCount]; legLow[side] = new Vector3[frameCount]; legSwingNormal[side] = new Vector3[frameCount];
            legPhi[side] = new float[frameCount]; legConfidence[side] = new float[frameCount];
            footNear[side] = new float[frameCount]; footDrop[side] = new float[frameCount]; footPitch[side] = new float[frameCount];
        }
        int[] elbowId = { LElbow, RElbow }, wristId = { LWrist, RWrist }, indexId = { LIndex, RIndex }, pinkyId = { LPinky, RPinky };
        int[] kneeId = { LKnee, RKnee }, ankleId = { LAnkle, RAnkle }, heelId = { LHeel, RHeel }, toeId = { LToe, RToe };

        // Arms the camera could not see. Over a stretch of low visibility BlazePose only guesses, and the guess wanders: the
        // arm would flail about. In the dance the arm simply rests out of sight against the body, so that is where it is put:
        // straight down along the torso, elbow straight, the hand lying on the outside of the thigh (see below).
        var armHidden = new float[2][];
        for (int side = 0; side < 2; side++)
        {
            armHidden[side] = settings.tuckHiddenArms && visibility != null
                ? HiddenStretches(visibility, elbowId[side], wristId[side], fps)
                : new float[frameCount];
            for (int f = 0; f < frameCount; f++) if (armHidden[side][f] > 0.5f) report.hiddenArmFrames++;
        }
        hiddenArm = armHidden;

        for (int f = 0; f < frameCount; f++)
        {
            Vector3[] p = landmarks[f];
            float[] vis = visibility != null ? visibility[f] : null;

            Vector3 xHip = BlazeMath.SafeNormalize(p[RHip] - p[LHip], Vector3.right);
            Vector3 xShoulder = BlazeMath.SafeNormalize(p[RShoulder] - p[LShoulder], xHip);
            Vector3 torsoUp = BlazeMath.SafeNormalize(0.5f * (p[LShoulder] + p[RShoulder]), Vector3.up);   // hips are the origin

            // Pelvis: hip line exactly, pitch shared with the spine.
            Vector3 full = BlazeMath.OrthogonalUnit(torsoUp, xHip);
            Vector3 upright = BlazeMath.Orthogonal(Vector3.up, xHip);
            upright = upright.sqrMagnitude > 0.04f ? upright.normalized : full;
            Vector3 pelvisUp = Vector3.Slerp(upright, full, settings.pelvisPitchFollow);
            pelvis[f] = BlazeMath.Normalize(BlazeMath.FrameXExact(xHip, pelvisUp) * pelvisFrame0Inverse);

            // Chest block: the middle of the shoulders has to sit on the hips-to-shoulders line of the dancer.
            // It turns about the first spine joint, so intersect that line with the sphere the shoulders can reach.
            Vector3 hipCentre = pelvis[f] * hipCentreOffset0;
            Vector3 spineBase = pelvis[f] * spineBaseOffset0;
            Vector3 m = hipCentre - spineBase;
            float b = Vector3.Dot(m, torsoUp);
            float discriminant = b * b - (m.sqrMagnitude - spineRadius * spineRadius);
            float lambda = -b + Mathf.Sqrt(Mathf.Max(0f, discriminant));
            Vector3 shoulderCentre = hipCentre + torsoUp * lambda;
            Vector3 blockUp = BlazeMath.SafeNormalize(shoulderCentre - spineBase, torsoUp);
            block[f] = BlazeMath.Normalize(BlazeMath.FrameYExact(blockUp, xShoulder) * blockFrame0Inverse);
            shoulderTilt[f] = Mathf.Asin(Mathf.Clamp(Vector3.Dot(xShoulder, blockUp), -1f, 1f)) * Mathf.Rad2Deg;

            // Spine: the sideways / forward bend happens at the first spine joint, the twist is spread upwards.
            Quaternion relative = Quaternion.Inverse(pelvis[f]) * block[f];
            Quaternion swing, twist;
            BlazeMath.SwingTwist(relative, spineAxis0, out swing, out twist);
            for (int i = 0; i < spineSlots.Length; i++)
            {
                float share = (i + 1f) / spineSlots.Length;
                delta[spineSlots[i]][f] = BlazeMath.Normalize(pelvis[f] * swing * Quaternion.Slerp(Quaternion.identity, twist, share));
            }

            // Head relative to the chest, measured purely on the landmarks.
            Quaternion chestLandmarkFrame = BlazeMath.FrameXExact(xShoulder, torsoUp);
            Quaternion headLandmarkFrame = BlazeMath.FrameXForward(p[REar] - p[LEar], p[Nose] - 0.5f * (p[LEar] + p[REar]));
            headRelative[f] = BlazeMath.Normalize(Quaternion.Inverse(chestLandmarkFrame) * headLandmarkFrame);
            headPitch[f] = BlazeMath.WrapDegrees(headRelative[f].eulerAngles.x);

            for (int side = 0; side < 2; side++)
            {
                // ---- arm
                Vector3 up = BlazeMath.SafeNormalize(segment[0 + side][f], block[f] * armUp0[side]);
                Vector3 low = BlazeMath.SafeNormalize(segment[2 + side][f], up);
                float hide = armHidden[side][f];
                if (hide > 0.001f)
                {
                    // Folded away behind the body as the camera sees it (the camera stands on +z): the elbow behind the small
                    // of the back, the forearm slanting down behind the hips. Facing the camera that is a hand held behind
                    // the back; side-on it is the arm hanging on the far side of the body. Either way the torso covers it.
                    float sign = side == 0 ? -1f : 1f;
                    Vector3 shoulderJoint = shoulderCentre + block[f] * (sign * 0.5f * shoulderWidth * xShoulder0);
                    Vector3 spineLine = shoulderCentre - hipCentre;
                    // towards the arm's own side across the picture (length 1 facing the camera, 0 side-on)
                    Vector3 ownSide = BlazeMath.Orthogonal(shoulderJoint - shoulderCentre, Vector3.back) / (0.5f * shoulderWidth);
                    // The wrist rests behind the small of the back. The elbow is the corner of the triangle that the two arm
                    // bones make over that distance, and it is turned away from the camera.
                    Vector3 wristSpot = hipCentre + settings.tuckWristHeight * spineLine + Vector3.back * (settings.tuckDepth * shoulderWidth)
                        + ownSide * (settings.tuckWristSide * 0.5f * shoulderWidth);
                    Vector3 toWrist = wristSpot - shoulderJoint;
                    float upperLength = upperArmLength[side], foreLength = foreArmLength[side];
                    float span = Mathf.Clamp(toWrist.magnitude, Mathf.Abs(upperLength - foreLength) + 1e-4f, (upperLength + foreLength) * 0.999f);
                    Vector3 line = BlazeMath.SafeNormalize(toWrist, block[f] * Vector3.down);
                    Vector3 pole = BlazeMath.OrthogonalUnit(Vector3.back + 0.25f * Vector3.down - settings.tuckElbowSide * ownSide, line);
                    float cosine = Mathf.Clamp((upperLength * upperLength + span * span - foreLength * foreLength) / (2f * upperLength * span), -1f, 1f);
                    Vector3 tuckUp = cosine * line + Mathf.Sqrt(1f - cosine * cosine) * pole;
                    Vector3 tuckLow = BlazeMath.SafeNormalize(line * span - tuckUp * upperLength, tuckUp);
                    up = Vector3.Slerp(up, tuckUp, hide).normalized;
                    low = Vector3.Slerp(low, tuckLow, hide).normalized;
                }
                armUp[side][f] = up;
                armLow[side][f] = low;
                Quaternion armSwing = Quaternion.FromToRotation(block[f] * armUp0[side], up) * block[f];
                Vector3 swingNormal = BlazeMath.OrthogonalUnit(armSwing * armNormal0[side], up);
                armSwingNormal[side][f] = swingNormal;
                Vector3 bendNormal = Vector3.Cross(up, low);
                float bend = Mathf.Asin(Mathf.Clamp(bendNormal.magnitude, 0f, 1f)) * Mathf.Rad2Deg;
                if (Vector3.Dot(up, low) < 0f) bend = 180f - bend;
                // The bend plane is only defined while the elbow is neither straight nor folded flat.
                float confidence = BlazeMath.Ramp(8f, 28f, bend) * (1f - BlazeMath.Ramp(165f, 176f, bend));
                // (a tucked arm is posed on purpose, so its bend plane is known whatever the visibility says)
                if (vis != null) confidence *= Mathf.Lerp(BlazeMath.Ramp(0.25f, 0.6f, Mathf.Min(vis[elbowId[side]], vis[wristId[side]])), 1f, hide);
                armConfidence[side][f] = confidence;
                armPhi[side][f] = confidence > 0.001f ? Vector3.SignedAngle(swingNormal, bendNormal.normalized, up) : 0f;

                // ---- leg
                Vector3 thigh = BlazeMath.SafeNormalize(segment[4 + side][f], pelvis[f] * legUp0[side]);
                Vector3 shin = BlazeMath.SafeNormalize(segment[6 + side][f], thigh);
                legUp[side][f] = thigh;
                legLow[side][f] = shin;
                Quaternion legSwing = Quaternion.FromToRotation(pelvis[f] * legUp0[side], thigh) * pelvis[f];
                Vector3 legNormal = BlazeMath.OrthogonalUnit(legSwing * legNormal0[side], thigh);
                legSwingNormal[side][f] = legNormal;

                Vector3 kneeNormal = Vector3.Cross(thigh, shin);
                float kneeBend = Mathf.Asin(Mathf.Clamp(kneeNormal.magnitude, 0f, 1f)) * Mathf.Rad2Deg;
                if (Vector3.Dot(thigh, shin) < 0f) kneeBend = 180f - kneeBend;
                float kneeConfidence = BlazeMath.Ramp(14f, 38f, kneeBend);
                // With a straight knee the bend plane is undefined: the foot then tells where the knee points.
                Vector3 footForward = BlazeMath.SafeNormalize(p[toeId[side]] - p[heelId[side]], pelvis[f] * Vector3.forward);
                Vector3 footNormal = Vector3.Cross(footForward, shin);
                float footConfidence = BlazeMath.Ramp(0.35f, 0.7f, footNormal.magnitude);
                Vector3 observed = kneeConfidence * BlazeMath.SafeNormalize(kneeNormal, legNormal)
                    + (1f - kneeConfidence) * footConfidence * BlazeMath.OrthogonalUnit(BlazeMath.SafeNormalize(footNormal, legNormal), thigh);
                float legConf = Mathf.Max(kneeConfidence, (1f - kneeConfidence) * footConfidence);
                observed = BlazeMath.Orthogonal(observed, thigh);
                if (observed.sqrMagnitude < 1e-6f) legConf = 0f;
                if (vis != null) legConf *= BlazeMath.Ramp(0.25f, 0.6f, Mathf.Min(vis[kneeId[side]], vis[ankleId[side]]));
                legConfidence[side][f] = legConf;
                legPhi[side][f] = legConf > 0.001f ? Vector3.SignedAngle(legNormal, observed.normalized, thigh) : 0f;

                // ---- foot: how close to the floor, and how far the ankle stands above the toes
                float clearance = Mathf.Min(p[toeId[side]].y, p[heelId[side]].y) - sourceGround[f];
                footNear[side][f] = 1f - BlazeMath.Ramp(0.03f, 0.09f, clearance);
                footDrop[side][f] = p[ankleId[side]].y - p[toeId[side]].y;
            }
        }

        // ---- 5. roll of the limbs about their own axis, steadied over time
        for (int side = 0; side < 2; side++)
        {
            armPhi[side] = SmoothTwist(armPhi[side], armConfidence[side], fps, 120f);
            legPhi[side] = SmoothTwist(legPhi[side], legConfidence[side], fps, 70f);
        }

        // The nose sits below and in front of the ears, so "looking straight ahead" measures as a constant pitch.
        // Its median over the clip is taken as that constant.
        {
            var sorted = (float[])headPitch.Clone();
            Array.Sort(sorted);
            report.headPitchBiasDeg = sorted[sorted.Length / 2];
        }
        Quaternion headBias = Quaternion.AngleAxis(-report.headPitchBiasDeg, Vector3.right);

        // Foot pitch. The heel-to-toe direction cannot be trusted (a foot that points at the camera is squeezed in depth and
        // looks steep), but heights can: on a flat foot the ankle stands a fixed amount above the toes, more when the heel
        // lifts, less when the toes lift. That fixed amount is the median over the frames in which the foot is on the floor.
        {
            var lengths = new List<float>();
            var flat = new List<float>();
            for (int side = 0; side < 2; side++)
            {
                for (int f = 0; f < frameCount; f++)
                {
                    lengths.Add((landmarks[f][toeId[side]] - landmarks[f][ankleId[side]]).magnitude);
                    if (footNear[side][f] > 0.5f) flat.Add(footDrop[side][f]);
                }
            }
            float footLength = Mathf.Max(0.05f, Percentile(lengths, 0.96f));
            if (flat.Count < 10)
            {
                flat.Clear();
                for (int side = 0; side < 2; side++) for (int f = 0; f < frameCount; f++) flat.Add(footDrop[side][f]);
            }
            float flatDrop = Percentile(flat, 0.5f);
            report.footFlatDropCm = flatDrop * 100f;
            float flatAngle = Mathf.Asin(Mathf.Clamp(flatDrop / footLength, -1f, 1f)) * Mathf.Rad2Deg;
            for (int side = 0; side < 2; side++)
            {
                var pitch = new float[frameCount];
                for (int f = 0; f < frameCount; f++)
                    pitch[f] = Mathf.Asin(Mathf.Clamp(footDrop[side][f] / footLength, -1f, 1f)) * Mathf.Rad2Deg - flatAngle;
                BlazePoseMotionFilter.GaussianSmooth(pitch, footPitch[side], 0.067f * fps);
            }
        }

        // ---- 6. final rotation of every driven bone
        Slot[] clavicleSlot = { Slot.LClavicle, Slot.RClavicle }, upperArmSlot = { Slot.LUpperArm, Slot.RUpperArm };
        Slot[] lowerArmSlot = { Slot.LLowerArm, Slot.RLowerArm }, handSlot = { Slot.LHand, Slot.RHand };
        Slot[] upperLegSlot = { Slot.LUpperLeg, Slot.RUpperLeg }, lowerLegSlot = { Slot.LLowerLeg, Slot.RLowerLeg };
        Slot[] footSlot = { Slot.LFoot, Slot.RFoot }, toeSlot = { Slot.LToes, Slot.RToes };
        var raise = new float[2];

        for (int f = 0; f < frameCount; f++)
        {
            Vector3[] p = landmarks[f];
            float[] vis = visibility != null ? visibility[f] : null;

            // ---- head and neck
            if (settings.solveHead)
            {
                Quaternion rel = headRelative[f] * headBias;
                Vector3 euler = rel.eulerAngles;
                float pitch = Mathf.Clamp(BlazeMath.WrapDegrees(euler.x), -50f, 50f);
                float yaw = Mathf.Clamp(BlazeMath.WrapDegrees(euler.y), -80f, 80f);
                float roll = Mathf.Clamp(BlazeMath.WrapDegrees(euler.z), -40f, 40f);
                rel = Quaternion.Slerp(Quaternion.identity, Quaternion.Euler(pitch, yaw, roll), settings.headWeight);
                delta[(int)Slot.Head][f] = BlazeMath.Normalize(block[f] * rel);
                delta[(int)Slot.Neck][f] = BlazeMath.Normalize(block[f] * Quaternion.Slerp(Quaternion.identity, rel, 0.4f));
            }
            else
            {
                delta[(int)Slot.Head][f] = block[f];
                delta[(int)Slot.Neck][f] = block[f];
            }

            // How far each upper arm is raised above the horizontal of the chest.
            for (int side = 0; side < 2; side++)
            {
                Vector3 upInChest = Quaternion.Inverse(block[f]) * armUp[side][f];
                raise[side] = Mathf.Asin(Mathf.Clamp(upInChest.y, -1f, 1f)) * Mathf.Rad2Deg;
            }
            // Both arms up lifts both shoulders (nothing in the landmarks shows that directly).
            float bothLift = Mathf.Clamp(settings.clavicleFollow * Mathf.Max(0f, Mathf.Min(raise[0], raise[1])), 0f, 25f);

            for (int side = 0; side < 2; side++)
            {
                // ---- clavicle: measured tilt of the shoulder line + the shared lift
                Vector3 up = armUp[side][f], low = armLow[side][f];
                float tiltSine = Mathf.Clamp(clavicleGain * Mathf.Sin(shoulderTilt[f] * Mathf.Deg2Rad), -0.56f, 0.56f);
                float tilt = (side == 0 ? -1f : 1f) * Mathf.Asin(tiltSine) * Mathf.Rad2Deg;
                float elevation = (bothLift + tilt) * Mathf.Deg2Rad;
                Vector3 c0 = clavicle0[side];
                Vector3 raised = c0 * Mathf.Cos(elevation) + BlazeMath.OrthogonalUnit(Vector3.up, c0) * Mathf.Sin(elevation);
                delta[(int)clavicleSlot[side]][f] = BlazeMath.Normalize(block[f] * Quaternion.FromToRotation(c0, raised));

                // ---- arm
                Vector3 normal = Quaternion.AngleAxis(armPhi[side][f], up) * armSwingNormal[side][f];
                Quaternion upperArm = BlazeMath.Look(up, normal) * armUpRestInverse[side];
                Quaternion lowerArm = BlazeMath.Look(low, normal) * armLowRestInverse[side];

                // ---- hand
                Quaternion hand = lowerArm;
                if (settings.solveHands)
                {
                    Vector3 wrist = p[wristId[side]];
                    Vector3 forward = 0.5f * (p[indexId[side]] + p[pinkyId[side]]) - wrist;
                    Vector3 across = p[indexId[side]] - p[pinkyId[side]];
                    Vector3 palm = Vector3.Cross(forward, across);
                    float confidence = settings.handWeight * (1f - armHidden[side][f]);
                    if (vis != null) confidence *= BlazeMath.Ramp(0.3f, 0.7f, Mathf.Min(vis[wristId[side]], Mathf.Min(vis[indexId[side]], vis[pinkyId[side]])));
                    if (forward.magnitude < 0.02f || palm.magnitude < 1e-5f) confidence = 0f;
                    if (confidence > 0.001f)
                    {
                        Quaternion observed = BlazeMath.Look(forward, palm) * handRestInverse[side];
                        Quaternion offset = observed * Quaternion.Inverse(lowerArm);       // what the wrist adds on top of the forearm
                        Quaternion swing, twist;
                        BlazeMath.SwingTwist(offset, low, out swing, out twist);
                        float twistAngle = Mathf.Clamp(BlazeMath.TwistAngle(twist, low), -90f, 90f) * confidence;
                        float swingAngle;
                        Vector3 swingAxis;
                        swing.ToAngleAxis(out swingAngle, out swingAxis);
                        swingAngle = BlazeMath.WrapDegrees(swingAngle);
                        if (float.IsNaN(swingAxis.x) || float.IsInfinity(swingAxis.x) || swingAxis.sqrMagnitude < 1e-6f) { swingAxis = Vector3.right; swingAngle = 0f; }
                        swingAngle = Mathf.Clamp(swingAngle, -70f, 70f) * confidence;
                        // Half of the wrist roll is taken by the forearm so that the skin does not wring at the wrist.
                        lowerArm = Quaternion.AngleAxis(0.5f * twistAngle, low) * lowerArm;
                        hand = Quaternion.AngleAxis(swingAngle, swingAxis) * Quaternion.AngleAxis(0.5f * twistAngle, low) * lowerArm;
                    }
                }
                delta[(int)upperArmSlot[side]][f] = BlazeMath.Normalize(upperArm);
                delta[(int)lowerArmSlot[side]][f] = BlazeMath.Normalize(lowerArm);
                delta[(int)handSlot[side]][f] = BlazeMath.Normalize(hand);

                // ---- leg
                Vector3 thigh = legUp[side][f], shin = legLow[side][f];
                Vector3 hinge = Quaternion.AngleAxis(legPhi[side][f], thigh) * legSwingNormal[side][f];
                delta[(int)upperLegSlot[side]][f] = BlazeMath.Normalize(BlazeMath.Look(thigh, hinge) * legUpRestInverse[side]);
                delta[(int)lowerLegSlot[side]][f] = BlazeMath.Normalize(BlazeMath.Look(shin, hinge) * legLowRestInverse[side]);

                // ---- foot: heading on the floor from heel to toe (from the knee axis when that is too short to read)
                Vector3 heading = p[toeId[side]] - p[heelId[side]];
                heading.y = 0f;
                float headingWeight = BlazeMath.Ramp(0.03f, 0.07f, heading.magnitude);
                Vector3 kneeHeading = Vector3.Cross(hinge, Vector3.up);
                kneeHeading.y = 0f;
                kneeHeading = BlazeMath.SafeNormalize(kneeHeading, pelvis[f] * Vector3.forward);
                heading = headingWeight > 0.001f ? Vector3.Slerp(kneeHeading, heading.normalized, headingWeight) : kneeHeading;
                heading.y = 0f;
                heading = BlazeMath.SafeNormalize(heading, kneeHeading);

                float pitch = Mathf.Clamp(footPitch[side][f], -35f, 75f) * Mathf.Deg2Rad;       // positive = toes down
                Vector3 soleForward = heading * Mathf.Cos(pitch) - Vector3.up * Mathf.Sin(pitch);
                // Roll: the sole faces away from the shin. Only when the foot points along the shin (no roll can be read
                // from it) the knee axis decides, on whichever side agrees with the shin.
                Vector3 shinRight = Vector3.Cross(-shin, soleForward);
                float shinWeight = BlazeMath.Ramp(0.2f, 0.5f, shinRight.magnitude);
                Vector3 soleRight = BlazeMath.OrthogonalUnit(hinge, soleForward);
                if (shinRight.sqrMagnitude > 1e-6f)
                {
                    if (Vector3.Dot(soleRight, shinRight) < 0f) soleRight = -soleRight;
                    soleRight = BlazeMath.SafeNormalize(Vector3.Lerp(soleRight, shinRight.normalized, shinWeight), soleRight);
                }
                Quaternion foot = BlazeMath.Look(soleForward, Vector3.Cross(soleForward, soleRight)) * footRestInverse[side];
                float near = footNear[side][f];
                if (settings.flattenPlantedFeet)
                {
                    float level = 1f - BlazeMath.Ramp(10f, 24f, Mathf.Abs(footPitch[side][f]));
                    Quaternion flatFoot = BlazeMath.Look(heading, Vector3.up) * footRestInverse[side];
                    foot = Quaternion.Slerp(foot, flatFoot, level * near);
                }
                delta[(int)footSlot[side]][f] = BlazeMath.Normalize(foot);

                // ---- toes: stay on the floor while the heel is up
                Quaternion toes = foot;
                if (settings.bendToes && hasToes[side])
                {
                    Vector3 toeDirection = foot * toeDirection0[side];
                    if (toeDirection.y < 0f)
                    {
                        Vector3 flat = new Vector3(toeDirection.x, 0f, toeDirection.z);
                        if (flat.sqrMagnitude > 1e-4f)
                        {
                            float angle = Mathf.Min(Vector3.Angle(toeDirection, flat), 60f) * near;
                            Vector3 axis = Vector3.Cross(toeDirection, flat.normalized);
                            if (axis.sqrMagnitude > 1e-8f) toes = Quaternion.AngleAxis(angle, axis.normalized) * foot;
                        }
                    }
                }
                delta[(int)toeSlot[side]][f] = BlazeMath.Normalize(toes);
            }
        }

        // ---- 7. last safety net against pops: light smoothing of every rotation track
        for (int s = 0; s < slotCount; s++)
        {
            float factor = 1f;
            Slot slot = (Slot)s;
            if (slot == Slot.LHand || slot == Slot.RHand || slot == Slot.Head || slot == Slot.Neck) factor = 2.2f;
            else if (slot == Slot.LFoot || slot == Slot.RFoot || slot == Slot.LToes || slot == Slot.RToes) factor = 1.5f;
            else if (slot == Slot.LClavicle || slot == Slot.RClavicle) factor = 1.5f;
            BlazeMath.SmoothQuaternions(delta[s], settings.rotationSmoothing * factor * fps / 30f);
        }

        // ---- 8. forward kinematics with the hips at the origin, then stand the character on the floor
        int nodeCount = nodes.Count;
        jointPositions = new Vector3[frameCount][];
        var nodeRotations = new Quaternion[frameCount][];
        var frameDelta = new Quaternion[slotCount];
        var heel = new Vector3[2][]; var ball = new Vector3[2][];
        for (int side = 0; side < 2; side++) { heel[side] = new Vector3[frameCount]; ball[side] = new Vector3[frameCount]; }
        var lowestSole = new float[frameCount];
        void PoseFrame(int f)
        {
            for (int s = 0; s < slotCount; s++) frameDelta[s] = delta[s][f];
            ForwardKinematics(frameDelta, Vector3.zero, nodeRotations[f], jointPositions[f]);
            float lowest = float.MaxValue;
            for (int side = 0; side < 2; side++)
            {
                Vector3 ankle = jointPositions[f][slotNode[(int)footSlot[side]]];
                heel[side][f] = ankle + frameDelta[(int)footSlot[side]] * heelOffset0[side];
                ball[side][f] = ankle + frameDelta[(int)footSlot[side]] * ballOffset0[side];
                lowest = Mathf.Min(lowest, Mathf.Min(heel[side][f].y, ball[side][f].y));
            }
            lowestSole[f] = lowest;
        }
        for (int f = 0; f < frameCount; f++)
        {
            jointPositions[f] = new Vector3[nodeCount];
            nodeRotations[f] = new Quaternion[nodeCount];
            PoseFrame(f);
        }

        // ---- 9. stand on both feet
        // The lower foot defines the floor. The other one often ends up a hand's width above it although the dancer stands on
        // both: seen from a camera that looks down, the foot further away sits higher in the image, and BlazePose keeps that
        // offset while squeezing the real distance in depth. How large that false height can get follows from the camera tilt
        // found above and from how far apart two feet can stand. So a second foot that is no higher than that and does not
        // travel relative to the other foot is taken to be standing. The gap is closed from both sides: the hips come down by
        // up to half of it (the low leg swings outwards, keeping its knee angle) and the high leg stretches by the rest.
        // A foot that travels (a step, a kick) or is clearly raised is left alone.
        float unit = CharacterLegLength / 0.82f;        // thresholds below are metres on a character with 0.82 m legs
        footDiagnostics = new float[frameCount][];
        if (settings.plantFeet && settings.groundFeet)
        {
            float falseHeight = Mathf.Tan(Mathf.Abs(report.cameraTiltDeg) * Mathf.Deg2Rad) * 1.1f * CharacterLegLength;
            float fullBelow = Mathf.Max(0.05f * unit, falseHeight), noneAbove = Mathf.Max(0.12f * unit, 1.5f * falseHeight);
            int ankleL = slotNode[(int)footSlot[0]], ankleR = slotNode[(int)footSlot[1]];
            int span = Mathf.Max(1, Mathf.RoundToInt(0.13f * fps));     // speed over a quarter of a second, so that jitter does not count as travel

            var lowPoint = new Vector3[2][];
            lowPoint[0] = new Vector3[frameCount];
            lowPoint[1] = new Vector3[frameCount];
            var gap = new float[frameCount];            // height of the higher foot above the lower one
            var highSide = new int[frameCount];
            var pull = new float[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                for (int side = 0; side < 2; side++) lowPoint[side][f] = heel[side][f].y <= ball[side][f].y ? heel[side][f] : ball[side][f];
                highSide[f] = lowPoint[0][f].y >= lowPoint[1][f].y ? 0 : 1;
                gap[f] = Mathf.Abs(lowPoint[0][f].y - lowPoint[1][f].y);
            }
            for (int f = 0; f < frameCount; f++)
            {
                // The ankles are compared (not the contact points, which hop between heel and ball on a flat foot).
                int a = Mathf.Max(0, f - span), b = Mathf.Min(frameCount - 1, f + span);
                Vector3 change = (jointPositions[b][ankleR] - jointPositions[b][ankleL]) - (jointPositions[a][ankleR] - jointPositions[a][ankleL]);
                float speed = change.magnitude * fps / Mathf.Max(1, b - a);
                // Feet that both stand still wander by up to half a metre per second against each other in the rebuilt pose
                // (the depth of a leg is the weakest part of the data); a real step or kick is clearly faster.
                float still = 1f - BlazeMath.Ramp(0.6f * unit, 1.3f * unit, speed);
                float plausible = 1f - BlazeMath.Ramp(fullBelow, noneAbove, gap[f]);
                pull[f] = still * plausible;
                footDiagnostics[f] = new[]
                {
                    gap[f], speed, 0f, pull[f], 0f,
                    jointPositions[f][ankleL].y, heel[0][f].y, ball[0][f].y, jointPositions[f][ankleR].y, heel[1][f].y, ball[1][f].y,
                };
            }            var pullSmooth = new float[frameCount];
            BlazePoseMotionFilter.GaussianSmooth(pull, pullSmooth, 0.1f * fps);

            for (int f = 0; f < frameCount; f++)
            {
                float close = gap[f] * pullSmooth[f];
                footDiagnostics[f][4] = close;
                if (close < 0.001f * unit) continue;
                if (close > 0.01f * unit) report.plantedFootFrames++;
                report.maxPlantDropCm = Mathf.Max(report.maxPlantDropCm, close * 100f);

                int high = highSide[f], low = 1 - high;
                // A leg that stands upright cannot take its half by swinging: the foot would have to slide a hand's width for
                // every centimetre, in a direction that is not defined (it used to jump from frame to frame). The more upright
                // the low leg, the more of the gap the high leg takes by stretching.
                Vector3 lowChord = jointPositions[f][slotNode[(int)footSlot[low]]] - jointPositions[f][slotNode[(int)upperLegSlot[low]]];
                float lean = new Vector2(lowChord.x, lowChord.z).magnitude / Mathf.Max(lowChord.magnitude, 1e-4f);
                float lowShare = 0.5f * BlazeMath.Ramp(0.15f, 0.4f, lean);
                for (int pass = 0; pass < 2; pass++)
                {
                    int side = pass == 0 ? high : low;
                    int hipNode = slotNode[(int)upperLegSlot[side]], kneeNode = slotNode[(int)lowerLegSlot[side]], ankleNode = slotNode[(int)footSlot[side]];
                    Vector3 hip = jointPositions[f][hipNode], knee = jointPositions[f][kneeNode], ankle = jointPositions[f][ankleNode];
                    float upper = (knee - hip).magnitude, lower = (ankle - knee).magnitude;
                    Vector3 target;
                    if (side == high)
                    {
                        // stretch: same spot on the floor plan, ankle straight down
                        target = ankle + Vector3.down * ((1f - lowShare) * close);
                    }
                    else
                    {
                        if (lowShare * close < 1e-5f * unit) continue;
                        // swing: same leg length, ankle higher relative to the hips, so the foot slides outwards on the floor
                        Vector3 chord = ankle - hip;
                        float reach = chord.magnitude;
                        float height = Mathf.Clamp(chord.y + lowShare * close, -reach, reach);
                        Vector3 flat = BlazeMath.SafeNormalize(new Vector3(chord.x, 0f, chord.z), Vector3.right);
                        target = hip + flat * Mathf.Sqrt(Mathf.Max(0f, reach * reach - height * height)) + Vector3.up * height;
                    }

                    // two-bone reach, knee kept on the side it is on
                    Vector3 toTarget = target - hip;
                    float longest = (upper + lower) * 0.9995f;
                    float before = Mathf.Min((ankle - hip).magnitude, longest), wanted = toTarget.magnitude;
                    if (wanted > before)
                    {
                        // A knee snaps straight over the last centimetre of reach (20 degrees in one frame): the leg runs out
                        // of length gradually instead, and the foot may stay a little short of the floor.
                        float room = longest - before;
                        wanted = room > 1e-5f ? before + room * (1f - Mathf.Exp(-(wanted - before) / room)) : before;
                    }
                    float distance = Mathf.Clamp(wanted, Mathf.Abs(upper - lower) + 1e-4f, longest);
                    Vector3 along = BlazeMath.SafeNormalize(toTarget, Vector3.down);
                    Vector3 hinge = delta[(int)upperLegSlot[side]][f] * legNormal0[side];
                    Vector3 bend = BlazeMath.Orthogonal(knee - hip, along);
                    if (bend.sqrMagnitude < 1e-8f) bend = Vector3.Cross(along, hinge);
                    bend = BlazeMath.SafeNormalize(bend, Vector3.forward);
                    float cosine = Mathf.Clamp((upper * upper + distance * distance - lower * lower) / (2f * upper * distance), -1f, 1f);
                    float sine = Mathf.Sqrt(1f - cosine * cosine);
                    Vector3 newKnee = hip + upper * (cosine * along + sine * bend);
                    Vector3 thigh = (newKnee - hip).normalized;
                    Vector3 shin = BlazeMath.SafeNormalize(hip + along * distance - newKnee, thigh);
                    // The knee axis turns with the leg (never re-read from a nearly straight knee, where it is noise).
                    hinge = Quaternion.FromToRotation(BlazeMath.SafeNormalize(ankle - hip, along), along) * hinge;
                    delta[(int)upperLegSlot[side]][f] = BlazeMath.Normalize(BlazeMath.Look(thigh, hinge) * legUpRestInverse[side]);
                    delta[(int)lowerLegSlot[side]][f] = BlazeMath.Normalize(BlazeMath.Look(shin, hinge) * legLowRestInverse[side]);
                }
                PoseFrame(f);
            }
        }
        var hipsHeight = new float[frameCount];
        if (settings.groundFeet)
        {
            var needed = new float[frameCount];
            for (int f = 0; f < frameCount; f++) needed[f] = -lowestSole[f];
            BlazePoseMotionFilter.GaussianSmooth(needed, hipsHeight, 0.067f * fps);
            // Smoothing may leave the hips a little too low for a moment: lift them back by the (smoothed) shortfall.
            var shortfall = new float[frameCount];
            int reach = Mathf.Max(1, Mathf.RoundToInt(0.067f * fps));
            for (int f = 0; f < frameCount; f++)
            {
                float worst = 0f;
                for (int i = Mathf.Max(0, f - reach); i <= Mathf.Min(frameCount - 1, f + reach); i++) worst = Mathf.Max(worst, needed[i] - hipsHeight[i]);
                shortfall[f] = worst;
            }
            var lift = new float[frameCount];
            BlazePoseMotionFilter.GaussianSmooth(shortfall, lift, 0.05f * fps);
            for (int f = 0; f < frameCount; f++) hipsHeight[f] += lift[f];
        }
        else
        {
            for (int f = 0; f < frameCount; f++) hipsHeight[f] = restHipsHeight;
        }

        // ---- 10. sideways travel: whichever foot is planted stays where it is, so the hips move over it
        rootTravel = new Vector3[frameCount];
        if (settings.recoverRootMotion && settings.groundFeet)
        {
            var contact = new Vector3[2][]; var plant = new float[2][];
            for (int side = 0; side < 2; side++)
            {
                contact[side] = new Vector3[frameCount];
                plant[side] = new float[frameCount];
                for (int f = 0; f < frameCount; f++)
                {
                    float heelHeight = heel[side][f].y - lowestSole[f], ballHeight = ball[side][f].y - lowestSole[f];
                    float footLowest = Mathf.Min(heelHeight, ballHeight);
                    float heelWeight = Mathf.Exp(-(heelHeight - footLowest) / (0.02f * unit)), ballWeight = Mathf.Exp(-(ballHeight - footLowest) / (0.02f * unit));
                    contact[side][f] = (heel[side][f] * heelWeight + ball[side][f] * ballWeight) / (heelWeight + ballWeight);
                    plant[side][f] = 1f - BlazeMath.Ramp(0.015f * unit, 0.05f * unit, footLowest);
                }
            }
            var travelX = new float[frameCount]; var travelZ = new float[frameCount];
            Vector3 velocity = Vector3.zero;
            for (int f = 1; f < frameCount; f++)
            {
                Vector3 sum = Vector3.zero;
                float total = 0f;
                for (int side = 0; side < 2; side++)
                {
                    float weight = Mathf.Min(plant[side][f], plant[side][f - 1]);
                    sum -= weight * (contact[side][f] - contact[side][f - 1]);
                    total += weight;
                }
                velocity = total > 0.05f ? sum / total : velocity * 0.85f;
                travelX[f] = travelX[f - 1] + velocity.x;
                travelZ[f] = travelZ[f - 1] + velocity.z;
            }
            if (settings.rootDriftSeconds > 0.01f)
            {
                var trendX = new float[frameCount]; var trendZ = new float[frameCount];
                BlazePoseMotionFilter.GaussianSmooth(travelX, trendX, settings.rootDriftSeconds * fps);
                BlazePoseMotionFilter.GaussianSmooth(travelZ, trendZ, settings.rootDriftSeconds * fps);
                for (int f = 0; f < frameCount; f++) { travelX[f] -= trendX[f]; travelZ[f] -= trendZ[f]; }
            }
            var smoothX = new float[frameCount]; var smoothZ = new float[frameCount];
            BlazePoseMotionFilter.GaussianSmooth(travelX, smoothX, 0.1f * fps);
            BlazePoseMotionFilter.GaussianSmooth(travelZ, smoothZ, 0.1f * fps);
            for (int f = 0; f < frameCount; f++) rootTravel[f] = new Vector3(smoothX[f], 0f, smoothZ[f]);
        }

        // ---- 11. store the clip
        hipsPositions = new Vector3[frameCount];
        localRotations = new Quaternion[frameCount][];
        for (int f = 0; f < frameCount; f++)
        {
            hipsPositions[f] = new Vector3(rootTravel[f].x, floorLocalY + settings.floorOffset + hipsHeight[f], rootTravel[f].z);
            for (int i = 0; i < nodeCount; i++) jointPositions[f][i] += hipsPositions[f];
            localRotations[f] = new Quaternion[slotCount];
            for (int s = 0; s < slotCount; s++)
            {
                int nodeIndex = slotNode[s];
                if (nodeIndex < 0) { localRotations[f][s] = Quaternion.identity; continue; }
                Node node = nodes[nodeIndex];
                Quaternion local = node.parent < 0
                    ? nodeRotations[f][nodeIndex]
                    : Quaternion.Inverse(nodeRotations[f][node.parent]) * nodeRotations[f][nodeIndex];
                if (f > 0 && Quaternion.Dot(local, localRotations[f - 1][s]) < 0f) local = new Quaternion(-local.x, -local.y, -local.z, -local.w);
                localRotations[f][s] = local;
            }
        }

        FrameCount = frameCount;
        Fps = fps;
        IsBaked = true;

        BuildTargets(armUp, armLow, legUp, legLow);
        Measure(report, segment, heel, ball, hipsHeight, nodeRotations);
        LastReport = report;
        return true;
    }

    static float Percentile(List<float> values, float q)
    {
        if (values.Count == 0) return 0f;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted[Mathf.Clamp(Mathf.RoundToInt(q * (sorted.Length - 1)), 0, sorted.Length - 1)];
    }

    // BlazePose "world" coordinates are aligned with the camera. When the camera looks down a little, everything is pitched:
    // the floor slopes (the foot nearer the camera sits lower) and an upright dancer seems to lean towards the camera.
    // Both feet are on the floor most of the time, so the height difference between them, as a function of their depth
    // difference, is the slope of the floor. A robust fit (frames with a lifted foot are outliers) gives the tilt in degrees.
    static float EstimateCameraTilt(Vector3[][] points)
    {
        int n = points.Length;
        var depth = new double[n];
        var height = new double[n];
        var weight = new double[n];
        var residual = new double[n];
        for (int f = 0; f < n; f++)
        {
            Vector3[] p = points[f];
            Vector3 left = (p[LAnkle] + p[LHeel] + p[LToe]) / 3f, right = (p[RAnkle] + p[RHeel] + p[RToe]) / 3f;
            depth[f] = right.z - left.z;
            height[f] = right.y - left.y;
            weight[f] = 1.0;
        }

        double slope = 0, spread = 0;
        for (int iteration = 0; iteration < 10; iteration++)
        {
            double numerator = 0, denominator = 0, total = 0;
            for (int f = 0; f < n; f++)
            {
                numerator += weight[f] * depth[f] * height[f];
                denominator += weight[f] * depth[f] * depth[f];
                total += weight[f];
            }
            if (denominator < 1e-9 || total < 1e-9) return 0f;
            slope = numerator / denominator;
            spread = Math.Sqrt(denominator / total);
            for (int f = 0; f < n; f++) residual[f] = Math.Abs(height[f] - slope * depth[f]);
            var sorted = (double[])residual.Clone();
            Array.Sort(sorted);
            double scale = 1.4826 * sorted[n / 2] + 1e-6;
            for (int f = 0; f < n; f++)
            {
                double r = residual[f] / (2.0 * scale);
                weight[f] = 1.0 / (1.0 + r * r);
            }
        }

        if (spread < 0.03)
        {
            // The feet never differ in depth, so the floor cannot be read from them. An upright dancer still leans by the tilt.
            var lean = new float[n];
            for (int f = 0; f < n; f++)
            {
                Vector3 torso = 0.5f * (points[f][LShoulder] + points[f][RShoulder]) - 0.5f * (points[f][LHip] + points[f][RHip]);
                lean[f] = Mathf.Atan2(torso.z, torso.y) * Mathf.Rad2Deg;
            }
            Array.Sort(lean);
            return Mathf.Clamp(lean[n / 2], -20f, 20f);
        }
        return Mathf.Clamp((float)(Math.Atan(-slope) * 180.0 / Math.PI), -20f, 20f);
    }

    // Depth recovery. Across the image (x, y) a BlazePose limb is measured well; along the camera axis (z) it is not, and a
    // limb that points towards or away from the camera comes out both too short and too flat. Its real length is what it
    // shows when it lies across the image: the top of its image-plane length over the clip. Whenever the image-plane length
    // is clearly shorter than that, the missing length must be along z, so z is grown towards sqrt(L^2 - xy^2) - never shrunk.
    // Returns the reference lengths in cm: upper arm, forearm, thigh, shin.
    // Slow motion for one arm (see LimbCue.slowDown). Inside the cue the arm - elbow, wrist and knuckles relative to the
    // shoulder - is replayed on a clock of its own: slow through the move, and correspondingly quick through the nearly
    // still moments before and after, so that it leaves and rejoins the video exactly at the ends of the cue. The body
    // keeps the video's timing.
    static void ApplyLimbTiming(Vector3[][] points, float fps, List<LimbCue> cues)
    {
        if (cues == null) return;
        int n = points.Length;
        foreach (LimbCue cue in cues)
        {
            if (cue == null || !cue.Valid(fps) || cue.slowDown <= 1.001f) continue;
            float start = cue.startSeconds * fps, end = cue.endSeconds * fps;
            float m0 = cue.moveStartSeconds * fps, m1 = cue.moveEndSeconds * fps;
            float first, last;
            cue.PlayedMove(fps, out first, out last);
            if (!(first > start && last > first && end > last)) continue;

            // how far ahead (+) or behind (-) of the video the arm's own clock runs at each frame
            var shift = new float[n];
            for (int f = 0; f < n; f++)
            {
                if (f <= start || f >= end) continue;
                float source;
                if (f < first) source = Mathf.Lerp(start, m0, (f - start) / (first - start));
                else if (f <= last) source = Mathf.Lerp(m0, m1, (f - first) / (last - first));
                else source = Mathf.Lerp(m1, end, (f - last) / (end - last));
                shift[f] = source - f;
            }
            var smooth = new float[n];
            BlazePoseMotionFilter.GaussianSmooth(shift, smooth, 1.5f);

            int side = cue.limb == CueLimb.LeftArm ? 0 : 1;
            int shoulder = side == 0 ? LShoulder : RShoulder;
            int[] chain = side == 0 ? new[] { LElbow, LWrist, LPinky, LIndex, 21 } : new[] { RElbow, RWrist, RPinky, RIndex, 22 };   // 21 / 22: thumbs
            var relative = new Vector3[n][];
            for (int f = 0; f < n; f++)
            {
                relative[f] = new Vector3[chain.Length];
                for (int k = 0; k < chain.Length; k++) relative[f][k] = points[f][chain[k]] - points[f][shoulder];
            }
            for (int f = 0; f < n; f++)
            {
                if (Mathf.Abs(smooth[f]) < 1e-3f) continue;
                float source = Mathf.Clamp(f + smooth[f], 0f, n - 1);
                int i1 = Mathf.Min((int)source, n - 1), i2 = Mathf.Min(i1 + 1, n - 1), i0 = Mathf.Max(i1 - 1, 0), i3 = Mathf.Min(i2 + 1, n - 1);
                float t = source - i1;
                for (int k = 0; k < chain.Length; k++)
                    points[f][chain[k]] = points[f][shoulder] + BlazeMath.Cubic(relative[i0][k], relative[i1][k], relative[i2][k], relative[i3][k], t);
            }
        }
    }

    // Arm touch-ups by time (see LimbCue). Works on the upper arm and forearm vectors while they are still in the camera's
    // frame, where z is the depth axis.
    static void ApplyLimbCues(Vector3[][] segment, float fps, List<LimbCue> cues)
    {
        if (cues == null) return;
        int n = segment[0].Length;
        foreach (LimbCue cue in cues)
        {
            if (cue == null || !cue.Valid(fps)) continue;
            int side = cue.limb == CueLimb.LeftArm ? 0 : 1;
            float blend = Mathf.Max(1f, cue.blendSeconds * fps);
            float first, last;
            cue.PlayedMove(fps, out first, out last);
            for (int part = 0; part < 2; part++)
            {
                int s = part * 2 + side;       // 0 / 1 upper arms, 2 / 3 forearms
                Vector3[] track = segment[s];
                var result = (Vector3[])track.Clone();
                for (int f = 0; f < n; f++)
                {
                    float weight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(first - blend, first, f))
                        * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(last, last + blend, f)));
                    if (weight <= 0f) continue;
                    Vector3 perFrame = 0.5f * (track[Mathf.Min(n - 1, f + 1)] - track[Mathf.Max(0, f - 1)]);
                    Vector3 v = track[f] + cue.leadFrames * weight * perFrame;
                    v.z *= Mathf.Lerp(1f, cue.depthScale, weight);
                    result[f] = v;
                }
                segment[s] = result;
            }
        }
    }

    static float[] RecoverDepth(Vector3[][] segment, float[][] visibility, float[] facing, float fps, float amount)
    {
        int frameCount = segment[0].Length;
        var lengths = new float[4];
        var added = new float[frameCount];
        var smoothed = new float[frameCount];
        for (int pair = 0; pair < 4; pair++)
        {
            float reference = 0f;
            for (int side = 0; side < 2; side++)
            {
                int s = pair * 2 + side;
                int a = SegmentLandmarks[s, 0], b = SegmentLandmarks[s, 1];
                var planar = new List<float>();
                for (int f = 0; f < frameCount; f++)
                {
                    if (visibility != null && Mathf.Min(visibility[f][a], visibility[f][b]) < 0.6f) continue;
                    Vector3 v = segment[s][f];
                    planar.Add(Mathf.Sqrt(v.x * v.x + v.y * v.y));
                }
                if (planar.Count < 20)
                {
                    planar.Clear();
                    for (int f = 0; f < frameCount; f++) planar.Add(Mathf.Sqrt(segment[s][f].x * segment[s][f].x + segment[s][f].y * segment[s][f].y));
                }
                reference += 0.5f * Percentile(planar, 0.96f);
            }
            lengths[pair] = reference * 100f;
            if (amount <= 0.001f || reference < 0.01f) continue;

            for (int side = 0; side < 2; side++)
            {
                int s = pair * 2 + side;
                float sign = 1f;
                for (int f = 0; f < frameCount; f++)
                {
                    Vector3 v = segment[s][f];
                    float ratio = Mathf.Sqrt(v.x * v.x + v.y * v.y) / reference;
                    float weight = amount * BlazeMath.Ramp(0.95f, 0.80f, ratio);
                    float wanted = weight * reference * Mathf.Sqrt(Mathf.Max(0f, 1f - ratio * ratio));
                    if (Mathf.Abs(v.z) > 0.02f) sign = Mathf.Sign(v.z);
                    else if (pair == 2) sign = facing[f] >= 0f ? 1f : -1f;      // a thigh leaves the image plane knee-first
                    else if (pair == 3) sign = facing[f] >= 0f ? -1f : 1f;      // a shin leaves it ankle-back
                    // arms: keep the side they were on last
                    added[f] = wanted > Mathf.Abs(v.z) ? sign * wanted - v.z : 0f;
                }
                BlazePoseMotionFilter.GaussianSmooth(added, smoothed, 0.067f * fps);
                for (int f = 0; f < frameCount; f++) segment[s][f].z += smoothed[f];
            }
        }
        return lengths;
    }

    // 0..1 per frame: 1 while both landmarks have been out of the camera's sight for a while. A stretch counts when the
    // visibility stays under one half for a third of a second or longer; shorter dips are not worth hiding an arm for, and a
    // brief reappearance inside a stretch does not interrupt it. The edges are softened so the arm glides in and out.
    static float[] HiddenStretches(float[][] visibility, int a, int b, float fps)
    {
        int n = visibility.Length;
        var seen = new float[n];
        var smooth = new float[n];
        for (int f = 0; f < n; f++) seen[f] = Mathf.Min(visibility[f][a], visibility[f][b]);
        BlazePoseMotionFilter.GaussianSmooth(seen, smooth, 0.067f * fps);

        var hidden = new bool[n];
        for (int f = 0; f < n; f++) hidden[f] = smooth[f] < 0.5f;
        int briefly = Mathf.Max(1, Mathf.RoundToInt(0.2f * fps)), least = Mathf.Max(2, Mathf.RoundToInt(0.33f * fps));
        for (int pass = 0; pass < 2; pass++)
        {
            // pass 0 fills short visible gaps between hidden frames, pass 1 drops hidden stretches that are too short
            bool target = pass == 0 ? false : true;
            int limit = pass == 0 ? briefly : least - 1;
            int start = 0;
            while (start < n)
            {
                if (hidden[start] != target) { start++; continue; }
                int end = start;
                while (end + 1 < n && hidden[end + 1] == target) end++;
                bool inside = pass == 1 || (start > 0 && end < n - 1);
                if (inside && end - start + 1 <= limit)
                {
                    for (int f = start; f <= end; f++) hidden[f] = !target;
                }
                start = end + 1;
            }
        }

        // BlazePose's visibility lags behind the picture: it only starts to sink when the arm disappears and only starts to
        // climb when the arm is back, and needs a third of a second to cross one half either way (meanwhile the arm is
        // already being guessed, or is already back). Each stretch is therefore moved to where the visibility left its
        // plateau: it starts where the fall began and ends where the climb began.
        int reach = Mathf.Max(1, Mathf.RoundToInt(0.67f * fps));
        var moved = new bool[n];
        int at = 0;
        while (at < n)
        {
            if (!hidden[at]) { at++; continue; }
            int end = at;
            while (end + 1 < n && hidden[end + 1]) end++;

            int from = Mathf.Max(0, at - reach);
            float peak = 0f;
            for (int f = from; f <= at; f++) peak = Mathf.Max(peak, smooth[f]);
            int first = at;
            while (first > from && smooth[first - 1] < peak - 0.03f) first--;

            float trough = 1f;
            for (int f = Mathf.Max(at, end - reach); f <= end; f++) trough = Mathf.Min(trough, smooth[f]);
            int last = end;
            while (last > first + least - 1 && smooth[last] > trough + 0.03f) last--;

            for (int f = first; f <= last; f++) moved[f] = true;
            at = end + 1;
        }
        hidden = moved;

        var mask = new float[n];
        var result = new float[n];
        for (int f = 0; f < n; f++) mask[f] = hidden[f] ? 1f : 0f;
        BlazePoseMotionFilter.GaussianSmooth(mask, result, 0.12f * fps);
        return result;
    }

    // Twist angle of a limb: trust the measured bend plane while the joint is clearly bent, otherwise glide
    // between the neighbouring trustworthy values.
    static float[] SmoothTwist(float[] phi, float[] confidence, float fps, float limit)
    {
        // A joint cannot roll further than 'limit' either way, so a measurement beyond it is wrong rather than a full turn:
        // it is cut off before it can drag its neighbours along.
        int n = phi.Length;
        var held = new float[n];
        float last = 0f;
        for (int t = 0; t < n; t++)
        {
            if (confidence[t] > 0.05f) last = Mathf.Clamp(BlazeMath.WrapDegrees(phi[t]), -limit, limit);
            held[t] = last;
        }
        var fill = new float[n];
        BlazePoseMotionFilter.GaussianSmooth(held, fill, 0.27f * fps, confidence);
        var mixed = new float[n];
        for (int t = 0; t < n; t++) mixed[t] = Mathf.Lerp(fill[t], held[t], Mathf.Clamp01(confidence[t]));
        var result = new float[n];
        BlazePoseMotionFilter.GaussianSmooth(mixed, result, 0.067f * fps);
        for (int t = 0; t < n; t++) result[t] = Mathf.Clamp(result[t], -limit, limit);
        return result;
    }

    void ForwardKinematics(Quaternion[] slotDelta, Vector3 hipsPosition, Quaternion[] rotations, Vector3[] positions)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            Node node = nodes[i];
            if (node.slot >= 0) rotations[i] = BlazeMath.Normalize(slotDelta[node.slot] * node.restRootRot);
            else rotations[i] = node.parent < 0 ? node.restRootRot : BlazeMath.Normalize(rotations[node.parent] * node.restRelRot);
            positions[i] = node.parent < 0 ? hipsPosition : positions[node.parent] + rotations[node.parent] * node.restRelPos;
        }
    }

    // Where the dancer's joints lie when the dancer's segment directions are laid out with the character's bone lengths.
    void BuildTargets(Vector3[][] armUp, Vector3[][] armLow, Vector3[][] legUp, Vector3[][] legLow)
    {
        targetJoints = new Vector3[FrameCount][];
        int hipLNode = slotNode[(int)Slot.LUpperLeg], hipRNode = slotNode[(int)Slot.RUpperLeg];
        for (int f = 0; f < FrameCount; f++)
        {
            Vector3[] p = landmarks[f];
            var t = new Vector3[TargetNames.Length];
            Vector3 hipCentre = 0.5f * (jointPositions[f][hipLNode] + jointPositions[f][hipRNode]);
            Vector3 xHip = BlazeMath.SafeNormalize(p[RHip] - p[LHip], Vector3.right);
            Vector3 xShoulder = BlazeMath.SafeNormalize(p[RShoulder] - p[LShoulder], xHip);
            Vector3 torsoUp = BlazeMath.SafeNormalize(0.5f * (p[LShoulder] + p[RShoulder]), Vector3.up);
            Vector3 shoulderCentre = hipCentre + torsoUp * torsoLength;
            for (int side = 0; side < 2; side++)
            {
                float sign = side == 0 ? -1f : 1f;
                t[0 + side] = shoulderCentre + sign * 0.5f * shoulderWidth * xShoulder;
                t[2 + side] = t[0 + side] + armUp[side][f] * upperArmLength[side];
                t[4 + side] = t[2 + side] + armLow[side][f] * foreArmLength[side];
                t[6 + side] = hipCentre + sign * 0.5f * hipWidth * xHip;
                t[8 + side] = t[6 + side] + legUp[side][f] * thighLength[side];
                t[10 + side] = t[8 + side] + legLow[side][f] * shinLength[side];
            }
            targetJoints[f] = t;
        }
    }

    void Measure(Report report, Vector3[][] segment, Vector3[][] heel, Vector3[][] ball, float[] hipsHeight, Quaternion[][] nodeRotations)
    {
        // ---- segment directions
        string[] names = { "L upper arm", "R upper arm", "L forearm", "R forearm", "L thigh", "R thigh", "L shin", "R shin", "torso", "shoulder line", "hip line" };
        int segments = names.Length;
        var errors = new float[segments][];
        var rawSum = new double[segments];
        var depthSum = new double[segments];
        for (int s = 0; s < segments; s++) errors[s] = new float[FrameCount];
        for (int f = 0; f < FrameCount; f++)
        {
            Vector3[] joints = jointPositions[f];
            for (int s = 0; s < SegmentCount; s++)
            {
                int a = SegmentLandmarks[s, 0], b = SegmentLandmarks[s, 1];
                Vector3 character = joints[slotNode[(int)SegmentSlots[s, 1]]] - joints[slotNode[(int)SegmentSlots[s, 0]]];
                errors[s][f] = Vector3.Angle(character, segment[s][f]);
                rawSum[s] += Vector3.Angle(character, rawLandmarks[f][b] - rawLandmarks[f][a]);
                depthSum[s] += Vector3.Angle(segment[s][f], landmarks[f][b] - landmarks[f][a]);
            }
            Vector3 hipL = joints[slotNode[(int)Slot.LUpperLeg]], hipR = joints[slotNode[(int)Slot.RUpperLeg]];
            Vector3 shoulderL = joints[slotNode[(int)Slot.LUpperArm]], shoulderR = joints[slotNode[(int)Slot.RUpperArm]];
            Vector3 torso = 0.5f * (shoulderL + shoulderR) - 0.5f * (hipL + hipR);
            errors[8][f] = Vector3.Angle(torso, 0.5f * (landmarks[f][LShoulder] + landmarks[f][RShoulder]));
            errors[9][f] = Vector3.Angle(shoulderR - shoulderL, landmarks[f][RShoulder] - landmarks[f][LShoulder]);
            errors[10][f] = Vector3.Angle(hipR - hipL, landmarks[f][RHip] - landmarks[f][LHip]);
            rawSum[8] += Vector3.Angle(torso, 0.5f * (rawLandmarks[f][LShoulder] + rawLandmarks[f][RShoulder]));
            rawSum[9] += Vector3.Angle(shoulderR - shoulderL, rawLandmarks[f][RShoulder] - rawLandmarks[f][LShoulder]);
            rawSum[10] += Vector3.Angle(hipR - hipL, rawLandmarks[f][RHip] - rawLandmarks[f][LHip]);
        }
        report.segmentNames = names;
        report.segmentMeanDeg = new float[segments];
        report.segmentP95Deg = new float[segments];
        report.segmentRawMeanDeg = new float[segments];
        report.segmentDepthMeanDeg = new float[segments];
        double all = 0, allRaw = 0;
        for (int s = 0; s < segments; s++)
        {
            double sum = 0;
            for (int f = 0; f < FrameCount; f++) sum += errors[s][f];
            report.segmentMeanDeg[s] = (float)(sum / FrameCount);
            Array.Sort(errors[s]);
            report.segmentP95Deg[s] = errors[s][Mathf.Min(FrameCount - 1, (int)(FrameCount * 0.95f))];
            report.segmentRawMeanDeg[s] = (float)(rawSum[s] / FrameCount);
            report.segmentDepthMeanDeg[s] = (float)(depthSum[s] / FrameCount);
            all += report.segmentMeanDeg[s];
            allRaw += report.segmentRawMeanDeg[s];
        }
        report.meanDirectionErrorDeg = (float)(all / segments);
        report.meanRawDirectionErrorDeg = (float)(allRaw / segments);

        // ---- joint positions against the proportion-normalised dancer
        int targets = TargetNames.Length;
        report.jointNames = TargetNames;
        report.jointMeanCm = new float[targets];
        report.jointP95Cm = new float[targets];
        double jointAll = 0;
        var distances = new float[FrameCount];
        for (int k = 0; k < targets; k++)
        {
            double sum = 0;
            int nodeIndex = slotNode[(int)TargetSlots[k]];
            for (int f = 0; f < FrameCount; f++)
            {
                distances[f] = (jointPositions[f][nodeIndex] - targetJoints[f][k]).magnitude * 100f;
                sum += distances[f];
            }
            report.jointMeanCm[k] = (float)(sum / FrameCount);
            Array.Sort(distances);
            report.jointP95Cm[k] = distances[Mathf.Min(FrameCount - 1, (int)(FrameCount * 0.95f))];
            jointAll += report.jointMeanCm[k];
        }
        report.meanJointErrorCm = (float)(jointAll / targets);

        // ---- floor contact
        float deepest = 0f;
        double soleSum = 0;
        float left = float.MaxValue, right = float.MinValue;
        for (int f = 0; f < FrameCount; f++)
        {
            float lowest = float.MaxValue;
            for (int side = 0; side < 2; side++)
                lowest = Mathf.Min(lowest, Mathf.Min(heel[side][f].y, ball[side][f].y));
            float height = lowest + hipsHeight[f];       // above the floor
            deepest = Mathf.Max(deepest, -height);
            soleSum += height;
            left = Mathf.Min(left, rootTravel[f].x);
            right = Mathf.Max(right, rootTravel[f].x);
        }
        report.maxFootPenetrationCm = deepest * 100f;
        report.meanLowestSoleCm = (float)(soleSum / FrameCount) * 100f;
        report.rootTravelCm = (right - left) * 100f;

        // ---- smoothness: mean second difference per frame
        report.wristAccelCm = 0.5f * (MeanAcceleration(Slot.LHand) + MeanAcceleration(Slot.RHand));
        report.ankleAccelCm = 0.5f * (MeanAcceleration(Slot.LFoot) + MeanAcceleration(Slot.RFoot));
        int headNode = slotNode[(int)Slot.Head];
        double headSum = 0;
        for (int f = 2; f < FrameCount; f++)
        {
            Quaternion a = Quaternion.Inverse(nodeRotations[f - 2][headNode]) * nodeRotations[f - 1][headNode];
            Quaternion b = Quaternion.Inverse(nodeRotations[f - 1][headNode]) * nodeRotations[f][headNode];
            headSum += Quaternion.Angle(a, b);
        }
        report.headAccelDeg = FrameCount > 2 ? (float)(headSum / (FrameCount - 2)) : 0f;

        float top = 0f;
        for (int i = 0; i < nodes.Count; i++) top = Mathf.Max(top, nodes[i].restRootPos.y);
        report.characterHeightM = top;

        int slots = (int)Slot.Count;
        report.boneNames = new string[slots];
        report.boneMaxStepDeg = new float[slots];
        report.boneMaxStepFrame = new int[slots];
        report.boneStepAround = new string[slots];
        report.bonePopDeg = new float[slots];
        report.bonePopFrame = new int[slots];
        for (int s = 0; s < slots; s++)
        {
            report.boneNames[s] = SlotBone[s].ToString();
            if (slotNode[s] < 0) continue;
            for (int f = 1; f < FrameCount; f++)
            {
                float step = Quaternion.Angle(localRotations[f - 1][s], localRotations[f][s]);
                if (step > report.boneMaxStepDeg[s])
                {
                    report.boneMaxStepDeg[s] = step;
                    report.boneMaxStepFrame[s] = f;
                }
            }
            // a pop: one step that stands out above both of its neighbours (a fast move rises and falls over several frames)
            for (int f = 2; f < FrameCount - 1; f++)
            {
                float step = Quaternion.Angle(localRotations[f - 1][s], localRotations[f][s]);
                float calm = Mathf.Max(Quaternion.Angle(localRotations[f - 2][s], localRotations[f - 1][s]), Quaternion.Angle(localRotations[f][s], localRotations[f + 1][s]));
                if (step - calm > report.bonePopDeg[s])
                {
                    report.bonePopDeg[s] = step - calm;
                    report.bonePopFrame[s] = f;
                }
            }
            // the same bone three frames before and after: a pop is one tall step between calm neighbours, a fast move is a hill
            var around = new System.Text.StringBuilder();
            int centre = report.boneMaxStepFrame[s];
            for (int f = centre - 3; f <= centre + 3; f++)
            {
                if (f < 1 || f >= FrameCount) continue;
                around.Append(Quaternion.Angle(localRotations[f - 1][s], localRotations[f][s]).ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
                around.Append(f == centre + 3 ? "" : " ");
            }
            report.boneStepAround[s] = around.ToString();
        }
    }

    float MeanAcceleration(Slot slot)
    {
        int nodeIndex = slotNode[(int)slot];
        double sum = 0;
        for (int f = 2; f < FrameCount; f++)
            sum += (jointPositions[f][nodeIndex] - 2f * jointPositions[f - 1][nodeIndex] + jointPositions[f - 2][nodeIndex]).magnitude;
        return FrameCount > 2 ? (float)(sum / (FrameCount - 2)) * 100f : 0f;
    }

    // ================================================================== playback

    void Bracket(float frame, out int i0, out int i1, out int i2, out int i3, out float t)
    {
        frame = Mathf.Clamp(frame, 0f, FrameCount - 1);
        i1 = Mathf.Min((int)frame, FrameCount - 1);
        i2 = Mathf.Min(i1 + 1, FrameCount - 1);
        i0 = Mathf.Max(i1 - 1, 0);
        i3 = Mathf.Min(i2 + 1, FrameCount - 1);
        t = frame - i1;
    }

    /// <summary>Poses the character at a (fractional) frame of the clip.</summary>
    public void Apply(float frame)
    {
        if (!IsBaked || root == null) return;
        int i0, i1, i2, i3;
        float t;
        Bracket(frame, out i0, out i1, out i2, out i3, out t);

        Vector3 hipsPosition = BlazeMath.Cubic(hipsPositions[i0], hipsPositions[i1], hipsPositions[i2], hipsPositions[i3], t);
        for (int s = 0; s < (int)Slot.Count; s++)
        {
            int nodeIndex = slotNode[s];
            if (nodeIndex < 0) continue;
            Node node = nodes[nodeIndex];
            if (node.transform == null) continue;
            Quaternion rotation = BlazeMath.Cubic(localRotations[i0][s], localRotations[i1][s], localRotations[i2][s], localRotations[i3][s], t);
            if (node.parent < 0) node.transform.SetPositionAndRotation(root.TransformPoint(hipsPosition), root.rotation * rotation);
            else node.transform.localRotation = rotation;
        }
    }

    /// <summary>Cleaned (or stored) landmark relative to the middle of the dancer's hips, in BlazePose metres.</summary>
    public Vector3 GetLandmark(float frame, int landmark, bool cleaned)
    {
        if (!IsBaked) return Vector3.zero;
        int i0, i1, i2, i3;
        float t;
        Bracket(frame, out i0, out i1, out i2, out i3, out t);
        Vector3[][] source = cleaned ? landmarks : rawLandmarks;
        return Vector3.Lerp(source[i1][landmark], source[i2][landmark], t);
    }

    /// <summary>Height of the dancer's hips above the dancer's lowest foot point, in BlazePose metres.</summary>
    public float GetSourceHipHeight(float frame)
    {
        if (!IsBaked) return 0f;
        int i0, i1, i2, i3;
        float t;
        Bracket(frame, out i0, out i1, out i2, out i3, out t);
        return Mathf.Lerp(sourceHipHeight[i1], sourceHipHeight[i2], t);
    }

    /// <summary>Rebuilt sideways travel of the hips in root space.</summary>
    public Vector3 GetRootTravel(float frame)
    {
        if (!IsBaked) return Vector3.zero;
        int i0, i1, i2, i3;
        float t;
        Bracket(frame, out i0, out i1, out i2, out i3, out t);
        return Vector3.Lerp(rootTravel[i1], rootTravel[i2], t);
    }

    /// <summary>Target joint (see TargetNames) in root space.</summary>
    public Vector3 GetTargetJoint(float frame, int target)
    {
        if (!IsBaked) return Vector3.zero;
        int i0, i1, i2, i3;
        float t;
        Bracket(frame, out i0, out i1, out i2, out i3, out t);
        return Vector3.Lerp(targetJoints[i1][target], targetJoints[i2][target], t);
    }

    /// <summary>Baked position of a Humanoid bone at a whole frame, in root space.</summary>
    public bool TryGetJoint(int frame, HumanBodyBones bone, out Vector3 position)
    {
        position = Vector3.zero;
        if (!IsBaked || animator == null) return false;
        Transform t = animator.GetBoneTransform(bone);
        if (t == null) return false;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].transform == t)
            {
                position = jointPositions[Mathf.Clamp(frame, 0, FrameCount - 1)][i];
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Floor-contact numbers of one frame, in centimetres of the character: gap between the two soles before levelling, how fast
    /// the feet move relative to each other (cm/s), the pull (0..1) and the part of the gap that was closed.
    /// </summary>
    public string DescribeFeet(int frame)
    {
        if (!IsBaked || footDiagnostics == null) return "";
        float[] d = footDiagnostics[Mathf.Clamp(frame, 0, FrameCount - 1)];
        if (d == null) return "frame " + frame + ": levelling off";
        return string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "frame {0}: gap {1:F1} cm, relative speed {2:F0} cm/s, pull {4:F2}, closed {5:F1} cm"
            + " | below hips (cm): L ankle {6:F1} heel {7:F1} ball {8:F1} | R ankle {9:F1} heel {10:F1} ball {11:F1}",
            frame, d[0] * 100f, d[1] * 100f, d[2] * 100f, d[3], d[4] * 100f,
            -d[5] * 100f, -d[6] * 100f, -d[7] * 100f, -d[8] * 100f, -d[9] * 100f, -d[10] * 100f);
    }

    /// <summary>Median length of a landmark segment over the clip, in BlazePose metres.</summary>
    public float MedianSourceLength(int a, int b)
    {
        if (landmarks == null) return 0f;
        var lengths = new float[landmarks.Length];
        for (int f = 0; f < lengths.Length; f++) lengths[f] = (landmarks[f][a] - landmarks[f][b]).magnitude;
        Array.Sort(lengths);
        return lengths.Length > 0 ? lengths[lengths.Length / 2] : 0f;
    }

    /// <summary>Character segment lengths that correspond to hip-knee-ankle and hips-to-shoulders (root space metres).</summary>
    public float CharacterLegLength { get { return 0.5f * (thighLength[0] + shinLength[0] + thighLength[1] + shinLength[1]); } }
    public float CharacterTorsoLength { get { return torsoLength; } }
}
