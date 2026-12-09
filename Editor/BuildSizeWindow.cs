#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

public class BuildSizeWindow : EditorWindow
{
    private class AssetEntry
    {
        public string Path;
        public long Bytes;
    }

    private readonly List<AssetEntry> assets = new List<AssetEntry>();
    private string summary = "Press Estimate or Build & measure.";
    private Vector2 scroll;
    private string projectRoot;

    [MenuItem("Tools/Build Size Analyzer")]
    public static void ShowWindow()
    {
        GetWindow<BuildSizeWindow>("Build Size");
    }

    private void OnEnable()
    {
        projectRoot = Directory.GetParent(Application.dataPath).FullName;
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Active target: " + EditorUserBuildSettings.activeBuildTarget);

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Estimate (fast)"))
                Estimate();
            if (GUILayout.Button("Build & measure (exact)"))
                BuildAndMeasure();
        }

        EditorGUILayout.LabelField(summary, EditorStyles.wordWrappedLabel);

        if (assets.Count > 0 && GUILayout.Button("Copy list"))
            EditorGUIUtility.systemCopyBuffer = BuildText();

        scroll = EditorGUILayout.BeginScrollView(scroll);
        foreach (var a in assets)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField(EditorUtility.FormatBytes(a.Bytes), GUILayout.Width(90));
                EditorGUILayout.LabelField(a.Path);
            }
        }
        EditorGUILayout.EndScrollView();
    }

    private void Estimate()
    {
        assets.Clear();

        // Roots: enabled scenes plus everything in Resources and StreamingAssets, since Unity
        // includes those in every build whether or not anything references them.
        var roots = new List<string>(EnabledScenes());
        foreach (string guid in AssetDatabase.FindAssets("", new[] { "Assets" }))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (p.Contains("/Resources/") || p.Contains("/StreamingAssets/"))
                roots.Add(p);
        }

        if (roots.Count == 0)
        {
            summary = "Nothing to analyze. Enable scenes in Build Settings.";
            return;
        }

        string[] deps = AssetDatabase.GetDependencies(roots.Distinct().ToArray(), true);
        long total = 0;

        EditorUtility.DisplayProgressBar("Build Size", "Measuring assets", 0f);
        try
        {
            for (int i = 0; i < deps.Length; i++)
            {
                string full = Path.Combine(projectRoot, deps[i]);
                if (!File.Exists(full)) continue; // skips folders and virtual paths

                long size = new FileInfo(full).Length;
                assets.Add(new AssetEntry { Path = deps[i], Bytes = size });
                total += size;

                if (i % 50 == 0)
                    EditorUtility.DisplayProgressBar("Build Size", deps[i], (float)i / deps.Length);
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        SortDescending();
        summary = $"Estimated build content: {EditorUtility.FormatBytes(total)} from {assets.Count} asset(s). " +
                  "Source-file based, so treat this as a rough figure. Use Build & measure for the exact size.";
    }

    private void BuildAndMeasure()
    {
        string[] scenes = EnabledScenes();
        if (scenes.Length == 0)
        {
            summary = "No scenes enabled in Build Settings.";
            return;
        }

        var target = EditorUserBuildSettings.activeBuildTarget;
        string outDir = Path.Combine(Path.GetTempPath(), "BuildSizeCheck");

        if (Directory.Exists(outDir))
            Directory.Delete(outDir, true);
        Directory.CreateDirectory(outDir);

        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = Path.Combine(outDir, OutputName(target)),
            target = target,
            options = BuildOptions.None
        };

        BuildReport report = BuildPipeline.BuildPlayer(options);
        BuildSummary s = report.summary;

        assets.Clear();
        foreach (var packed in report.packedAssets)
        {
            foreach (var info in packed.contents)
            {
                string path = info.sourceAssetPath;
                if (string.IsNullOrEmpty(path))
                    path = $"{info.type?.Name ?? "Unknown"} (built-in/generated)";

                assets.Add(new AssetEntry
                {
                    Path = path,
                    Bytes = (long)info.packedSize
                });
            }
        }
        SortDescending();

        long assetTotal = assets.Sum(a => a.Bytes);
        summary = $"Result: {s.result}. Total build size: {EditorUtility.FormatBytes((long)s.totalSize)}. " +
                  $"Packed assets listed: {EditorUtility.FormatBytes(assetTotal)} ({assets.Count} entries). " +
                  "The difference is engine code, managed code, and other non-asset data.";

        Debug.Log("[BuildSize] " + summary);

        // Clean up the temporary build output.
        try { Directory.Delete(outDir, true); } catch { }
    }

    private void SortDescending()
    {
        assets.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
    }

    private static string[] EnabledScenes()
    {
        return EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path)
            .ToArray();
    }

    private static string OutputName(BuildTarget target)
    {
        switch (target)
        {
            case BuildTarget.Android: return "Game.apk";
            case BuildTarget.StandaloneWindows:
            case BuildTarget.StandaloneWindows64: return "Game.exe";
            case BuildTarget.StandaloneOSX: return "Game.app";
            case BuildTarget.StandaloneLinux64: return "Game.x86_64";
            default: return "Game"; // iOS, WebGL, and others produce a folder
        }
    }

    private string BuildText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        foreach (var a in assets)
            sb.AppendLine($"{EditorUtility.FormatBytes(a.Bytes),10}  {a.Path}");
        return sb.ToString();
    }
}
#endif