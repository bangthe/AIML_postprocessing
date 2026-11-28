using UnityEditor;
using UnityEditor.SceneManagement;

/// <summary>
/// A freshly cloned project has no "last opened scene", so Unity would start on an empty untitled scene.
/// This opens the dance scene instead, once per Editor session, so both characters are standing there ready for Play.
/// </summary>
[InitializeOnLoad]
static class OpenBlazePoseScene
{
    const string ScenePath = "Assets/Scenes/BlazePose.unity";
    const string SessionKey = "OpenBlazePoseScene.Done";

    static OpenBlazePoseScene()
    {
        EditorApplication.delayCall += OpenIfEmpty;
    }

    static void OpenIfEmpty()
    {
        if (SessionState.GetBool(SessionKey, false) || EditorApplication.isPlayingOrWillChangePlaymode) return;
        SessionState.SetBool(SessionKey, true);
        var active = EditorSceneManager.GetActiveScene();
        if (!string.IsNullOrEmpty(active.path) || active.isDirty) return;
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) == null) return;
        EditorSceneManager.OpenScene(ScenePath);
    }
}
