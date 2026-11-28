using System;
using UnityEngine;

/// <summary>
/// Temporal clean-up of BlazePose landmark tracks before they drive a character.
///
/// The whole clip is known in advance, so everything here looks both backwards and forwards in time
/// (zero phase): the cleaned motion is never late compared with the video.
///
///   0. Front / back mix-ups are undone. For a few frames BlazePose can take the dancer for someone seen from
///      behind: left and right change places and the depth turns inside out. Such frames are mirrored back,
///      and the half-turned frames around them are not trusted. The same can happen to one limb alone: an arm
///      thrust at the camera comes out behind the back. A limb whose depth changes side without ever swinging
///      through the image plane is put back.
///   1. Tracking glitches are removed: a landmark that jumps away and comes straight back within a few
///      frames, and single-axis spikes (Hampel test).
///   2. Every coordinate is smoothed with a local quadratic fit. Samples are weighted by a Gaussian in
///      time and by the squared BlazePose visibility, so occluded frames lean on their reliable neighbours.
///      A quadratic fit keeps the height of fast accents that a moving average would flatten.
///   3. The camera depth axis is the noisiest part of a monocular estimate and gets a wider window.
///   4. While a joint is (almost) still, a wider window is blended in so that poses hold steady;
///      fast moves keep the narrow window and stay sharp.
/// </summary>
public static class BlazePoseMotionFilter
{
    [Serializable]
    public class Settings
    {
        [Tooltip("Turn the whole clean-up stage on or off.")]
        public bool enabled = true;

        [Tooltip("Overall smoothing amount. 0 = only glitch removal, 1 = default windows, 2 = very soft.")]
        [Range(0f, 3f)] public float strength = 1.2f;

        [Tooltip("Extra smoothing along the camera depth axis, where monocular 3D estimates jitter the most.")]
        [Range(1f, 3f)] public float depthMultiplier = 1.5f;

        [Tooltip("Undo frames in which BlazePose took the dancer for someone seen from behind (left and right swapped, depth inside out).")]
        public bool repairFlips = true;

        [Tooltip("Undo frames in which BlazePose put an arm or a leg behind the body instead of in front of it (or the reverse): the limb's depth jumps to the other side although it never swung through.")]
        public bool repairLimbDepth = true;

        [Tooltip("Remove jump-and-return tracking glitches and single-frame spikes before smoothing.")]
        public bool removeSpikes = true;

        [Tooltip("Match the smoothing to the speed: more while a joint is nearly still (steady holds), normal while it moves, least while it is thrown fast (crisp accents).")]
        public bool adaptive = true;

        [Tooltip("Trust low-visibility samples less.")]
        public bool useVisibility = true;
    }

    public class Report
    {
        public int flippedFrames;     // frames mirrored back because left and right had changed places
        public int distrustedFrames;  // half-turned frames next to a mix-up, bridged by their neighbours
        public int limbFlipFrames;    // limb-segment frames whose depth was put back on the other side of the body
        public int glitchFrames;      // landmark frames replaced by the jump-and-return test
        public int spikeSamples;      // single coordinates replaced by the Hampel test
        public float meanShiftCm;     // average distance between input and output
        public float p95ShiftCm;
    }

    const int LandmarkCount = 33;

    // Gaussian sigma in seconds for strength = 1.
    static float BaseSigmaSeconds(int landmark)
    {
        if (landmark <= 10) return 0.100f;                        // face
        if (landmark == 11 || landmark == 12) return 0.073f;      // shoulders
        if (landmark == 13 || landmark == 14) return 0.060f;      // elbows
        if (landmark == 15 || landmark == 16) return 0.057f;      // wrists
        if (landmark >= 17 && landmark <= 22) return 0.087f;      // hand knuckles
        if (landmark == 23 || landmark == 24) return 0.073f;      // hips
        if (landmark >= 25 && landmark <= 28) return 0.067f;      // knees, ankles
        return 0.080f;                                            // heels, toes
    }

    /// <param name="input">[frame][33] positions relative to the middle of the hips; z must be the camera depth axis.</param>
    /// <param name="visibility">[frame][33] BlazePose visibility (may be null).</param>
    /// <param name="cleanedVisibility">The visibility that belongs to the output (left and right exchanged in mirrored frames).</param>
    public static Vector3[][] Process(Vector3[][] input, float[][] visibility, float fps, Settings settings, Report report, out float[][] cleanedVisibility)
    {
        int frameCount = input.Length;
        cleanedVisibility = visibility;
        var output = new Vector3[frameCount][];
        for (int f = 0; f < frameCount; f++) output[f] = new Vector3[LandmarkCount];
        if (report == null) report = new Report();
        report.glitchFrames = 0;
        report.spikeSamples = 0;
        report.flippedFrames = 0;
        report.distrustedFrames = 0;
        report.limbFlipFrames = 0;

        if (settings == null || !settings.enabled || frameCount < 3)
        {
            for (int f = 0; f < frameCount; f++)
                for (int j = 0; j < LandmarkCount; j++) output[f][j] = input[f][j];
            return output;
        }

        // Work on copies: the caller keeps the clip exactly as it was stored.
        Vector3[][] source = input;
        var trust = new float[frameCount];              // of a whole frame
        var depthTrust = new float[LandmarkCount][];    // [landmark][frame] of the depth value only
        for (int f = 0; f < frameCount; f++) trust[f] = 1f;
        for (int j = 0; j < LandmarkCount; j++)
        {
            depthTrust[j] = new float[frameCount];
            for (int f = 0; f < frameCount; f++) depthTrust[j][f] = 1f;
        }
        if (settings.repairFlips || settings.repairLimbDepth)
        {
            source = new Vector3[frameCount][];
            for (int f = 0; f < frameCount; f++) source[f] = (Vector3[])input[f].Clone();
            if (visibility != null)
            {
                cleanedVisibility = new float[frameCount][];
                for (int f = 0; f < frameCount; f++) cleanedVisibility[f] = (float[])visibility[f].Clone();
            }
            if (settings.repairFlips) RepairFlips(source, cleanedVisibility, fps, trust, depthTrust, report);
            if (settings.repairLimbDepth) RepairLimbDepth(source, cleanedVisibility, fps, depthTrust, report);
            visibility = cleanedVisibility;
        }

        var track = new Vector3[frameCount];
        var weight = new float[frameCount];
        var depthWeight = new float[frameCount];
        var axis = new double[frameCount];
        var light = new double[3][];
        var heavy = new double[3][];
        for (int a = 0; a < 3; a++) { light[a] = new double[frameCount]; heavy[a] = new double[frameCount]; }
        var alpha = new float[frameCount];
        var alphaSmooth = new float[frameCount];
        var shifts = new float[frameCount * LandmarkCount];

        for (int j = 0; j < LandmarkCount; j++)
        {
            for (int f = 0; f < frameCount; f++)
            {
                track[f] = source[f][j];
                float v = (settings.useVisibility && visibility != null) ? Mathf.Clamp(visibility[f][j], 0.05f, 1f) : 1f;
                weight[f] = v * v * trust[f];
            }

            if (settings.removeSpikes)
            {
                report.glitchFrames += RemoveJumps(track, weight);
                report.spikeSamples += Hampel(track, weight);
            }

            for (int f = 0; f < frameCount; f++) depthWeight[f] = weight[f] * depthTrust[j][f];

            double sigma = BaseSigmaSeconds(j) * fps * settings.strength;
            if (sigma < 0.2)
            {
                for (int f = 0; f < frameCount; f++) output[f][j] = track[f];
            }
            else
            {
                for (int a = 0; a < 3; a++)
                {
                    for (int f = 0; f < frameCount; f++) axis[f] = track[f][a];
                    double axisSigma = a == 2 ? sigma * settings.depthMultiplier : sigma;
                    float[] axisWeight = a == 2 ? depthWeight : weight;
                    LocalQuadratic(axis, axisWeight, axisSigma, light[a]);
                    if (settings.adaptive) LocalQuadratic(axis, axisWeight, axisSigma * 2.2, heavy[a]);
                }

                if (settings.adaptive)
                {
                    // Speed of the calm version decides how much of the sharp version is used.
                    const float slow = 0.06f;   // m/s: below this the joint is holding a pose
                    const float fast = 0.30f;   // m/s: above this the joint is clearly moving
                    for (int f = 0; f < frameCount; f++)
                    {
                        int a0 = Mathf.Max(0, f - 1), a1 = Mathf.Min(frameCount - 1, f + 1);
                        double dx = heavy[0][a1] - heavy[0][a0], dy = heavy[1][a1] - heavy[1][a0], dz = heavy[2][a1] - heavy[2][a0];
                        float speed = (float)(Math.Sqrt(dx * dx + dy * dy + dz * dz) * fps / Mathf.Max(1, a1 - a0));
                        alpha[f] = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(slow, fast, speed));
                    }
                    GaussianSmooth(alpha, alphaSmooth, 0.07f * fps);
                    for (int f = 0; f < frameCount; f++)
                    {
                        float t = alphaSmooth[f];
                        output[f][j] = new Vector3(
                            (float)(heavy[0][f] + (light[0][f] - heavy[0][f]) * t),
                            (float)(heavy[1][f] + (light[1][f] - heavy[1][f]) * t),
                            (float)(heavy[2][f] + (light[2][f] - heavy[2][f]) * t));
                    }

                    // Accents: while a joint is thrown really fast (a hit, a shot) even the narrow window would spread
                    // the move over extra frames and blunt it. There a window half as wide is used; jitter does not show
                    // at that speed.
                    const float quick = 0.9f;       // m/s: faster than this starts to count as an accent
                    const float quickest = 2.0f;    // m/s: full accent
                    bool accent = false;
                    for (int f = 0; f < frameCount; f++)
                    {
                        int a0 = Mathf.Max(0, f - 1), a1 = Mathf.Min(frameCount - 1, f + 1);
                        float speed = (output[a1][j] - output[a0][j]).magnitude * fps / Mathf.Max(1, a1 - a0);
                        alpha[f] = BlazeMath.Ramp(quick, quickest, speed);
                        if (alpha[f] > 0.01f) accent = true;
                    }
                    if (accent)
                    {
                        GaussianSmooth(alpha, alphaSmooth, 0.05f * fps);
                        for (int a = 0; a < 3; a++)
                        {
                            for (int f = 0; f < frameCount; f++) axis[f] = track[f][a];
                            double axisSigma = Math.Max(0.6, (a == 2 ? sigma * settings.depthMultiplier : sigma) * 0.5);
                            LocalQuadratic(axis, a == 2 ? depthWeight : weight, axisSigma, heavy[a]);
                        }
                        for (int f = 0; f < frameCount; f++)
                        {
                            var sharp = new Vector3((float)heavy[0][f], (float)heavy[1][f], (float)heavy[2][f]);
                            output[f][j] = Vector3.Lerp(output[f][j], sharp, alphaSmooth[f]);
                        }
                    }
                }
                else
                {
                    for (int f = 0; f < frameCount; f++)
                        output[f][j] = new Vector3((float)light[0][f], (float)light[1][f], (float)light[2][f]);
                }
            }

            for (int f = 0; f < frameCount; f++) shifts[f * LandmarkCount + j] = (output[f][j] - source[f][j]).magnitude * 100f;
        }

        double sum = 0;
        for (int i = 0; i < shifts.Length; i++) sum += shifts[i];
        report.meanShiftCm = (float)(sum / Mathf.Max(1, shifts.Length));
        Array.Sort(shifts);
        report.p95ShiftCm = shifts.Length > 0 ? shifts[Mathf.Min(shifts.Length - 1, (int)(shifts.Length * 0.95f))] : 0f;
        return output;
    }

    // Landmarks that exist once on each side of the body.
    static readonly int[,] SidePairs =
    {
        { 1, 4 }, { 2, 5 }, { 3, 6 }, { 7, 8 }, { 9, 10 }, { 11, 12 }, { 13, 14 }, { 15, 16 }, { 17, 18 }, { 19, 20 }, { 21, 22 },
        { 23, 24 }, { 25, 26 }, { 27, 28 }, { 29, 30 }, { 31, 32 },
    };

    // Front / back mix-ups. From one camera a body seen from the front and its depth-mirrored twin seen from behind look
    // the same, and for a few frames BlazePose can pick the wrong one: every left landmark sits where the right one was and
    // the depth is turned inside out. A real turn passes through the profile over many frames; a mix-up reverses the hip and
    // shoulder lines at once and reverses them back shortly after. So a frame whose hip line AND shoulder line point against
    // the usual direction of the frames around it (median over about 0.8 s) is mirrored back: sides exchanged, depth negated.
    // The video-side smoothing of BlazePose leaves a half-turned frame at each end of a mix-up (the body looks squeezed
    // sideways); those are recognised by a collapsed hip or shoulder width and handed to their neighbours. In the mirrored
    // frames themselves only the image-plane coordinates are kept; their depth is bridged from the frames around.
    static void RepairFlips(Vector3[][] p, float[][] visibility, float fps, float[] trust, float[][] depthTrust, Report report)
    {
        int n = p.Length;
        int reach = Mathf.Max(3, Mathf.RoundToInt(0.4f * fps));
        var hip = new Vector3[n];
        var shoulder = new Vector3[n];
        var flipped = new bool[n];

        for (int pass = 0; pass < 3; pass++)
        {
            for (int f = 0; f < n; f++)
            {
                hip[f] = p[f][24] - p[f][23];
                shoulder[f] = p[f][12] - p[f][11];
            }
            Vector3[] hipUsual = MedianOverTime(hip, reach), shoulderUsual = MedianOverTime(shoulder, reach);
            int changed = 0;
            for (int f = 0; f < n; f++)
            {
                if (Vector3.Dot(hip[f], hipUsual[f]) >= 0f || Vector3.Dot(shoulder[f], shoulderUsual[f]) >= 0f) continue;
                Vector3[] q = p[f];
                for (int k = 0; k < SidePairs.GetLength(0); k++)
                {
                    int a = SidePairs[k, 0], b = SidePairs[k, 1];
                    Vector3 swap = q[a]; q[a] = q[b]; q[b] = swap;
                    if (visibility != null)
                    {
                        float v = visibility[f][a]; visibility[f][a] = visibility[f][b]; visibility[f][b] = v;
                    }
                }
                for (int j = 0; j < LandmarkCount; j++) q[j] = new Vector3(q[j].x, q[j].y, -q[j].z);
                flipped[f] = !flipped[f];
                changed++;
            }
            if (changed == 0) break;
        }

        // Half-turned frames: the body is squeezed to well under its usual width.
        var hipWidth = new float[n];
        var shoulderWidth = new float[n];
        for (int f = 0; f < n; f++)
        {
            hipWidth[f] = (p[f][24] - p[f][23]).magnitude;
            shoulderWidth[f] = (p[f][12] - p[f][11]).magnitude;
        }
        float[] hipUsualWidth = MedianOverTime(hipWidth, reach), shoulderUsualWidth = MedianOverTime(shoulderWidth, reach);
        for (int f = 0; f < n; f++)
        {
            bool squeezed = hipWidth[f] < 0.6f * hipUsualWidth[f] || shoulderWidth[f] < 0.6f * shoulderUsualWidth[f];
            bool edge = (f > 0 && flipped[f] != flipped[f - 1]) || (f < n - 1 && flipped[f] != flipped[f + 1]);
            if (squeezed || edge)
            {
                trust[f] = 0.02f;
                report.distrustedFrames++;
            }
            if (flipped[f])
            {
                // Mirrored back, a frame is right across the image; its depth (which way the feet and forearms point) is not.
                for (int j = 0; j < LandmarkCount; j++) depthTrust[j][f] = 0.02f;
                report.flippedFrames++;
            }
        }
    }

    // Limbs: root joint, middle joint, end joint, then the landmarks that ride on the end joint.
    static readonly int[][] LimbChains =
    {
        new[] { 11, 13, 15, 17, 19, 21 },   // left arm: shoulder, elbow, wrist, knuckles
        new[] { 12, 14, 16, 18, 20, 22 },   // right arm
        new[] { 23, 25, 27, 29, 31 },       // left leg: hip, knee, ankle, heel, toes
        new[] { 24, 26, 28, 30, 32 },       // right leg
    };

    // Depth mix-ups of a single limb. Seen from one camera, an arm that points at the camera and the same arm pointing away
    // behind the body look alike, and BlazePose sometimes changes its mind for a few frames (in this project's clip: the
    // "shooting" gesture, where both arms are thrust at the camera and come out behind the back instead).
    // A rigid segment can only get from one side to the other by swinging through the image plane, where it shows its full
    // length. If its depth changes sign within a frame or two while it stays clearly foreshortened, it did not swing: the
    // estimate jumped. Such jumps come in pairs; the shorter stretch between them is put back on the side of its
    // neighbours, and the depth of the frames in the middle of a jump is bridged.
    static void RepairLimbDepth(Vector3[][] p, float[][] visibility, float fps, float[][] depthTrust, Report report)
    {
        int n = p.Length;
        int longest = Mathf.Max(3, Mathf.RoundToInt(1.0f * fps));     // longer stretches are left as BlazePose saw them
        var depth = new float[n];
        var foreshortening = new float[n];
        var planar = new float[n];
        var flip = new bool[2][];
        var middle = new bool[2][];

        foreach (int[] chain in LimbChains)
        {
            bool arm = chain[0] < 23;
            for (int s = 0; s < 2; s++)
            {
                int a = chain[s], b = chain[s + 1];
                for (int f = 0; f < n; f++)
                {
                    Vector3 v = p[f][b] - p[f][a];
                    depth[f] = v.z;
                    planar[f] = Mathf.Sqrt(v.x * v.x + v.y * v.y);
                }
                var sorted = (float[])planar.Clone();
                Array.Sort(sorted);
                float length = Mathf.Max(0.01f, sorted[Mathf.Min(n - 1, Mathf.RoundToInt(0.96f * (n - 1)))]);
                for (int f = 0; f < n; f++) foreshortening[f] = planar[f] / length;
                flip[s] = new bool[n];
                middle[s] = new bool[n];
                FindDepthJumps(depth, foreshortening, 0.25f * length, longest, flip[s], middle[s]);
            }

            for (int f = 0; f < n; f++)
            {
                if (!flip[0][f] && !flip[1][f] && !middle[0][f] && !middle[1][f]) continue;
                Vector3[] q = p[f];
                Vector3 upper = q[chain[1]] - q[chain[0]];
                Vector3 lower = q[chain[2]] - q[chain[1]];
                if (flip[0][f]) { upper.z = -upper.z; report.limbFlipFrames++; }
                if (flip[1][f]) { lower.z = -lower.z; report.limbFlipFrames++; }
                Vector3 oldEnd = q[chain[2]];
                q[chain[1]] = q[chain[0]] + upper;
                q[chain[2]] = q[chain[1]] + lower;
                for (int k = 3; k < chain.Length; k++)
                {
                    Vector3 offset = q[chain[k]] - oldEnd;
                    if (arm && flip[1][f]) offset.z = -offset.z;        // the hand goes with its forearm
                    q[chain[k]] = q[chain[2]] + offset;
                }
                if (middle[0][f] || middle[1][f])
                {
                    for (int k = 1; k < chain.Length; k++) depthTrust[chain[k]][f] = 0.02f;
                }
            }
        }
    }

    // Marks the frames of the shorter stretches between pairs of depth jumps (flip) and the frames inside a jump (middle).
    static void FindDepthJumps(float[] depth, float[] foreshortening, float clear, int longest, bool[] flip, bool[] middle)
    {
        int n = depth.Length;
        var before = new System.Collections.Generic.List<int>();    // last frame on the old side
        var after = new System.Collections.Generic.List<int>();     // first frame on the new side
        int i = 0;
        while (i < n - 1)
        {
            bool jumped = false;
            if (Mathf.Abs(depth[i]) > clear && foreshortening[i] < 0.92f)
            {
                for (int j = i + 1; j <= Mathf.Min(n - 1, i + 3); j++)
                {
                    if (foreshortening[j] >= 0.92f) break;              // it did reach the image plane: a real swing
                    if (Mathf.Abs(depth[j]) > clear)
                    {
                        if (depth[j] * depth[i] < 0f)
                        {
                            before.Add(i);
                            after.Add(j);
                            for (int k = i + 1; k < j; k++) middle[k] = true;
                            i = j;
                            jumped = true;
                        }
                        break;
                    }
                }
            }
            if (!jumped) i++;
        }

        // Between one jump and the next the limb is on the "other" side. Put the stretch back if it is short.
        for (int e = 0; e + 1 < before.Count; e++)
        {
            int first = after[e], last = before[e + 1];
            if (last - first + 1 > longest) continue;
            for (int f = first; f <= last; f++) flip[f] = true;
            e++;    // the closing jump of this stretch does not open another one
        }
    }

    static float[] MedianOverTime(float[] values, int reach)
    {
        int n = values.Length;
        var result = new float[n];
        var window = new float[2 * reach + 1];
        for (int f = 0; f < n; f++)
        {
            int lo = Mathf.Max(0, f - reach), hi = Mathf.Min(n - 1, f + reach);
            int count = hi - lo + 1;
            Array.Copy(values, lo, window, 0, count);
            Array.Sort(window, 0, count);
            result[f] = window[count / 2];
        }
        return result;
    }

    static Vector3[] MedianOverTime(Vector3[] values, int reach)
    {
        int n = values.Length;
        var x = new float[n]; var y = new float[n]; var z = new float[n];
        for (int f = 0; f < n; f++) { x[f] = values[f].x; y[f] = values[f].y; z[f] = values[f].z; }
        float[] mx = MedianOverTime(x, reach), my = MedianOverTime(y, reach), mz = MedianOverTime(z, reach);
        var result = new Vector3[n];
        for (int f = 0; f < n; f++) result[f] = new Vector3(mx[f], my[f], mz[f]);
        return result;
    }

    // A landmark that leaps away and is back near its starting point within three frames was a tracking
    // glitch (for example the left and right ankle being swapped). Bridge it with a straight line.
    static int RemoveJumps(Vector3[] p, float[] w)
    {
        int n = p.Length;
        if (n < 4) return 0;
        var steps = new float[n - 1];
        for (int i = 0; i < n - 1; i++) steps[i] = (p[i + 1] - p[i]).magnitude;
        var sorted = (float[])steps.Clone();
        Array.Sort(sorted);
        float threshold = Mathf.Max(0.08f, 4f * sorted[sorted.Length / 2]);

        int replaced = 0;
        int t = 1;
        while (t < n - 1)
        {
            float stepIn = (p[t] - p[t - 1]).magnitude;
            bool bridged = false;
            if (stepIn > threshold)
            {
                for (int length = 1; length <= 3 && t + length < n; length++)
                {
                    int after = t + length;
                    float stepOut = (p[after] - p[after - 1]).magnitude;
                    float gap = (p[after] - p[t - 1]).magnitude;
                    if (stepOut > 0.6f * threshold && gap < 0.5f * Mathf.Min(stepIn, stepOut))
                    {
                        Vector3 from = p[t - 1], to = p[after];
                        for (int i = t; i < after; i++)
                        {
                            p[i] = Vector3.Lerp(from, to, (i - (t - 1)) / (float)(after - (t - 1)));
                            w[i] = Mathf.Min(w[i], 0.01f);
                            replaced++;
                        }
                        t = after;
                        bridged = true;
                        break;
                    }
                }
            }
            if (!bridged) t++;
        }
        return replaced;
    }

    // Hampel identifier on every axis: a sample far from the median of its seven-frame neighbourhood is replaced by that median.
    static int Hampel(Vector3[] p, float[] w)
    {
        const int radius = 3;
        int n = p.Length;
        var source = (Vector3[])p.Clone();
        var window = new float[2 * radius + 1];
        var deviation = new float[2 * radius + 1];
        int replaced = 0;
        for (int a = 0; a < 3; a++)
        {
            float floor = a == 2 ? 0.04f : 0.025f;
            for (int t = 0; t < n; t++)
            {
                int lo = Mathf.Max(0, t - radius), hi = Mathf.Min(n - 1, t + radius);
                int count = hi - lo + 1;
                for (int i = 0; i < count; i++) window[i] = source[lo + i][a];
                Array.Sort(window, 0, count);
                float median = (count % 2 == 1) ? window[count / 2] : 0.5f * (window[count / 2 - 1] + window[count / 2]);
                for (int i = 0; i < count; i++) deviation[i] = Mathf.Abs(source[lo + i][a] - median);
                Array.Sort(deviation, 0, count);
                float mad = (count % 2 == 1) ? deviation[count / 2] : 0.5f * (deviation[count / 2 - 1] + deviation[count / 2]);
                if (Mathf.Abs(source[t][a] - median) > Mathf.Max(3.5f * 1.4826f * mad, floor))
                {
                    Vector3 value = p[t];
                    value[a] = median;
                    p[t] = value;
                    w[t] = Mathf.Min(w[t], 0.25f * w[t] + 0.0001f);
                    replaced++;
                }
            }
        }
        return replaced;
    }

    /// <summary>
    /// Weighted local quadratic regression evaluated at every sample (a Savitzky-Golay filter with Gaussian
    /// taps and per-sample confidence). Falls back to a line or a weighted mean where too few samples carry weight.
    /// </summary>
    public static void LocalQuadratic(double[] y, float[] w, double sigma, double[] result)
    {
        int n = y.Length;
        int radius = Math.Max(1, (int)Math.Ceiling(3.0 * sigma));
        var kernel = new double[2 * radius + 1];
        for (int k = -radius; k <= radius; k++) kernel[k + radius] = Math.Exp(-0.5 * (k / sigma) * (k / sigma));

        for (int t = 0; t < n; t++)
        {
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, t0 = 0, t1 = 0, t2 = 0;
            int lo = Math.Max(0, t - radius), hi = Math.Min(n - 1, t + radius);
            for (int i = lo; i <= hi; i++)
            {
                double u = i - t;
                double g = kernel[i - t + radius] * (w != null ? w[i] : 1.0);
                double u2 = u * u;
                s0 += g; s1 += g * u; s2 += g * u2; s3 += g * u2 * u; s4 += g * u2 * u2;
                t0 += g * y[i]; t1 += g * u * y[i]; t2 += g * u2 * y[i];
            }
            if (s0 < 1e-12) { result[t] = y[t]; continue; }

            double det = s0 * (s2 * s4 - s3 * s3) - s1 * (s1 * s4 - s3 * s2) + s2 * (s1 * s3 - s2 * s2);
            double scale = s0 * s2 * s4;
            if (scale > 1e-18 && Math.Abs(det) > 1e-4 * scale)
            {
                result[t] = (t0 * (s2 * s4 - s3 * s3) - s1 * (t1 * s4 - s3 * t2) + s2 * (t1 * s3 - s2 * t2)) / det;
                continue;
            }
            double det2 = s0 * s2 - s1 * s1;
            if (Math.Abs(det2) > 1e-6 * s0 * s2 && s0 * s2 > 1e-18)
            {
                result[t] = (t0 * s2 - s1 * t1) / det2;
                continue;
            }
            result[t] = t0 / s0;
        }
    }

    public static void GaussianSmooth(float[] source, float[] result, float sigma, float[] weights = null)
    {
        int n = source.Length;
        if (sigma < 0.05f)
        {
            Array.Copy(source, result, n);
            return;
        }
        int radius = Mathf.Max(1, Mathf.CeilToInt(3f * sigma));
        var kernel = new float[2 * radius + 1];
        for (int k = -radius; k <= radius; k++) kernel[k + radius] = Mathf.Exp(-0.5f * (k / sigma) * (k / sigma));
        for (int t = 0; t < n; t++)
        {
            double sum = 0, total = 0;
            int lo = Mathf.Max(0, t - radius), hi = Mathf.Min(n - 1, t + radius);
            for (int i = lo; i <= hi; i++)
            {
                double g = kernel[i - t + radius] * (weights != null ? weights[i] : 1f);
                sum += g * source[i];
                total += g;
            }
            result[t] = total > 1e-9 ? (float)(sum / total) : source[t];
        }
    }
}
