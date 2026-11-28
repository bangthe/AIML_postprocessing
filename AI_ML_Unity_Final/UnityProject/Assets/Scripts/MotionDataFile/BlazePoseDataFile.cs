using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEditor;
using UnityEngine.SceneManagement;
using UnityEditor.SceneManagement;
using UnityEngine.TextCore.Text;
using UnityEngine.VFX;

public class BlazePoseDataFile : ScriptableObject
{
    public const int LandmarkCount = 33;

    public Actor Character;
    private bool file_exist = false;
    private float scale = 1.0f;

    private List<string> csvFileNameList = new List<string>();
    public int selectedData = 0;

    // Frame -> 33 landmark positions. This is the data the original playback uses
    // (it receives the original 5-frame moving average at the end of ImportCSVData).
    public Dictionary<int, List<Vector3>> frameDict;

    // Off = frameDict keeps the values exactly as stored in the CSV (no moving average), to show data before any post-processing.
    [System.NonSerialized] public bool smoothOnImport = true;

    // Untouched copy of the same file for the improved retargeting path:
    // one entry per video frame, no smoothing, plus the BlazePose visibility score.
    [System.NonSerialized] public Vector3[][] rawPositions;
    [System.NonSerialized] public float[][] visibility;
    [System.NonSerialized] public int[] sourceFrameIds;
    public string loadedFilePath = "";

    public int FileCount { get { return csvFileNameList.Count; } }
    public int FrameCount { get { return rawPositions == null ? 0 : rawPositions.Length; } }

    public string GetFilePath(int index)
    {
        return index >= 0 && index < csvFileNameList.Count ? csvFileNameList[index] : "";
    }

    public string SelectedFilePath { get { return GetFilePath(selectedData); } }

    /// <summary>
    /// Lists the CSV files of a folder without the folder dialog and optionally selects one of them by file name.
    /// </summary>
    public bool SetCSVDirectory(string directory, string preferredFileName = null)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            csvFileNameList.Clear();
            file_exist = false;
            return false;
        }

        file_exist = LoadCSVDirectory(directory, "*.csv");
        selectedData = 0;
        if (!string.IsNullOrEmpty(preferredFileName))
        {
            for (int i = 0; i < csvFileNameList.Count; i++)
            {
                if (string.Equals(Path.GetFileName(csvFileNameList[i]), preferredFileName, System.StringComparison.OrdinalIgnoreCase))
                {
                    selectedData = i;
                    break;
                }
            }
        }
        return file_exist;
    }

    public void MotionCSVFile_Inspector(Actor _actor)
    {
        Character = _actor;

        EditorGUILayout.BeginHorizontal();
        GUILayout.Space(10);
        GUI.color = Color.white;
        EditorGUILayout.HelpBox("Motion CSV Loader", MessageType.None);
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        // CSV 폴더 불러오기 버튼
        if (GUILayout.Button("CSV Loader: Load CSV File Directory"))
        {
            EditorApplication.delayCall += () =>
            {
                string dataPath = EditorUtility.OpenFolderPanel("CSV File Folder", "", "Assets");
                Debug.Log(dataPath);
                file_exist = LoadCSVDirectory(dataPath, "*.csv");
                if (selectedData >= csvFileNameList.Count) selectedData = 0;
            };
        }
        EditorGUILayout.EndHorizontal();


        // CSV 파일 목록이 있으면 팝업으로 선택
        // Label과 Popup 분리 + Popup 너비 강제 지정
        EditorGUILayout.LabelField("Select CSV Data", GUILayout.Width(120));

        if (csvFileNameList.Count > 0)
        {
            EditorGUILayout.BeginHorizontal();
            int newIndex = EditorGUILayout.IntField(selectedData, GUILayout.Width(50));
            if (newIndex != selectedData)
            {
                // 입력한 값이 유효한 범위라면 적용
                if (newIndex >= 0 && newIndex < csvFileNameList.Count)
                {
                    selectedData = newIndex;
                    GUI.FocusControl(null); // 입력 포커스 해제
                }
                else
                {
                    Debug.LogWarning($"⚠️ Invalid index {newIndex}. Range is 0 to {csvFileNameList.Count - 1}.");
                }
            }

            if (selectedData >= 0 && selectedData < csvFileNameList.Count)
            {
                EditorGUILayout.LabelField("Selected File: " + Path.GetFileName(csvFileNameList[selectedData]), GUILayout.MinWidth(200));
            }
            // selectedData = EditorGUILayout.Popup(selectedData, csvFileNameList.ToArray(),
            // GUILayout.ExpandWidth(true),  // ✅ 폭 자동 확장
            // GUILayout.MinWidth(150)       // 최소 폭 확보
            // );
            EditorGUILayout.EndHorizontal();

            for (int i = 0; i < csvFileNameList.Count; i++)
            {
                EditorGUILayout.LabelField((i == selectedData ? "▶ " : "    ") + i + " : " + Path.GetFileName(csvFileNameList[i]), EditorStyles.miniLabel);
            }

            if (GUILayout.Button("Import CSV", GUILayout.Width(150)))
            {
                ImportCSVData(selectedData, scale);
            }


        }


    }
    // 폴더 내 CSV 파일을 불러오는 함수
    private bool LoadCSVDirectory(string path, string extension)
    {
        csvFileNameList.Clear();

        if (string.IsNullOrEmpty(path)) return false;

        string[] files = Directory.GetFiles(path, extension);
        System.Array.Sort(files, System.StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            csvFileNameList.Add(f);
        }

        return csvFileNameList.Count > 0;
    }

    static float ParseFloat(string text)
    {
        // The CSV always uses '.' as decimal separator, whatever the system language is.
        return float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // CSV 파일 실제 읽기 (간단한 예시)
    public void ImportCSVData(int index, float scale)
    {
        if (index < 0 || index >= csvFileNameList.Count) return;

        string filePath = csvFileNameList[index];
        Debug.Log($"[CSV Loader] Importing: {filePath}");

        try
        {
            string[] lines = File.ReadAllLines(filePath);

            // frame 단위로 landmark 데이터를 저장하는 리스트
            frameDict = new Dictionary<int, List<Vector3>>();
            var visibilityDict = new Dictionary<int, float[]>();

            // 첫 번째 줄은 헤더이므로 건너뛰기
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                string[] values = line.Split(',');

                if (values.Length < 6)
                    continue; // 데이터 부족하면 스킵

                int frame = (int)ParseFloat(values[0]);
                int landmark = (int)ParseFloat(values[1]);
                if (landmark < 0 || landmark >= LandmarkCount) continue;
                float x = ParseFloat(values[2]);
                float y = ParseFloat(values[3]);
                float z = ParseFloat(values[4]);
                float visibilityValue = ParseFloat(values[5]);

                Vector3 position = new Vector3(x * scale, y * scale, z * scale);

                // 프레임 단위로 리스트 초기화
                if (!frameDict.ContainsKey(frame))
                {
                    frameDict[frame] = new List<Vector3>(new Vector3[LandmarkCount]); // BlazePose: 33개
                    visibilityDict[frame] = new float[LandmarkCount];
                }

                frameDict[frame][landmark] = position;
                visibilityDict[frame][landmark] = visibilityValue;
            }

            Debug.Log($"✅ Imported {frameDict.Count} frames of motion data");

            // 예시 출력: 첫 번째 프레임의 0번 랜드마크
            if (frameDict.ContainsKey(0))
            {
                Vector3 first = frameDict[0][0];
                Debug.Log($"Frame 0 -> Landmark 0 = {first}");
            }

            // Keep the values exactly as they are in the file before any smoothing touches them.
            StoreRawCopy(visibilityDict);
            loadedFilePath = filePath;

            // smoothing 추가 (original playback only)
            bool contiguous = true;
            for (int f = 0; f < frameDict.Count; f++)
            {
                if (!frameDict.ContainsKey(f)) { contiguous = false; break; }
            }
            if (contiguous && smoothOnImport)
            {
                foreach (var key in frameDict.Keys)
                {
                    for (int j = 0; j < 33; j++)
                    {
                        // 프레임별 이동 평균 적용: 흔들림 보정
                        Vector3 avg = Vector3.zero;
                        int count = 0;
                        for (int f = Mathf.Max(0, key - 2); f <= Mathf.Min(frameDict.Count - 1, key + 2); f++)
                        {
                            avg += frameDict[f][j];
                            count++;
                        }
                        avg /= count;
                        frameDict[key][j] = avg;
                    }
                }
            }


        }
        catch (System.Exception e)
        {
            Debug.LogError($"Failed to import CSV: {e.Message}");
        }
    }

    // Builds rawPositions / visibility on a gap-free timeline (one entry per video frame).
    // Frames in which BlazePose found nobody are filled by interpolation and get a tiny visibility,
    // so the smoothing stage knows not to trust them.
    void StoreRawCopy(Dictionary<int, float[]> visibilityDict)
    {
        var ids = new List<int>(frameDict.Keys);
        ids.Sort();
        if (ids.Count == 0)
        {
            rawPositions = new Vector3[0][];
            visibility = new float[0][];
            sourceFrameIds = new int[0];
            return;
        }

        int first = ids[0];
        int count = ids[ids.Count - 1] - first + 1;
        rawPositions = new Vector3[count][];
        visibility = new float[count][];
        sourceFrameIds = new int[count];

        int cursor = 0; // index into ids of the last detected frame at or before the current one
        for (int f = 0; f < count; f++)
        {
            int id = first + f;
            sourceFrameIds[f] = id;
            while (cursor + 1 < ids.Count && ids[cursor + 1] <= id) cursor++;

            rawPositions[f] = new Vector3[LandmarkCount];
            visibility[f] = new float[LandmarkCount];
            if (ids[cursor] == id)
            {
                List<Vector3> source = frameDict[id];
                float[] sourceVisibility = visibilityDict[id];
                for (int j = 0; j < LandmarkCount; j++)
                {
                    rawPositions[f][j] = source[j];
                    visibility[f][j] = sourceVisibility[j];
                }
            }
            else
            {
                int before = ids[cursor];
                int after = ids[Mathf.Min(cursor + 1, ids.Count - 1)];
                float t = after == before ? 0f : (id - before) / (float)(after - before);
                for (int j = 0; j < LandmarkCount; j++)
                {
                    rawPositions[f][j] = Vector3.Lerp(frameDict[before][j], frameDict[after][j], t);
                    visibility[f][j] = 0.02f;
                }
            }
        }
    }

}
