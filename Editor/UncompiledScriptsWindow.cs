#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

public class UncompiledScriptsWindow : EditorWindow
{
    private enum Target { Player, Editor }

    [Serializable] private class AsmdefJson
    {
        public string name;
        public string[] includePlatforms;
        public string[] excludePlatforms;
        public string[] defineConstraints;
    }

    [Serializable] private class AsmrefJson { public string reference; }

    private class Owner
    {
        public string AssetPath;
        public string Folder;       // "Assets/.../" or "Packages/.../" with trailing slash
        public string Name;
        public AsmdefJson Def;      // null if the asmref points nowhere
        public string MissingRef;   // set when an asmref points to a missing asmdef
    }

    private class Finding
    {
        public string Path;
        public string Reason;
    }

    private Target target = Target.Player;
    private readonly List<Finding> findings = new List<Finding>();
    private Vector2 scroll;
    private string summary = "Choose a target and press Scan.";

    [MenuItem("Tools/Uncompiled Scripts")]
    public static void ShowWindow()
    {
        GetWindow<UncompiledScriptsWindow>("Uncompiled Scripts");
    }

    private void OnGUI()
    {
        target = (Target)EditorGUILayout.EnumPopup("Compile target", target);

        if (GUILayout.Button("Scan"))
            Scan();

        EditorGUILayout.LabelField(summary, EditorStyles.wordWrappedLabel);

        if (findings.Count > 0 && GUILayout.Button("Copy report"))
            EditorGUIUtility.systemCopyBuffer = BuildReport();

        scroll = EditorGUILayout.BeginScrollView(scroll);
        foreach (var f in findings)
        {
            using (new EditorGUILayout.VerticalScope("box"))
            {
                EditorGUILayout.LabelField(f.Path, EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Not compiled: " + f.Reason, EditorStyles.wordWrappedLabel);
            }
        }
        EditorGUILayout.EndScrollView();
    }

    private void Scan()
    {
        findings.Clear();

        bool player = target == Target.Player;
        string platform = player ? PlatformName(EditorUserBuildSettings.activeBuildTarget) : "Editor";
        HashSet<string> defines = GetDefines(player);

        // Authoritative list: every .cs Unity compiled into an assembly for this target.
        var compiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in CompilationPipeline.GetAssemblies(player ? AssembliesType.Player : AssembliesType.Editor))
            foreach (var src in asm.sourceFiles)
                compiled.Add(NormalizePath(src));

        List<Owner> owners = LoadOwners();

        // Roots to scan: Assets, plus every package (embedded, cached from Git/registry, or local).
        var roots = new List<KeyValuePair<string, string>>(); // (assetRoot, diskRoot)
        roots.Add(new KeyValuePair<string, string>("Assets", NormalizePath(Application.dataPath)));
        foreach (var pkg in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
        {
            if (string.IsNullOrEmpty(pkg.resolvedPath) || !Directory.Exists(pkg.resolvedPath)) continue;
            roots.Add(new KeyValuePair<string, string>(NormalizePath(pkg.assetPath), NormalizePath(pkg.resolvedPath)));
        }

        foreach (var root in roots)
        {
            string assetRoot = root.Key;
            string diskRoot = root.Value.TrimEnd('/');

            foreach (string file in Directory.GetFiles(diskRoot, "*.cs", SearchOption.AllDirectories))
            {
                string path = assetRoot + NormalizePath(file).Substring(diskRoot.Length);
                if (compiled.Contains(path)) continue;

                findings.Add(new Finding
                {
                    Path = path,
                    Reason = ExplainMissing(path, player, platform, defines, owners)
                });
            }
        }

        var sorted = findings.OrderBy(f => f.Path).ToList();
        findings.Clear();
        findings.AddRange(sorted);

        summary = $"Target: {target} ({platform}). {findings.Count} file(s) not compiled (Assets and Packages).";
        if (compiled.Count == 0)
            summary += " No compiled assemblies were found. Wait for compilation to finish and scan again.";

        Debug.Log("[UncompiledScripts] " + summary);
    }

    private static string ExplainMissing(string path, bool player, string platform,
        HashSet<string> defines, List<Owner> owners)
    {
        if (IsIgnoredByUnity(path))
            return "Unity ignores this path because a folder or file name starts with '.' or ends with '~'.";

        if (player && path.Split('/').Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase)))
            return "Inside an Editor folder, so it is compiled only for the Editor and never into player builds.";

        Owner owner = FindOwner(path, owners);
        if (owner == null)
            return "Not in any compiled assembly for this target, and no asmdef covers it. Check the Console for compile errors.";

        if (owner.Def == null)
        {
            return owner.MissingRef != null
                ? $"Covered by an .asmref that points to a missing asmdef ({owner.MissingRef})."
                : $"Covered by '{owner.AssetPath}', which could not be resolved.";
        }

        AsmdefJson def = owner.Def;

        if (def.defineConstraints != null && def.defineConstraints.Length > 0 &&
            !ConstraintsMet(def.defineConstraints, defines))
        {
            return $"Assembly '{owner.Name}' has defineConstraints [{string.Join(", ", def.defineConstraints)}] that are not met for this target.";
        }

        if (def.includePlatforms != null && def.includePlatforms.Length > 0 &&
            !def.includePlatforms.Contains(platform))
        {
            return $"Assembly '{owner.Name}' has includePlatforms [{string.Join(", ", def.includePlatforms)}], which does not include '{platform}'.";
        }

        if (def.excludePlatforms != null && def.excludePlatforms.Contains(platform))
            return $"Assembly '{owner.Name}' lists '{platform}' in excludePlatforms.";

        return $"Assembly '{owner.Name}' is not in the compiled set for this target. It may have compile errors, missing references, or be a test assembly. Check the Console.";
    }

    private static bool IsIgnoredByUnity(string path)
    {
        return path.Split('/').Skip(1).Any(s => s.StartsWith(".") || s.EndsWith("~"));
    }

    private static Owner FindOwner(string path, List<Owner> owners)
    {
        return owners
            .Where(o => path.StartsWith(o.Folder, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(o => o.Folder.Length)
            .FirstOrDefault();
    }

    // Converts "Assets/..." or "Packages/<name>/..." into a real path on disk.
    private static string ResolveFullPath(string assetPath)
    {
        if (assetPath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
            if (pkg != null)
            {
                string rest = assetPath.Substring(pkg.assetPath.Length).TrimStart('/');
                return Path.Combine(pkg.resolvedPath, rest);
            }
        }
        string projectRoot = Directory.GetParent(Application.dataPath).FullName;
        return Path.Combine(projectRoot, assetPath);
    }

    private static List<Owner> LoadOwners()
    {
        var owners = new List<Owner>();

        foreach (string guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset"))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            string full = ResolveFullPath(p);
            if (!File.Exists(full)) continue;

            var json = JsonUtility.FromJson<AsmdefJson>(File.ReadAllText(full));
            owners.Add(new Owner
            {
                AssetPath = p,
                Folder = FolderOf(p),
                Name = json.name ?? Path.GetFileNameWithoutExtension(p),
                Def = json
            });
        }

        foreach (string guid in AssetDatabase.FindAssets("t:AssemblyDefinitionReferenceAsset"))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            string full = ResolveFullPath(p);
            if (!File.Exists(full)) continue;

            var json = JsonUtility.FromJson<AsmrefJson>(File.ReadAllText(full));
            string reference = json.reference ?? "";
            string refPath = reference.StartsWith("GUID:")
                ? AssetDatabase.GUIDToAssetPath(reference.Substring(5))
                : null;
            Owner refTarget = string.IsNullOrEmpty(refPath)
                ? null
                : owners.FirstOrDefault(o => o.AssetPath == refPath);

            owners.Add(new Owner
            {
                AssetPath = p,
                Folder = FolderOf(p),
                Name = refTarget?.Name ?? Path.GetFileNameWithoutExtension(p),
                Def = refTarget?.Def,
                MissingRef = refTarget == null ? reference : null
            });
        }

        return owners;
    }

    private static HashSet<string> GetDefines(bool player)
    {
        var set = new HashSet<string>();
        if (!player) set.Add("UNITY_EDITOR");

#pragma warning disable 618
        string group = PlayerSettings.GetScriptingDefineSymbolsForGroup(
            EditorUserBuildSettings.selectedBuildTargetGroup);
#pragma warning restore 618

        foreach (string s in group.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            set.Add(s.Trim());

        switch (EditorUserBuildSettings.activeBuildTarget)
        {
            case BuildTarget.Android: set.Add("UNITY_ANDROID"); break;
            case BuildTarget.iOS: set.Add("UNITY_IOS"); break;
            case BuildTarget.WebGL: set.Add("UNITY_WEBGL"); break;
            case BuildTarget.StandaloneWindows:
            case BuildTarget.StandaloneWindows64:
                set.Add("UNITY_STANDALONE"); set.Add("UNITY_STANDALONE_WIN"); break;
            case BuildTarget.StandaloneOSX:
                set.Add("UNITY_STANDALONE"); set.Add("UNITY_STANDALONE_OSX"); break;
            case BuildTarget.StandaloneLinux64:
                set.Add("UNITY_STANDALONE"); set.Add("UNITY_STANDALONE_LINUX"); break;
        }

        return set;
    }

    private static string PlatformName(BuildTarget t)
    {
        switch (t)
        {
            case BuildTarget.Android: return "Android";
            case BuildTarget.iOS: return "iOS";
            case BuildTarget.WebGL: return "WebGL";
            case BuildTarget.StandaloneWindows: return "WindowsStandalone32";
            case BuildTarget.StandaloneWindows64: return "WindowsStandalone64";
            case BuildTarget.StandaloneOSX: return "macOSStandalone";
            case BuildTarget.StandaloneLinux64: return "LinuxStandalone64";
            default: return t.ToString();
        }
    }

    private static bool ConstraintsMet(string[] constraints, HashSet<string> defines)
    {
        foreach (string c in constraints)
        {
            bool negated = c.StartsWith("!");
            string symbol = negated ? c.Substring(1) : c;
            if (defines.Contains(symbol) == negated) return false;
        }
        return true;
    }

    private string BuildReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        foreach (var f in findings)
            sb.AppendLine($"EXCLUDED  {f.Path}  -  {f.Reason}");
        return sb.ToString();
    }

    private static string NormalizePath(string p)
    {
        return p.Replace('\\', '/');
    }

    private static string FolderOf(string assetPath)
    {
        return Path.GetDirectoryName(assetPath).Replace('\\', '/') + "/";
    }
}
#endif