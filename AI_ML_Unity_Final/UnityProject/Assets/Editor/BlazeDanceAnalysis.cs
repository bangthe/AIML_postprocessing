using System;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Analysis only (not needed to play the dance). Re-measures the numbers of the report slides in one click, in Play mode:
///   Tools > BlazePose Dance > Analysis > Measure Report Metrics
/// writes Logs/BlazeDance/report/&lt;run&gt;_comparison.txt, _frames.csv and _report.txt for
///   ours                    the World driver with its own CSV (p1 -> p1_2 output)
///   given                   the same driver playing the given-code CSV (height correction only, no import moving average)
///   no_* / core_only        leave-one-out runs: one stage of the improved pipeline switched off on the World driver
/// and Logs/BlazeDance/filtered_landmarks.csv (post-processing stage, landmarks before the character).
/// The numbers are then computed by analysis/*.py. Nothing is saved to the scene: every setting is restored afterwards.
/// </summary>
public static class BlazeDanceAnalysis
{
    const string GivenCsv = "Assets/Data/BlazePoseCSV_Given/vPuIWaUvCb4_given_target.csv";

    // leave-one-out configurations (field paths on BlazeDataExtraction)
    static readonly (string name, string[] fields)[] Ablation =
    {
        ("no_temporal_smoothing", new[] { "smoothing.strength=0", "smoothing.adaptive=false" }),
        ("no_outlier_removal", new[] { "smoothing.removeSpikes=false" }),
        ("no_flip_repair", new[] { "smoothing.repairFlips=false", "smoothing.repairLimbDepth=false" }),
        ("no_confidence_weight", new[] { "smoothing.useVisibility=false" }),
        ("no_occlusion_tuck", new[] { "retargeting.tuckHiddenArms=false" }),
        ("no_depth_recovery", new[] { "retargeting.depthRecovery=0" }),
        ("no_level_floor", new[] { "retargeting.levelFloor=false" }),
        ("no_foot_contact", new[] { "retargeting.plantFeet=false", "retargeting.flattenPlantedFeet=false", "retargeting.bendToes=false" }),
        ("no_root_motion", new[] { "retargeting.recoverRootMotion=false" }),
        ("no_rotation_smoothing", new[] { "retargeting.rotationSmoothing=0" }),
        ("no_head_hands", new[] { "retargeting.solveHead=false", "retargeting.solveHands=false" }),
        ("core_only", new[] { "smoothing.enabled=false", "retargeting.levelFloor=false", "retargeting.depthRecovery=0",
            "retargeting.rotationSmoothing=0", "retargeting.tuckHiddenArms=false", "retargeting.plantFeet=false",
            "retargeting.flattenPlantedFeet=false", "retargeting.bendToes=false", "retargeting.recoverRootMotion=false",
            "retargeting.solveHead=false", "retargeting.solveHands=false" }),
    };

    [MenuItem("Tools/BlazePose Dance/Analysis/Measure Report Metrics")]
    public static void MeasureReportMetrics()
    {
        if (!Application.isPlaying)
        {
            Debug.LogWarning("[BlazeDance] Press Play first, then run Measure Report Metrics again.");
            return;
        }
        BlazeDataExtraction world = null;
        foreach (BlazeDataExtraction candidate in Object.FindObjectsByType<BlazeDataExtraction>(FindObjectsInactive.Exclude))
            if (candidate.gameObject.name == "World") world = candidate;
        if (world == null)
        {
            Debug.LogWarning("[BlazeDance] No 'World' driver in the open scene (open Assets/Scenes/BlazePose.unity).");
            return;
        }

        string dir = Path.Combine(BlazeDanceDevTools.OutputDirectory, "report");
        Directory.CreateDirectory(dir);
        GameObject selection = Selection.activeGameObject;
        string csv = world.defaultCsvPath;
        bool importSmoothing = world.originalImportSmoothing;
        string smoothing = JsonUtility.ToJson(world.smoothing);
        string retargeting = JsonUtility.ToJson(world.retargeting);
        var log = new StringBuilder();
        try
        {
            Selection.activeGameObject = world.gameObject;
            world.originalImportSmoothing = false;   // "original" column = given code as is (no import moving average)

            // post-processing stage (landmark level), with the World driver's settings on every clip in the scene
            BlazeDanceDevTools.DumpFilteredLandmarks();

            Measure(world, "ours", dir, log);
            for (int i = 0; i < Ablation.Length; i++)
            {
                EditorUtility.DisplayProgressBar("Measure Report Metrics", Ablation[i].name, (i + 1f) / (Ablation.Length + 2));
                foreach (string pair in Ablation[i].fields) SetPath(world, pair);
                Measure(world, Ablation[i].name, dir, log);
                JsonUtility.FromJsonOverwrite(smoothing, world.smoothing);
                JsonUtility.FromJsonOverwrite(retargeting, world.retargeting);
            }

            world.defaultCsvPath = GivenCsv;
            LoadDefaultCsv(world);
            Measure(world, "given", dir, log);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            JsonUtility.FromJsonOverwrite(smoothing, world.smoothing);
            JsonUtility.FromJsonOverwrite(retargeting, world.retargeting);
            world.defaultCsvPath = csv;
            world.originalImportSmoothing = importSmoothing;
            LoadDefaultCsv(world);
            world.retargetMode = BlazeDataExtraction.RetargetMode.Improved;
            world.StartPlayback();
            Selection.activeGameObject = selection;
        }
        File.WriteAllText(Path.Combine(dir, "done.txt"), log.ToString(), new UTF8Encoding(false));
        Debug.Log("[BlazeDance] Report measurements written to " + dir + ". Next: python analysis/measure_visualization.py");
    }

    static void Measure(BlazeDataExtraction world, string name, string dir, StringBuilder log)
    {
        string output = BlazeDanceDevTools.OutputDirectory;
        foreach (string file in new[] { "comparison.txt", "comparison_frames.csv", "matching_report.txt" })
            File.Delete(Path.Combine(output, file));
        BlazeDanceDevTools.CompareMethods();
        BlazeDanceDevTools.WriteMatchingReport();
        Copy(output, "comparison.txt", dir, name + "_comparison.txt");
        Copy(output, "comparison_frames.csv", dir, name + "_frames.csv");
        Copy(output, "matching_report.txt", dir, name + "_report.txt");
        log.AppendLine(name);
    }

    static void Copy(string from, string file, string to, string name)
    {
        string source = Path.Combine(from, file);
        if (File.Exists(source)) File.Copy(source, Path.Combine(to, name), true);
        else Debug.LogWarning("[BlazeDance] " + file + " was not written for " + name);
    }

    static void LoadDefaultCsv(BlazeDataExtraction driver)
    {
        if (driver._BlazeMotionData == null) return;
        driver._BlazeMotionData.smoothOnImport = driver.originalImportSmoothing;
        string path = driver.ResolveDefaultCsvPath();
        if (File.Exists(path)) driver._BlazeMotionData.SetCSVDirectory(Path.GetDirectoryName(path), Path.GetFileName(path));
        else Debug.LogWarning("[BlazeDance] CSV not found: " + path);
    }

    // "smoothing.strength=0" -> driver.smoothing.strength = 0
    static void SetPath(object target, string assignment)
    {
        string[] parts = assignment.Split('=');
        string[] path = parts[0].Split('.');
        object owner = target;
        for (int i = 0; i < path.Length - 1; i++)
            owner = owner.GetType().GetField(path[i], BindingFlags.Public | BindingFlags.Instance).GetValue(owner);   // settings are classes
        FieldInfo field = owner.GetType().GetField(path[path.Length - 1], BindingFlags.Public | BindingFlags.Instance);
        if (field == null)
        {
            Debug.LogWarning("[BlazeDance] Unknown setting " + parts[0]);
            return;
        }
        object value = field.FieldType == typeof(bool) ? (object)bool.Parse(parts[1])
            : field.FieldType == typeof(int) ? (object)int.Parse(parts[1])
            : Convert.ChangeType(parts[1], field.FieldType, System.Globalization.CultureInfo.InvariantCulture);
        field.SetValue(owner, value);
    }
}
