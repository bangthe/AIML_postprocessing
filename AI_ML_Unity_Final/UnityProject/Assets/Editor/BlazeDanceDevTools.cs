using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Editor-side helpers for the BlazePose dance visualization (menu: Tools > BlazePose Dance).
/// Everything is written to "<project>/Logs/BlazeDance" so the numbers and images can be used outside Unity.
///
///   Write Matching Report        how closely the character follows the dancer (needs Play mode)
///   Compare Original vs Improved  runs both retargeting methods over the whole clip and compares them
///   Dev/Capture Frames           renders chosen clip frames to PNG files (driven by capture_request.txt)
/// </summary>
public static class BlazeDanceDevTools
{
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string OutputDirectory
    {
        get
        {
            string directory = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Logs", "BlazeDance");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    static string F(Vector3 v)
    {
        return string.Format(C, "({0:F4}, {1:F4}, {2:F4})", v.x, v.y, v.z);
    }

    static BlazeDataExtraction FindDriver(bool needPlayMode)
    {
        if (needPlayMode && !Application.isPlaying)
        {
            Debug.LogWarning("[BlazeDance] Enter Play mode first.");
            return null;
        }
        // With several drivers in the scene (Improved and Original side by side) the selected one wins, then the Improved one.
        BlazeDataExtraction driver = Selection.activeGameObject != null ? Selection.activeGameObject.GetComponent<BlazeDataExtraction>() : null;
        if (driver == null)
        {
            foreach (BlazeDataExtraction candidate in Object.FindObjectsByType<BlazeDataExtraction>(FindObjectsInactive.Exclude))
                if (driver == null || candidate.retargetMode == BlazeDataExtraction.RetargetMode.Improved) driver = candidate;
        }
        if (driver == null) Debug.LogWarning("[BlazeDance] No BlazeDataExtraction component in the open scene.");
        return driver;
    }

    static void Done(string name, string text)
    {
        string path = Path.Combine(OutputDirectory, name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        Debug.Log("[BlazeDance] Wrote " + path);
    }

    // ------------------------------------------------------------------ matching report

    [MenuItem("Tools/BlazePose Dance/Write Matching Report")]
    public static void WriteMatchingReport()
    {
        BlazeDataExtraction driver = FindDriver(true);
        if (driver == null) return;
        if (!driver.solver.IsBaked)
        {
            Debug.LogWarning("[BlazeDance] Nothing is playing in Improved mode yet.");
            Done("matching_report.txt", "not baked\n");
            return;
        }
        Done("matching_report.txt", DescribeReport(driver));
    }

    static string DescribeReport(BlazeDataExtraction driver)
    {
        BlazePoseHumanoidSolver.Report r = driver.solver.LastReport;
        var sb = new StringBuilder();
        string file = driver._BlazeMotionData != null ? Path.GetFileName(driver._BlazeMotionData.loadedFilePath) : "-";
        sb.AppendLine("BlazePose -> Humanoid matching report");
        sb.AppendLine(string.Format(C, "clip: {0}   frames: {1}   fps: {2:F1}   character height: {3:F2} m", file, r.frames, r.fps, r.characterHeightM));
        sb.AppendLine(string.Format(C, "smoothing: enabled={0} strength={1:F2} depth x{2:F2} spikes={3} adaptive={4} visibility={5}",
            driver.smoothing.enabled, driver.smoothing.strength, driver.smoothing.depthMultiplier, driver.smoothing.removeSpikes,
            driver.smoothing.adaptive, driver.smoothing.useVisibility));
        sb.AppendLine(string.Format(C, "retargeting: rotationSmoothing={0:F2} pelvisPitchFollow={1:F2} head={2} hands={3} rootMotion={4}",
            driver.retargeting.rotationSmoothing, driver.retargeting.pelvisPitchFollow, driver.retargeting.solveHead,
            driver.retargeting.solveHands, driver.retargeting.recoverRootMotion));
        sb.AppendLine();
        sb.AppendLine("Segment direction: angle between a character segment and the dancer's segment (degrees)");
        sb.AppendLine("  'aimed' = the direction the solver aimed for (cleaned landmarks + depth recovery)");
        sb.AppendLine("  segment          mean vs aimed   p95   mean vs CSV as stored   turned by depth recovery");
        for (int i = 0; i < r.segmentNames.Length; i++)
            sb.AppendLine(string.Format(C, "  {0,-15} {1,8:F2}     {2,6:F2}  {3,12:F2}  {4,18:F2}", r.segmentNames[i], r.segmentMeanDeg[i], r.segmentP95Deg[i],
                r.segmentRawMeanDeg[i], r.segmentDepthMeanDeg[i]));
        sb.AppendLine(string.Format(C, "  {0,-15} {1,8:F2}             {2,12:F2}", "ALL", r.meanDirectionErrorDeg, r.meanRawDirectionErrorDeg));
        if (r.limbLengthsCm != null && r.limbLengthsCm.Length == 4)
            sb.AppendLine(string.Format(C, "  dancer limb lengths used by depth recovery (cm): upper arm {0:F1}, forearm {1:F1}, thigh {2:F1}, shin {3:F1}   (depthRecovery={4:F2})",
                r.limbLengthsCm[0], r.limbLengthsCm[1], r.limbLengthsCm[2], r.limbLengthsCm[3], driver.retargeting.depthRecovery));
        sb.AppendLine();
        sb.AppendLine("Joint position: character joint vs the dancer's joint laid out with the character's bone lengths (cm)");
        sb.AppendLine("  joint            mean    p95");
        for (int i = 0; i < r.jointNames.Length; i++)
            sb.AppendLine(string.Format(C, "  {0,-15} {1,5:F2}  {2,5:F2}", r.jointNames[i], r.jointMeanCm[i], r.jointP95Cm[i]));
        sb.AppendLine(string.Format(C, "  {0,-15} {1,5:F2}", "ALL", r.meanJointErrorCm));
        sb.AppendLine();
        sb.AppendLine(string.Format(C, "clean-up: {0} front/back mix-up frames mirrored back, {1} half-turned frames bridged (repairFlips={2})",
            r.filter.flippedFrames, r.filter.distrustedFrames, driver.smoothing.repairFlips));
        sb.AppendLine(string.Format(C, "clean-up: {0} limb-segment frames put back on the right side in depth (repairLimbDepth={1})",
            r.filter.limbFlipFrames, driver.smoothing.repairLimbDepth));
        sb.AppendLine(string.Format(C, "hidden arms: {0} arm frames folded out of sight behind the body (tuckHiddenArms={1})",
            r.hiddenArmFrames, driver.retargeting.tuckHiddenArms));
        sb.AppendLine(string.Format(C, "clean-up: {0} glitch frames bridged, {1} spikes removed, points moved {2:F2} cm mean / {3:F2} cm p95",
            r.filter.glitchFrames, r.filter.spikeSamples, r.filter.meanShiftCm, r.filter.p95ShiftCm));
        sb.AppendLine(string.Format(C, "floor: deepest sole {0:F2} cm below, lowest sole {1:F2} cm above on average, hips travel {2:F1} cm sideways",
            r.maxFootPenetrationCm, r.meanLowestSoleCm, r.rootTravelCm));
        sb.AppendLine(string.Format(C, "second foot planted in {0} frames (lowered by up to {1:F1} cm)   (plantFeet={2})",
            r.plantedFootFrames, r.maxPlantDropCm, driver.retargeting.plantFeet));
        sb.AppendLine(string.Format(C, "smoothness (mean change of velocity per frame): wrists {0:F3} cm, ankles {1:F3} cm, head {2:F3} deg",
            r.wristAccelCm, r.ankleAccelCm, r.headAccelDeg));
        sb.AppendLine(string.Format(C, "head pitch offset taken from the clip: {0:F2} deg", r.headPitchBiasDeg));
        sb.AppendLine(string.Format(C, "flat foot: the dancer's ankle stands {0:F1} cm above the toes", r.footFlatDropCm));
        sb.AppendLine(string.Format(C, "camera tilt against gravity found in the clip and removed: {0:F2} deg (levelFloor={1})", r.cameraTiltDeg, driver.retargeting.levelFloor));
        if (r.boneNames != null)
        {
            sb.AppendLine();
            sb.AppendLine("Largest turn of each bone between two neighbouring frames (degrees, at frame) - a pop would stand out here");
            var order = new List<int>();
            for (int i = 0; i < r.boneNames.Length; i++) order.Add(i);
            order.Sort((a, b) => r.boneMaxStepDeg[b].CompareTo(r.boneMaxStepDeg[a]));
            foreach (int i in order)
                sb.AppendLine(string.Format(C, "  {0,-15} {1,6:F2}  @ {2,-4}  frames around it: {3,-22}  largest step above both neighbours: {4,5:F1} @ {5}",
                    r.boneNames[i], r.boneMaxStepDeg[i], r.boneMaxStepFrame[i], r.boneStepAround != null ? r.boneStepAround[i] : "",
                    r.bonePopDeg != null ? r.bonePopDeg[i] : 0f, r.bonePopFrame != null ? r.bonePopFrame[i] : 0));
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ original vs improved

    static readonly HumanBodyBones[] TrackedBones =
    {
        HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot, HumanBodyBones.Head,
        HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm, HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.Hips,
    };
    static readonly HumanBodyBones[,] SegmentBones =
    {
        { HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm }, { HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm },
        { HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand }, { HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand },
        { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg }, { HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg },
        { HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot }, { HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot },
        { HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm }, { HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg },
    };
    static readonly int[,] SegmentLandmarks = { { 11, 13 }, { 12, 14 }, { 13, 15 }, { 14, 16 }, { 23, 25 }, { 24, 26 }, { 25, 27 }, { 26, 28 }, { 11, 12 }, { 23, 24 } };
    static readonly string[] SegmentNames = { "L upper arm", "R upper arm", "L forearm", "R forearm", "L thigh", "R thigh", "L shin", "R shin", "shoulder line", "hip line" };

    class Sample
    {
        public Vector3[][] bones;          // [frame][tracked bone] in character space (metres of the character)
        public Quaternion[] head;          // [frame]
        public float[][] segmentError;     // [segment][frame] degrees against the CSV as stored (camera frame)
        public float[][] segmentLevelError; // [segment][frame] degrees against the CSV after the camera tilt is removed
        public float[] lowestFoot;         // [frame] lowest foot / toe joint above the floor (metres of the character)
        public float[] footGap;            // [frame] height difference between the two ankles (metres of the character)
        public Vector3[][] feet;           // [frame][2] ankle joints
        public Vector3[][] joints;         // [frame][DumpBones] in root space, for comparison_frames.csv
        public Quaternion[] hipsRotation;  // [frame] in root space
    }

    // Joints written per frame to comparison_frames.csv (standard motion-quality metrics are computed from it in Python).
    static readonly HumanBodyBones[] DumpBones =
    {
        HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.Neck, HumanBodyBones.Head,
        HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
        HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
        HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes,
        HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, HumanBodyBones.RightToes,
    };

    static void AppendFrames(StringBuilder sb, string mode, Animator animator, Vector3[][] joints, Quaternion[] hips, float floor)
    {
        for (int f = 0; f < joints.Length; f++)
        {
            sb.Append(mode).Append(',').Append(f).Append(',').Append(floor.ToString("R", C));
            for (int i = 0; i < DumpBones.Length; i++)
            {
                if (animator.GetBoneTransform(DumpBones[i]) == null) continue;
                Vector3 p = joints[f][i];
                sb.Append(',').Append(p.x.ToString("R", C)).Append(',').Append(p.y.ToString("R", C)).Append(',').Append(p.z.ToString("R", C));
            }
            Quaternion q = hips[f];
            sb.Append(',').Append(q.x.ToString("R", C)).Append(',').Append(q.y.ToString("R", C)).Append(',').Append(q.z.ToString("R", C)).Append(',').Append(q.w.ToString("R", C));
            sb.AppendLine();
        }
    }

    static Vector3[] JointPositions(Animator animator)
    {
        Transform root = animator.transform;
        var result = new Vector3[DumpBones.Length];
        for (int i = 0; i < DumpBones.Length; i++)
        {
            Transform bone = animator.GetBoneTransform(DumpBones[i]);
            if (bone != null) result[i] = root.InverseTransformPoint(bone.position);
        }
        return result;
    }

    static Quaternion HipsRotation(Animator animator)
    {
        return Quaternion.Inverse(animator.transform.rotation) * animator.GetBoneTransform(HumanBodyBones.Hips).rotation;
    }

    [MenuItem("Tools/BlazePose Dance/Compare Original vs Improved")]
    public static void CompareMethods()
    {
        BlazeDataExtraction driver = FindDriver(true);
        if (driver == null) return;
        if (driver.Character == null) return;
        Animator animator = driver.Character.GetComponentInChildren<Animator>();
        if (animator == null || !animator.isHuman)
        {
            Debug.LogWarning("[BlazeDance] The comparison needs a Humanoid character.");
            return;
        }

        bool wasPlaying = driver.b_play;
        float resume = driver.CurrentFrame;

        // ---- improved: make sure the current settings are baked
        driver.retargetMode = BlazeDataExtraction.RetargetMode.Improved;
        driver.StartPlayback();
        driver.b_play = false;
        if (!driver.solver.IsBaked)
        {
            Done("comparison.txt", "improved bake failed\n");
            return;
        }
        int frameCount = driver.solver.FrameCount;
        Vector3[][] raw = driver._BlazeMotionData.rawPositions;

        // rest pose: the character standing in its T-pose on the floor (reference height of every foot joint)
        driver.solver.RestoreRestPose();
        Vector3[] restJoints = JointPositions(animator);
        Quaternion restHips = HipsRotation(animator);
        Sample improved = Record(driver, animator, frameCount, raw, f => { driver.SetPlayhead(f, true); });

        // ---- original
        Sample original = null;
        if (driver.PrepareOriginalForScrubbing())
        {
            int legacyFrames = Mathf.Min(frameCount, driver._BlazeMotionData.frameDict.Count);
            original = Record(driver, animator, legacyFrames, raw, f => { driver.PoseOriginalFrame(f); });
        }

        // ---- back to improved playback
        driver.retargetMode = BlazeDataExtraction.RetargetMode.Improved;
        driver.StartPlayback();
        driver.SetPlayhead(resume, !wasPlaying);
        driver.b_play = wasPlaying;

        // per-frame joints for the standard metrics (Python: ppt_prep/ablation/standard_metrics.py)
        var frames = new StringBuilder("mode,frame,floor");
        foreach (HumanBodyBones bone in DumpBones)
            if (animator.GetBoneTransform(bone) != null) frames.Append(',').Append(bone).Append("_x,").Append(bone).Append("_y,").Append(bone).Append("_z");
        frames.AppendLine(",hips_qx,hips_qy,hips_qz,hips_qw");
        AppendFrames(frames, "rest", animator, new[] { restJoints }, new[] { restHips }, driver.floorLocalY);
        if (original != null) AppendFrames(frames, "original", animator, original.joints, original.hipsRotation, driver.floorLocalY);
        AppendFrames(frames, "improved", animator, improved.joints, improved.hipsRotation, driver.floorLocalY);
        Done("comparison_frames.csv", frames.ToString());

        var sb = new StringBuilder();
        sb.AppendLine("Original vs Improved retargeting, measured on the posed character over the whole clip");
        sb.AppendLine("clip: " + Path.GetFileName(driver._BlazeMotionData.loadedFilePath) + "   frames: " + frameCount);
        sb.AppendLine("lengths are in centimetres at the character's own size (root scale removed)");
        sb.AppendLine();
        sb.AppendLine(string.Format(C, "{0,-44} {1,10} {2,10}", "", "Original", "Improved"));
        Row(sb, "wrist jitter: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 0, 1));
        Row(sb, "wrist jitter: mean jerk (cm/frame^3)", original, improved, s => MeanJerk(s, 0, 1));
        Row(sb, "ankle jitter: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 2, 3));
        Row(sb, "ankle jitter: mean jerk (cm/frame^3)", original, improved, s => MeanJerk(s, 2, 3));
        Row(sb, "elbow jitter: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 5, 6));
        Row(sb, "knee jitter: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 7, 8));
        Row(sb, "head position: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 4, 4));
        Row(sb, "head rotation: mean accel (deg/frame^2)", original, improved, HeadAccel);
        Row(sb, "hips: mean accel (cm/frame^2)", original, improved, s => MeanAccel(s, 9, 9));
        Row(sb, "feet: lowest foot joint, mean height (cm)", original, improved, s => Mean(s.lowestFoot) * 100f);
        Row(sb, "feet: lowest foot joint, std of height (cm)", original, improved, s => Std(s.lowestFoot) * 100f);
        Row(sb, "feet: ankle height difference, median (cm)", original, improved, s => Median(s.footGap) * 100f);
        Row(sb, "feet: slide of the steadier foot (cm/frame)", original, improved, FootSlide);
        sb.AppendLine();
        sb.AppendLine("segment direction error against the CSV exactly as stored, i.e. in the camera's frame (degrees, mean)");
        sb.AppendLine("(Improved turns away from it on purpose: glitch removal, smoothing, depth recovery and the camera tilt)");
        for (int i = 0; i < SegmentNames.Length; i++)
        {
            int index = i;
            Row(sb, "  " + SegmentNames[i], original, improved, s => Mean(s.segmentError[index]));
        }
        sb.AppendLine();
        sb.AppendLine(string.Format(C, "segment direction error against the CSV with the camera tilt of {0:F1} deg removed (degrees, mean)",
            driver.solver.LastReport != null ? driver.solver.LastReport.cameraTiltDeg : 0f));
        for (int i = 0; i < SegmentNames.Length; i++)
        {
            int index = i;
            Row(sb, "  " + SegmentNames[i], original, improved, s => Mean(s.segmentLevelError[index]));
        }
        Done("comparison.txt", sb.ToString());
    }

    static void Row(StringBuilder sb, string label, Sample original, Sample improved, Func<Sample, float> measure)
    {
        string a = original != null ? measure(original).ToString("F3", C) : "-";
        sb.AppendLine(string.Format(C, "{0,-44} {1,10} {2,10}", label, a, measure(improved).ToString("F3", C)));
    }

    static Sample Record(BlazeDataExtraction driver, Animator animator, int frameCount, Vector3[][] raw, Action<int> pose)
    {
        Transform root = animator.transform;
        var sample = new Sample
        {
            bones = new Vector3[frameCount][], head = new Quaternion[frameCount], lowestFoot = new float[frameCount],
            footGap = new float[frameCount], feet = new Vector3[frameCount][],
            joints = new Vector3[frameCount][], hipsRotation = new Quaternion[frameCount],
            segmentError = new float[SegmentNames.Length][], segmentLevelError = new float[SegmentNames.Length][],
        };
        for (int s = 0; s < SegmentNames.Length; s++)
        {
            sample.segmentError[s] = new float[frameCount];
            sample.segmentLevelError[s] = new float[frameCount];
        }
        Quaternion level = driver.solver.IsBaked ? driver.solver.GravityRotation : Quaternion.identity;

        var tracked = new Transform[TrackedBones.Length];
        for (int i = 0; i < tracked.Length; i++) tracked[i] = animator.GetBoneTransform(TrackedBones[i]);
        Transform[] footJoints =
        {
            animator.GetBoneTransform(HumanBodyBones.LeftFoot), animator.GetBoneTransform(HumanBodyBones.RightFoot),
            animator.GetBoneTransform(HumanBodyBones.LeftToes), animator.GetBoneTransform(HumanBodyBones.RightToes),
        };
        float floor = driver.floorLocalY;

        for (int f = 0; f < frameCount; f++)
        {
            pose(f);
            sample.bones[f] = new Vector3[tracked.Length];
            for (int i = 0; i < tracked.Length; i++) sample.bones[f][i] = root.InverseTransformPoint(tracked[i].position);
            sample.head[f] = Quaternion.Inverse(root.rotation) * tracked[4].rotation;
            sample.feet[f] = new[] { root.InverseTransformPoint(footJoints[0].position), root.InverseTransformPoint(footJoints[1].position) };
            sample.joints[f] = JointPositions(animator);
            sample.hipsRotation[f] = HipsRotation(animator);

            float lowest = float.MaxValue;
            foreach (Transform joint in footJoints)
                if (joint != null) lowest = Mathf.Min(lowest, root.InverseTransformPoint(joint.position).y);
            sample.lowestFoot[f] = lowest - floor;
            sample.footGap[f] = Mathf.Abs(sample.feet[f][0].y - sample.feet[f][1].y);

            for (int s = 0; s < SegmentNames.Length; s++)
            {
                Vector3 character = root.InverseTransformDirection(
                    animator.GetBoneTransform(SegmentBones[s, 1]).position - animator.GetBoneTransform(SegmentBones[s, 0]).position);
                Vector3 a = raw[f][SegmentLandmarks[s, 0]], b = raw[f][SegmentLandmarks[s, 1]];
                Vector3 dancer = new Vector3(-(b.x - a.x), b.y - a.y, -(b.z - a.z));     // same axis convention as ConvertBlazeToUnity
                sample.segmentError[s][f] = Vector3.Angle(character, dancer);
                sample.segmentLevelError[s][f] = Vector3.Angle(character, level * dancer);
            }
        }
        return sample;
    }

    static float MeanAccel(Sample s, int first, int second)
    {
        double sum = 0;
        int count = 0;
        foreach (int bone in new[] { first, second })
        {
            for (int f = 2; f < s.bones.Length; f++)
            {
                sum += (s.bones[f][bone] - 2f * s.bones[f - 1][bone] + s.bones[f - 2][bone]).magnitude;
                count++;
            }
        }
        return count > 0 ? (float)(sum / count) * 100f : 0f;
    }

    static float MeanJerk(Sample s, int first, int second)
    {
        double sum = 0;
        int count = 0;
        foreach (int bone in new[] { first, second })
        {
            for (int f = 3; f < s.bones.Length; f++)
            {
                sum += (s.bones[f][bone] - 3f * s.bones[f - 1][bone] + 3f * s.bones[f - 2][bone] - s.bones[f - 3][bone]).magnitude;
                count++;
            }
        }
        return count > 0 ? (float)(sum / count) * 100f : 0f;
    }

    static float HeadAccel(Sample s)
    {
        double sum = 0;
        for (int f = 2; f < s.head.Length; f++)
        {
            Quaternion a = Quaternion.Inverse(s.head[f - 2]) * s.head[f - 1];
            Quaternion b = Quaternion.Inverse(s.head[f - 1]) * s.head[f];
            sum += Quaternion.Angle(a, b);
        }
        return s.head.Length > 2 ? (float)(sum / (s.head.Length - 2)) : 0f;
    }

    // Horizontal speed of the slower ankle: while the dancer stands, at least one foot should not move at all.
    static float FootSlide(Sample s)
    {
        double sum = 0;
        for (int f = 1; f < s.feet.Length; f++)
        {
            float slowest = float.MaxValue;
            for (int side = 0; side < 2; side++)
            {
                Vector3 step = s.feet[f][side] - s.feet[f - 1][side];
                step.y = 0f;
                slowest = Mathf.Min(slowest, step.magnitude);
            }
            sum += slowest;
        }
        return s.feet.Length > 1 ? (float)(sum / (s.feet.Length - 1)) * 100f : 0f;
    }

    static float Mean(float[] values)
    {
        double sum = 0;
        foreach (float v in values) sum += v;
        return values.Length > 0 ? (float)(sum / values.Length) : 0f;
    }

    static float Median(float[] values)
    {
        if (values.Length == 0) return 0f;
        var sorted = (float[])values.Clone();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }

    static float Std(float[] values)
    {
        float mean = Mean(values);
        double sum = 0;
        foreach (float v in values) sum += (v - mean) * (v - mean);
        return values.Length > 0 ? Mathf.Sqrt((float)(sum / values.Length)) : 0f;
    }

    // ------------------------------------------------------------------ frame capture

    static Dictionary<string, string> ReadRequest(string name)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(OutputDirectory, name);
        if (!File.Exists(path)) return result;
        foreach (string line in File.ReadAllLines(path))
        {
            int split = line.IndexOf('=');
            if (split <= 0 || line.TrimStart().StartsWith("#")) continue;
            result[line.Substring(0, split).Trim()] = line.Substring(split + 1).Trim();
        }
        return result;
    }

    static bool TryVector(Dictionary<string, string> request, string key, out Vector3 value)
    {
        value = Vector3.zero;
        string text;
        if (!request.TryGetValue(key, out text)) return false;
        string[] parts = text.Split(',');
        if (parts.Length != 3) return false;
        value = new Vector3(float.Parse(parts[0], C), float.Parse(parts[1], C), float.Parse(parts[2], C));
        return true;
    }

    /// <summary>
    /// Renders clip frames to PNG. Reads Logs/BlazeDance/capture_request.txt (key=value lines):
    ///   frames=0,30,60        clip frames to render
    ///   out=C:/some/folder    output folder (default Logs/BlazeDance/captures)
    ///   prefix=improved       file name prefix
    ///   mode=improved|original
    ///   csv=file.csv          switch to another CSV of the loaded folder first
    ///   width=540 height=960  image size
    ///   camPos=x,y,z camLook=x,y,z fov=40   optional camera placement (default: the scene's Main Camera)
    ///   skeleton=0|1 markers=0|1 figure=hidden|beside|overlay info: what to show
    /// </summary>
    [MenuItem("Tools/BlazePose Dance/Dev/Capture Frames")]
    public static void CaptureFrames()
    {
        var log = new StringBuilder();
        try
        {
            BlazeDataExtraction driver = FindDriver(true);
            if (driver == null) { Done("capture_done.txt", "error: play mode / driver missing\n"); return; }
            Dictionary<string, string> request = ReadRequest("capture_request.txt");

            string value;
            int width = request.TryGetValue("width", out value) ? int.Parse(value, C) : 540;
            int height = request.TryGetValue("height", out value) ? int.Parse(value, C) : 960;
            string outDir = request.TryGetValue("out", out value) ? value : Path.Combine(OutputDirectory, "captures");
            string prefix = request.TryGetValue("prefix", out value) ? value : "frame";
            bool original = request.TryGetValue("mode", out value) && value.ToLowerInvariant().StartsWith("orig");
            Directory.CreateDirectory(outDir);

            var frames = new List<int>();
            if (request.TryGetValue("frames", out value))
                foreach (string part in value.Split(',')) if (part.Trim().Length > 0) frames.Add(int.Parse(part.Trim(), C));

            // what to show
            bool previousSkeleton = driver.Character != null && driver.Character.DrawSkeleton;
            bool previousMarkers = driver.showTargetMarkers;
            BlazeDataExtraction.LandmarkFigure previousFigure = driver.landmarkFigure;
            BlazeDataExtraction.RetargetMode previousMode = driver.retargetMode;
            bool wasPlaying = driver.b_play;
            float resume = driver.CurrentFrame;
            if (request.TryGetValue("skeleton", out value) && driver.Character != null) driver.Character.DrawSkeleton = value == "1";
            if (request.TryGetValue("markers", out value)) driver.showTargetMarkers = value == "1";
            if (request.TryGetValue("figure", out value))
                driver.landmarkFigure = (BlazeDataExtraction.LandmarkFigure)Enum.Parse(typeof(BlazeDataExtraction.LandmarkFigure), value, true);
            if (request.TryGetValue("csv", out value) && !driver.SelectCsv(value)) log.AppendLine("csv not found: " + value);

            bool ready;
            if (original)
            {
                ready = driver.PrepareOriginalForScrubbing();
            }
            else
            {
                driver.retargetMode = BlazeDataExtraction.RetargetMode.Improved;
                driver.StartPlayback();
                driver.b_play = false;
                ready = driver.solver.IsBaked;
            }
            if (!ready) { Done("capture_done.txt", "error: clip not ready\n" + log); return; }

            // camera
            Camera main = Camera.main;
            var cameraObject = new GameObject("BlazeDanceCaptureCamera");
            cameraObject.hideFlags = HideFlags.HideAndDontSave;
            Camera camera = cameraObject.AddComponent<Camera>();
            if (main != null) camera.CopyFrom(main);
            camera.enabled = false;
            Vector3 vector;
            if (TryVector(request, "camPos", out vector)) camera.transform.position = vector;
            if (TryVector(request, "camLook", out vector)) camera.transform.LookAt(vector);
            if (request.TryGetValue("fov", out value)) camera.fieldOfView = float.Parse(value, C);

            var target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
            target.antiAliasing = 4;
            var image = new Texture2D(width, height, TextureFormat.RGB24, false);
            camera.targetTexture = target;
            camera.aspect = width / (float)height;

            // Skinned meshes normally update once per player-loop frame; here several poses are rendered inside one call.
            SkinnedMeshRenderer[] skins = Object.FindObjectsByType<SkinnedMeshRenderer>(FindObjectsInactive.Exclude);
            var previousRecalculate = new bool[skins.Length];
            for (int i = 0; i < skins.Length; i++)
            {
                previousRecalculate[i] = skins[i].forceMatrixRecalculationPerRender;
                skins[i].forceMatrixRecalculationPerRender = true;
            }

            RenderTexture previousActive = RenderTexture.active;
            foreach (int frame in frames)
            {
                if (original) driver.PoseOriginalFrame(frame);
                else driver.SetPlayhead(frame, true);
                camera.Render();
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                image.Apply();
                string path = Path.Combine(outDir, string.Format(C, "{0}_{1:D4}.png", prefix, frame));
                File.WriteAllBytes(path, image.EncodeToPNG());
                log.AppendLine(path);
            }
            RenderTexture.active = previousActive;

            for (int i = 0; i < skins.Length; i++) skins[i].forceMatrixRecalculationPerRender = previousRecalculate[i];
            camera.targetTexture = null;
            Object.DestroyImmediate(cameraObject);
            target.Release();
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(image);

            // put the scene back the way it was
            if (driver.Character != null) driver.Character.DrawSkeleton = previousSkeleton;
            driver.showTargetMarkers = previousMarkers;
            driver.landmarkFigure = previousFigure;
            if (request.ContainsKey("restore") && request["restore"] == "0")
            {
                driver.b_play = false;
            }
            else
            {
                driver.retargetMode = previousMode;
                driver.StartPlayback();
                if (driver.retargetMode == BlazeDataExtraction.RetargetMode.Improved) driver.SetPlayhead(resume, !wasPlaying);
                driver.b_play = wasPlaying;
            }
            Done("capture_done.txt", "ok " + frames.Count + "\n" + log);
        }
        catch (Exception e)
        {
            Done("capture_done.txt", "error: " + e + "\n" + log);
        }
    }

    // ------------------------------------------------------------------ floor contact

    /// <summary>Writes the floor-contact numbers of every frame (or of the frames listed in capture_request.txt) to feet.txt.</summary>
    [MenuItem("Tools/BlazePose Dance/Dev/Dump Floor Contact")]
    public static void DumpFloorContact()
    {
        BlazeDataExtraction driver = FindDriver(true);
        if (driver == null || !driver.solver.IsBaked) { Done("feet.txt", "not baked\n"); return; }
        var sb = new StringBuilder();
        Dictionary<string, string> request = ReadRequest("capture_request.txt");
        string value;
        if (request.TryGetValue("feetFrames", out value))
        {
            foreach (string part in value.Split(','))
                if (part.Trim().Length > 0) sb.AppendLine(driver.solver.DescribeFeet(int.Parse(part.Trim(), C)));
        }
        else
        {
            for (int f = 0; f < driver.solver.FrameCount; f++) sb.AppendLine(driver.solver.DescribeFeet(f));
        }
        Done("feet.txt", sb.ToString());
    }

    /// <summary>Writes the rebuilt hips track (sideways travel and height per frame, metres of the character) to root_track.csv.</summary>
    [MenuItem("Tools/BlazePose Dance/Dev/Dump Root Track")]
    public static void DumpRootTrack()
    {
        BlazeDataExtraction driver = FindDriver(true);
        if (driver == null || !driver.solver.IsBaked) { Done("root_track.csv", "not baked\n"); return; }
        var sb = new StringBuilder();
        HumanBodyBones[] joints =
        {
            HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
            HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
        };
        string[] names = { "l_shoulder", "l_elbow", "l_wrist", "r_shoulder", "r_elbow", "r_wrist" };
        sb.Append("frame,travel_x,travel_z,hips_x,hips_y,hips_z");
        foreach (string name in names) sb.Append("," + name + "_x," + name + "_y," + name + "_z");
        sb.AppendLine();
        for (int f = 0; f < driver.solver.FrameCount; f++)
        {
            Vector3 travel = driver.solver.GetRootTravel(f);
            Vector3 hips;
            driver.solver.TryGetJoint(f, HumanBodyBones.Hips, out hips);
            sb.Append(string.Format(C, "{0},{1:F5},{2:F5},{3:F5},{4:F5},{5:F5}", f, travel.x, travel.z, hips.x, hips.y, hips.z));
            foreach (HumanBodyBones joint in joints)
            {
                Vector3 position;
                driver.solver.TryGetJoint(f, joint, out position);
                sb.Append(string.Format(C, ",{0:F5},{1:F5},{2:F5}", position.x, position.y, position.z));
            }
            sb.AppendLine();
        }
        Done("root_track.csv", sb.ToString());
    }

    // ------------------------------------------------------------------ rig dump

    [MenuItem("Tools/BlazePose Dance/Dev/Dump Humanoid Rig")]
    public static void DumpHumanoidRig()
    {
        var sb = new StringBuilder();
        foreach (Animator animator in Object.FindObjectsByType<Animator>(FindObjectsInactive.Exclude))
        {
            Transform root = animator.transform;
            sb.AppendLine("== " + animator.name + " isHuman=" + animator.isHuman + " controller=" + (animator.runtimeAnimatorController != null)
                + " rootPos=" + F(root.position) + " rootScale=" + F(root.lossyScale) + " humanScale=" + animator.humanScale.ToString("F4", C));
            if (!animator.isHuman) continue;
            for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
            {
                var bone = (HumanBodyBones)i;
                if (i >= (int)HumanBodyBones.LeftThumbProximal && i <= (int)HumanBodyBones.RightLittleDistal
                    && bone != HumanBodyBones.LeftIndexProximal && bone != HumanBodyBones.LeftMiddleProximal && bone != HumanBodyBones.LeftLittleProximal
                    && bone != HumanBodyBones.RightIndexProximal && bone != HumanBodyBones.RightMiddleProximal && bone != HumanBodyBones.RightLittleProximal)
                    continue;
                Transform t = animator.GetBoneTransform(bone);
                if (t == null) { sb.AppendLine(bone + " = <none>"); continue; }
                Vector3 p = root.InverseTransformPoint(t.position);
                Vector3 r = (Quaternion.Inverse(root.rotation) * t.rotation).eulerAngles;
                sb.AppendLine(bone + " -> " + t.name + " posRoot=" + F(p) + " rotRoot=" + F(r) + " localRot=" + F(t.localEulerAngles)
                    + " parent=" + t.parent.name + " kids=" + t.childCount);
            }
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.name.EndsWith("_End") || t.name.EndsWith("4"))
                    sb.AppendLine("leaf " + t.name + " posRoot=" + F(root.InverseTransformPoint(t.position)) + " parent=" + t.parent.name);
            }
            foreach (SkinnedMeshRenderer smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                sb.AppendLine("smr " + smr.name + " boundsMin=" + F(smr.bounds.min) + " boundsMax=" + F(smr.bounds.max) + " bones=" + smr.bones.Length);
        }
        GameObject ground = GameObject.Find("Ground");
        if (ground != null && ground.GetComponent<Renderer>() != null)
            sb.AppendLine("Ground boundsMin=" + F(ground.GetComponent<Renderer>().bounds.min) + " boundsMax=" + F(ground.GetComponent<Renderer>().bounds.max));
        Done("rig_dump.txt", sb.ToString());
    }

    // ------------------------------------------------------------------ data-stage dump

    /// <summary>
    /// Runs only the landmark clean-up (BlazePoseMotionFilter) on the clip of every driver in the scene, with the selected
    /// driver's settings and once more with each step turned off, and writes the hip-centred landmarks to
    /// filtered_landmarks.csv (Unity axes: x = character right, y = up, z = camera depth, metres).
    /// Used to measure the post-processing stage on its own, before any retargeting.
    /// </summary>
    [MenuItem("Tools/BlazePose Dance/Dev/Dump Filtered Landmarks")]
    public static void DumpFilteredLandmarks()
    {
        BlazeDataExtraction driver = FindDriver(true);
        if (driver == null) { Done("filtered_landmarks_done.txt", "no driver" + Environment.NewLine); return; }
        var sb = new StringBuilder();
        sb.AppendLine("source,variant,frame,landmark,x,y,z,visibility");
        var log = new StringBuilder();
        log.AppendLine("settings from " + driver.name);
        foreach (BlazeDataExtraction source in Object.FindObjectsByType<BlazeDataExtraction>(FindObjectsInactive.Exclude))
            if (source._BlazeMotionData != null && source._BlazeMotionData.FrameCount >= 3) DumpFiltered(driver, source, sb, log);
        File.WriteAllText(Path.Combine(OutputDirectory, "filtered_landmarks.csv"), sb.ToString(), new UTF8Encoding(false));
        Done("filtered_landmarks_done.txt", log.ToString());
    }

    static void DumpFiltered(BlazeDataExtraction driver, BlazeDataExtraction source, StringBuilder sb, StringBuilder log)
    {
        BlazePoseDataFile data = source._BlazeMotionData;
        int frames = data.FrameCount;
        var input = new Vector3[frames][];
        for (int f = 0; f < frames; f++)
        {
            input[f] = new Vector3[33];
            for (int j = 0; j < 33; j++) { Vector3 p = data.rawPositions[f][j]; input[f][j] = new Vector3(-p.x, p.y, -p.z); }
            Vector3 centre = 0.5f * (input[f][23] + input[f][24]);
            for (int j = 0; j < 33; j++) input[f][j] -= centre;
        }
        log.AppendLine(source.name + " csv=" + data.loadedFilePath);

        var variants = new List<KeyValuePair<string, BlazePoseMotionFilter.Settings>>();
        Func<Action<BlazePoseMotionFilter.Settings>, BlazePoseMotionFilter.Settings> make = change =>
        {
            var copy = JsonUtility.FromJson<BlazePoseMotionFilter.Settings>(JsonUtility.ToJson(driver.smoothing));
            change(copy);
            return copy;
        };
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("input", make(s => s.enabled = false)));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("full", make(s => { })));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("no_temporal_smoothing", make(s => { s.strength = 0f; s.adaptive = false; })));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("no_outlier_removal", make(s => s.removeSpikes = false)));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("no_flip_repair", make(s => { s.repairFlips = false; s.repairLimbDepth = false; })));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("no_confidence_weight", make(s => s.useVisibility = false)));
        variants.Add(new KeyValuePair<string, BlazePoseMotionFilter.Settings>("no_adaptive", make(s => s.adaptive = false)));

        foreach (var v in variants)
        {
            var report = new BlazePoseMotionFilter.Report();
            float[][] vis;
            Vector3[][] output = BlazePoseMotionFilter.Process(input, data.visibility, driver.dataFps, v.Value, report, out vis);
            for (int f = 0; f < frames; f++)
            {
                Vector3 centre = 0.5f * (output[f][23] + output[f][24]);
                for (int j = 0; j < 33; j++)
                {
                    Vector3 p = output[f][j] - centre;
                    float w = vis != null ? vis[f][j] : 1f;
                    sb.Append(source.name).Append(',').Append(v.Key).Append(',').Append(f).Append(',').Append(j).Append(',')
                      .Append(p.x.ToString("F5", C)).Append(',').Append(p.y.ToString("F5", C)).Append(',').Append(p.z.ToString("F5", C)).Append(',')
                      .Append(w.ToString("F3", C)).AppendLine();
                }
            }
            log.AppendLine(string.Format(C, "  {0}: flipped={1} distrusted={2} limbFlip={3} glitch={4} spikes={5} meanShiftCm={6:F2} p95ShiftCm={7:F2}",
                v.Key, report.flippedFrames, report.distrustedFrames, report.limbFlipFrames, report.glitchFrames, report.spikeSamples, report.meanShiftCm, report.p95ShiftCm));
        }
    }
}
