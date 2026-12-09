#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

public class PrefabScriptDependencyWindow : EditorWindow
{
    private GameObject prefab;
    private Vector2 scroll;
    private readonly List<ScriptHit> results = new List<ScriptHit>();
    private bool hasScanned;
    private double scanSeconds;

    private class ScriptHit
    {
        public MonoScript Script;
        public string ScriptPath;
        public bool IsDirect;
        public List<string> Chain; // root prefab -> ... -> script path
    }

    [MenuItem("Tools/Prefab Script Dependencies")]
    public static void ShowWindow()
    {
        GetWindow<PrefabScriptDependencyWindow>("Prefab Scripts");
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Prefab Script Dependencies", EditorStyles.boldLabel);
        prefab = (GameObject)EditorGUILayout.ObjectField("Prefab", prefab, typeof(GameObject), false);

        using (new EditorGUI.DisabledScope(prefab == null))
        {
            if (GUILayout.Button("Scan"))
                Scan();
        }

        if (!hasScanned) return;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField(
            $"Found {results.Count} script(s) in {scanSeconds:0.00}s",
            EditorStyles.boldLabel);

        if (results.Count > 0 && GUILayout.Button("Copy paths to clipboard"))
        {
            EditorGUIUtility.systemCopyBuffer = string.Join("\n", results.Select(r => r.ScriptPath));
        }

        scroll = EditorGUILayout.BeginScrollView(scroll);
        foreach (var hit in results)
        {
            using (new EditorGUILayout.VerticalScope("box"))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(hit.IsDirect ? "[Direct]" : "[Indirect]", GUILayout.Width(70));
                    EditorGUILayout.ObjectField(hit.Script, typeof(MonoScript), false);
                }

                if (!hit.IsDirect && hit.Chain.Count > 1)
                {
                    string chainText = string.Join(" -> ", hit.Chain.Select(p => Path.GetFileName(p)));
                    EditorGUILayout.LabelField("via: " + chainText, EditorStyles.wordWrappedMiniLabel);
                }
            }
        }
        EditorGUILayout.EndScrollView();
    }

    private void Scan()
    {
        results.Clear();
        hasScanned = true;

        string rootPath = AssetDatabase.GetAssetPath(prefab);
        if (string.IsNullOrEmpty(rootPath))
        {
            Debug.LogWarning("Selected object is not an asset. Pick a prefab from the Project window.");
            return;
        }

        double start = EditorApplication.timeSinceStartup;

        // Direct dependencies of the root prefab (scripts attached to its components show up here).
        var directSet = new HashSet<string>(AssetDatabase.GetDependencies(rootPath, false));

        // Breadth-first walk of the full dependency graph, remembering how each asset was reached
        // so indirect scripts can be explained with a chain.
        var parent = new Dictionary<string, string> { [rootPath] = null };
        var queue = new Queue<string>();
        queue.Enqueue(rootPath);

        try
        {
            int processed = 0;
            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                processed++;

                if (processed % 10 == 0)
                {
                    EditorUtility.DisplayProgressBar(
                        "Scanning dependencies",
                        current,
                        (float)processed / Math.Max(parent.Count, 1));
                }

                foreach (string dep in AssetDatabase.GetDependencies(current, false))
                {
                    if (parent.ContainsKey(dep)) continue;
                    parent[dep] = current;
                    queue.Enqueue(dep);
                }
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        foreach (string path in parent.Keys)
        {
            if (path == rootPath) continue;
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;

            var script = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
            if (script == null) continue;

            results.Add(new ScriptHit
            {
                Script = script,
                ScriptPath = path,
                IsDirect = directSet.Contains(path),
                Chain = BuildChain(parent, path)
            });
        }

        results.Sort((a, b) =>
        {
            int byDirect = b.IsDirect.CompareTo(a.IsDirect);
            return byDirect != 0 ? byDirect : string.CompareOrdinal(a.ScriptPath, b.ScriptPath);
        });

        scanSeconds = EditorApplication.timeSinceStartup - start;
        Debug.Log($"[PrefabScripts] {results.Count} script(s) found for {rootPath} in {scanSeconds:0.00}s");
    }

    private static List<string> BuildChain(Dictionary<string, string> parent, string target)
    {
        var chain = new List<string>();
        for (string p = target; p != null; p = parent[p])
            chain.Add(p);
        chain.Reverse();
        return chain;
    }
}
#endif