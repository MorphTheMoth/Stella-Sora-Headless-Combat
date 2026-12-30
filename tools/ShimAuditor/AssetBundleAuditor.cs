using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using dnlib.DotNet;
using StellaSoraHeadless.Host;

namespace ShimAuditor;

public static class AssetBundleAuditor
{
    private static readonly HashSet<AssetClassID> PureArtClassIds = new()
    {
        AssetClassID.Mesh,
        AssetClassID.Texture2D,
        AssetClassID.Material,
        AssetClassID.Shader,
        AssetClassID.ParticleSystem,
        AssetClassID.ParticleSystemRenderer,
        AssetClassID.AudioClip,
        AssetClassID.AssetBundle,
        AssetClassID.MonoScript,
        AssetClassID.MeshFilter,
        AssetClassID.MeshRenderer,
        AssetClassID.SkinnedMeshRenderer,
        AssetClassID.TrailRenderer,
        AssetClassID.LineRenderer,
        AssetClassID.Light,
        AssetClassID.Camera,
        AssetClassID.Canvas,
        AssetClassID.CanvasRenderer,
        AssetClassID.Sprite,
        AssetClassID.Font,
        AssetClassID.ShaderVariantCollection,
        AssetClassID.Cubemap,
        AssetClassID.RenderTexture,
        AssetClassID.Flare,
        AssetClassID.LightmapSettings,
        AssetClassID.RenderSettings,
        AssetClassID.NavMeshSettings,
        AssetClassID.PreloadData,
        AssetClassID.RectTransform,
        AssetClassID.CanvasGroup,
        AssetClassID.AudioSource,
        AssetClassID.AudioListener,
        AssetClassID.Texture3D,
        AssetClassID.VideoClip,
        AssetClassID.Avatar,
        AssetClassID.SpriteRenderer,
        AssetClassID.LightProbes,
        AssetClassID.ReflectionProbe,
        AssetClassID.LODGroup
    };

    private static readonly HashSet<string> UnityHeaderFields = new(StringComparer.Ordinal)
    {
        "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
        "m_GameObject", "m_Enabled", "m_EditorHideFlags", "m_Script", "m_Name", "m_EditorClassIdentifier"
    };

    private static readonly string[] IgnoredBundleSuffixes =
    {
        "_textures.unity3d", "_materials.unity3d", "_models.unity3d",
        "_towerdefense.unity3d", "_breakout.unity3d", "_fx.unity3d", "_audio.unity3d"
    };

    private static readonly Regex CharBundlePrefixRegex = new(@"^(char_\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MonsBundlePrefixRegex = new(@"^(mons_\d+[^_]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static HashSet<string> CollectBundleFileNames(HeadlessPaths paths)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths == null) return names;
        AddDir(paths.PatchedBundlesDir, names);
        AddDir(paths.InstallResourceDir, names);
        return names;

        static void AddDir(string dir, HashSet<string> target)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*.unity3d"))
                target.Add(Path.GetFileName(f));
        }
    }

    public static void Run(
        ModuleDefMD hotfix,
        ShimInspector inspector,
        HeadlessPaths paths,
        bool skipBundles,
        string bundleScope,
        AuditReport report)
    {
        var abReport = report.AssetBundles;
        abReport.BundleScope = bundleScope;

        // 1. Always run static combat MonoBehaviour / ScriptableObject serialized field schema scan.
        RunStaticFieldSchemaScan(hotfix, inspector, abReport);

        if (!skipBundles && paths != null)
        {
            RunLiveBundleScan(hotfix, inspector, paths, bundleScope, abReport);
        }

        // Update scorecard.
        var sc = report.Scorecard;
        sc.AssetBundleFieldSchemaGaps = abReport.StaticFieldSchemaGaps.Count;
        sc.AssetBundleSiblingGaps = abReport.SiblingBundleGaps.Count;
        sc.AssetBundleDroppedGameplayClasses = abReport.DroppedGameplayClasses.Count;
        sc.AssetBundleUnresolvedScripts = abReport.UnresolvedScripts.Count;
        sc.AssetBundleTypeTreeMismatches = abReport.TypeTreeMismatches.Count;
    }

    private static void RunStaticFieldSchemaScan(ModuleDefMD hotfix, ShimInspector inspector, AssetBundleAuditReport abReport)
    {
        var typeMap = hotfix.GetTypes().ToDictionary(t => t.FullName, t => t, StringComparer.Ordinal);
        var buckets = new Dictionary<(string FieldType, string Category, string Detail), List<string>>();

        foreach (var td in hotfix.GetTypes())
        {
            if (!IsCombatUnitySerializedType(td, typeMap))
                continue;

            foreach (var f in td.Fields)
            {
                if (f.IsStatic || f.IsInitOnly) continue;
                bool isSerialized = f.IsPublic || f.CustomAttributes.Any(a => a.AttributeType.Name.String == "SerializeField");
                if (!isSerialized) continue;

                var unwrapped = UnwrapCollectionType(f.FieldType);
                if (unwrapped == null) continue;
                string fn = unwrapped.FullName;

                if (AssetBundleHydrator.ExplicitlyHandledFieldTypes.Contains(fn))
                    continue;

                if (IsEnumType(unwrapped, typeMap))
                    continue;

                // Focus on external Unity / TrueSync / Pathfinding / Game types where ConvertFieldValue may drop or mis-hydrate data.
                if (fn.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                    fn.StartsWith("Unity.", StringComparison.Ordinal) ||
                    fn.StartsWith("TrueSync.", StringComparison.Ordinal) ||
                    fn.StartsWith("Pathfinding.", StringComparison.Ordinal))
                {
                    var (category, detail) = ClassifyFieldTypeGap(fn);
                    if (category == null)
                        continue;

                    var key = (fn, category, detail);
                    if (!buckets.TryGetValue(key, out var list))
                        buckets[key] = list = new List<string>();
                    list.Add($"{td.FullName}.{f.Name.String}");
                }
            }
        }

        abReport.StaticFieldSchemaGaps = buckets
            .Select(kv => new StaticFieldSchemaGap
            {
                FieldType = kv.Key.FieldType,
                Category = kv.Key.Category,
                Detail = kv.Key.Detail,
                FieldCount = kv.Value.Count,
                SampleFields = kv.Value.OrderBy(x => x, StringComparer.Ordinal).Take(6).ToList()
            })
            .OrderByDescending(g => g.Category == "UnhandledValueOrData")
            .ThenByDescending(g => g.FieldCount)
            .ToList();
    }

    private static (string Category, string Detail) ClassifyFieldTypeGap(string fieldTypeFullName)
    {
        return fieldTypeFullName switch
        {
            "UnityEngine.GameObject" => ("SupportedPPtr", "Hydrated via GameObject AssetClassID."),
            "UnityEngine.Transform" => ("SupportedPPtr", "Hydrated via Transform AssetClassID."),
            "UnityEngine.Collider" or "UnityEngine.BoxCollider" or "UnityEngine.SphereCollider" or "UnityEngine.CapsuleCollider"
                => ("SupportedPPtr", "Box/Sphere/Capsule colliders supported; MeshCollider is NOT in SupportedAssetClassIds."),
            "UnityEngine.Animator" or "UnityEngine.AnimationClip" or "UnityEngine.AnimatorOverrideController"
                => ("SupportedPPtr", "Hydrated via AssetBundleHydrator switch."),
            "UnityEngine.RuntimeAnimatorController"
                => ("UnsupportedPPtrClass", "AnimatorOverrideController is supported, but AssetClassID.AnimatorController is dropped by SupportedAssetClassIds."),
            "UnityEngine.AvatarMask"
                => ("UnsupportedPPtrClass", "AssetClassID.AvatarMask is not in SupportedAssetClassIds."),
            "UnityEngine.LineRenderer" or "UnityEngine.Material"
                => ("VisualIgnoredPPtr", "Presentation-only asset class dropped intentionally."),
            "UnityEngine.AnimationCurve"
                => ("UnhandledValueOrData", "Not in ExplicitlyHandledFieldTypes; Unity serializes m_Curve[] while shim field layout may differ."),
            "UnityEngine.Gradient"
                => ("UnhandledValueOrData", "Not in ExplicitlyHandledFieldTypes; visual color gradient."),
            "UnityEngine.Color" or "UnityEngine.Color32"
                => ("UnhandledValueOrData", "Not in ExplicitlyHandledFieldTypes; falls through to nested field reflection (usually r,g,b,a)."),
            "TrueSync.TSVector2"
                => ("NestedReflectionCheck", "Not in ExplicitlyHandledFieldTypes; relies on nested reflection for x/y FP fields."),
            "TrueSync.TSAnimationCurve"
                => ("NestedReflectionCheck", "Not in ExplicitlyHandledFieldTypes; relies on nested reflection for m_keys/m_preWrapMode/m_postWrapMode."),
            "TrueSync.TSQuaternion"
                => ("NestedReflectionCheck", "Not in ExplicitlyHandledFieldTypes; relies on nested reflection for x/y/z/w FP fields."),
            "Pathfinding.NavmeshCut" or "Pathfinding.NavmeshAdd"
                => ("MonoBehaviourPPtr", "Hydrated only if MonoBehaviour m_Script resolves and serialized fields match TypeTree."),
            _ => ("OtherExternal", "Not in ExplicitlyHandledFieldTypes; check nested field reflection compatibility.")
        };
    }

    private static bool IsCombatUnitySerializedType(TypeDef td, Dictionary<string, TypeDef> typeMap)
    {
        string fn = td.FullName;
        if (fn.Contains("UI") || fn.Contains("HUD") || fn.Contains("Dorm") || fn.Contains("Camera") ||
            fn.Contains("FX") || fn.Contains("Audio") || fn.Contains("Story") || fn.Contains("Debug") ||
            fn.Contains("Indicator") || fn.Contains("Blob") || fn.Contains("Feedback") || fn.Contains("Timeline") ||
            fn.Contains("MiniMap") || fn.Contains("TowerDefense") || fn.Contains("Vampire"))
            return false;

        bool nameMatches = fn.StartsWith("Adventure", StringComparison.Ordinal) ||
                           fn.StartsWith("Actor", StringComparison.Ordinal) ||
                           fn.StartsWith("PlayerAdventure", StringComparison.Ordinal) ||
                           fn.StartsWith("MonsterAdventure", StringComparison.Ordinal) ||
                           fn.StartsWith("Combo", StringComparison.Ordinal) ||
                           fn.StartsWith("WeaponFeature", StringComparison.Ordinal) ||
                           fn.StartsWith("AreaEffect", StringComparison.Ordinal) ||
                           fn.StartsWith("Deterministic", StringComparison.Ordinal) ||
                           fn.StartsWith("Trigger", StringComparison.Ordinal) ||
                           fn.StartsWith("ScoreBoss", StringComparison.Ordinal) ||
                           fn.StartsWith("MonsterSpawn", StringComparison.Ordinal) ||
                           fn.StartsWith("PlayerSpawn", StringComparison.Ordinal) ||
                           fn.StartsWith("HitBox", StringComparison.Ordinal) ||
                           fn.StartsWith("Logic", StringComparison.Ordinal);

        if (!nameMatches) return false;

        var cur = td;
        for (int depth = 0; cur != null && depth < 10; depth++)
        {
            if (cur.BaseType == null) return false;
            string bn = cur.BaseType.FullName;
            if (bn == "UnityEngine.MonoBehaviour" || bn == "UnityEngine.ScriptableObject")
                return true;
            if (!typeMap.TryGetValue(ShimInspector.NormalizeBaseTypeFullName(cur.BaseType), out cur))
                return false;
        }
        return false;
    }

    private static TypeSig UnwrapCollectionType(TypeSig sig)
    {
        while (sig != null)
        {
            if (sig is SZArraySig sz) { sig = sz.Next; continue; }
            if (sig is GenericInstSig gi && gi.GenericType.FullName == "System.Collections.Generic.List`1" && gi.GenericArguments.Count == 1)
            {
                sig = gi.GenericArguments[0];
                continue;
            }
            return sig;
        }
        return null;
    }

    private static bool IsEnumType(TypeSig sig, Dictionary<string, TypeDef> hotfixTypes)
    {
        if (sig == null) return false;
        if (hotfixTypes.TryGetValue(sig.FullName, out var td))
            return td.IsEnum;
        if (sig.IsValueType && sig.FullName.Contains("Enum", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static void RunLiveBundleScan(
        ModuleDefMD hotfix,
        ShimInspector inspector,
        HeadlessPaths paths,
        string bundleScope,
        AssetBundleAuditReport abReport)
    {
        var sw = Stopwatch.StartNew();
        abReport.LiveScanExecuted = true;

        // Build overlaid file map (PatchedBundlesDir overrides InstallResourceDir).
        var bundleFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(paths.InstallResourceDir))
        {
            foreach (var f in Directory.EnumerateFiles(paths.InstallResourceDir, "*.unity3d"))
                bundleFiles[Path.GetFileName(f)] = f;
        }
        if (Directory.Exists(paths.PatchedBundlesDir))
        {
            foreach (var f in Directory.EnumerateFiles(paths.PatchedBundlesDir, "*.unity3d"))
                bundleFiles[Path.GetFileName(f)] = f;
        }

        if (bundleFiles.Count == 0)
        {
            abReport.ScanErrors.Add("No .unity3d bundles found in PatchedBundlesDir or InstallResourceDir.");
            return;
        }

        // Load routing rule count from res_meta.unity3d using AssetBundleHydrator itself.
        if (bundleFiles.ContainsKey("res_meta.unity3d"))
        {
            try
            {
                using var hydrator = new AssetBundleHydrator(paths);
                abReport.RoutingRuleCount = hydrator.RouteRules.Count;
            }
            catch (Exception ex)
            {
                abReport.ScanErrors.Add($"Failed reading res_meta routing rules: {ex.Message}");
            }
        }

        bool scanAll = string.Equals(bundleScope, "all", StringComparison.OrdinalIgnoreCase);

        // Determine index set (include sibling art/fx/anim/buff headers for accurate CAB resolution)
        // and deep-scan set (combat bundles by default).
        var indexList = new List<(string FileName, string FullPath)>();
        var scanList = new List<(string FileName, string FullPath)>();

        foreach (var (fileName, fullPath) in bundleFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            string lower = fileName.ToLowerInvariant();
            bool is2dOrStory = !scanAll && (
                lower.StartsWith("char_2d_", StringComparison.Ordinal) ||
                lower.StartsWith("char_avg_", StringComparison.Ordinal) ||
                lower.StartsWith("char_l2d_", StringComparison.Ordinal) ||
                lower.StartsWith("char_sd_", StringComparison.Ordinal));
            bool isCombatFamily = scanAll || (!is2dOrStory && (
                lower.StartsWith("char_", StringComparison.Ordinal)
                || lower.StartsWith("mons_", StringComparison.Ordinal)
                || lower.StartsWith("adventure", StringComparison.Ordinal)
                || lower.StartsWith("roguelike_2_miniboss_005", StringComparison.Ordinal)
                || lower.StartsWith("scoreboss", StringComparison.Ordinal)
                || lower.StartsWith("training", StringComparison.Ordinal)
                || lower == "res_meta.unity3d"));

            if (!isCombatFamily) continue;
            indexList.Add((fileName, fullPath));

            bool skipArt = !scanAll && IgnoredBundleSuffixes.Any(s => lower.EndsWith(s, StringComparison.OrdinalIgnoreCase));
            if (!skipArt)
                scanList.Add((fileName, fullPath));
        }

        // Pass 1: Fast header-only CAB index (unpackIfCompressed: false).
        var cabToBundle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var amIndex = new AssetsManager();
        int idxCount = 0;
        foreach (var (fileName, fullPath) in indexList)
        {
            try
            {
                var bun = amIndex.LoadBundleFile(fullPath, false);
                foreach (var dir in bun.file.BlockAndDirInfo.DirectoryInfos)
                {
                    if (dir.Name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
                    {
                        string normCab = Path.GetFileName(dir.Name.Replace('\\', '/')).ToLowerInvariant();
                        cabToBundle[normCab] = fileName;
                    }
                }
            }
            catch (Exception ex)
            {
                if (abReport.ScanErrors.Count < 20)
                    abReport.ScanErrors.Add($"Header index failed for {fileName}: {ex.Message}");
            }

            idxCount++;
            if (idxCount % 50 == 0)
                amIndex.UnloadAll();
        }
        amIndex.UnloadAll();
        abReport.IndexedBundleCount = indexList.Count;

        // Precompute Hotfix CLR field lookup for fast TypeTree-vs-CLR comparison.
        var hotfixTypes = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
        foreach (var td in hotfix.GetTypes())
            hotfixTypes[td.FullName] = td;

        var supportedCounts = new Dictionary<AssetClassID, (int Count, HashSet<string> Bundles)>();
        var droppedGameplay = new Dictionary<AssetClassID, (int Count, HashSet<string> Bundles)>();
        var droppedArt = new Dictionary<AssetClassID, (int Count, HashSet<string> Bundles)>();
        var unresolvedScripts = new Dictionary<string, (int Count, HashSet<string> Bundles)>(StringComparer.Ordinal);
        var siblingGaps = new Dictionary<(string SourcePattern, string TargetSuffix, bool MissingOnDisk), (int Count, HashSet<string> Samples)>();
        var typeTreeMismatches = new Dictionary<(string ClrType, string FieldName, string TreeType, string Kind), (int Count, HashSet<string> Bundles)>();
        var checkedScriptFields = new HashSet<string>(StringComparer.Ordinal);
        int resolvedScripts = 0;
        int ignoredScripts = 0;

        // Pass 2: Inspect combat bundles, unloading every 25 bundles to bound memory.
        var am = new AssetsManager();
        int scanned = 0;
        foreach (var (fileName, fullPath) in scanList)
        {
            scanned++;
            try
            {
                var bun = am.LoadBundleFile(fullPath, true);
                string bundleBase = Path.GetFileNameWithoutExtension(fileName);

                for (int di = 0; di < bun.file.BlockAndDirInfo.DirectoryInfos.Count; di++)
                {
                    var dir = bun.file.BlockAndDirInfo.DirectoryInfos[di];
                    if (dir.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                        dir.Name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                        continue;

                    AssetsFileInstance afi;
                    try { afi = am.LoadAssetsFileFromBundle(bun, di, loadDeps: false); }
                    catch { continue; }

                    // 2a. External CAB / sibling-bundle pre-open coverage check.
                    CheckExternalCabs(afi, bundleBase, fileName, cabToBundle, bundleFiles, siblingGaps);

                    // 2b. AssetClassID counts (supported vs dropped gameplay vs dropped art).
                    var scriptCache = new Dictionary<long, (string FullName, string Namespace, string ClassName)>();
                    foreach (var info in afi.file.AssetInfos)
                    {
                        var cid = (AssetClassID)info.TypeId;
                        if (AssetBundleHydrator.SupportedAssetClassIds.Contains(cid))
                            AddClassCount(supportedCounts, cid, fileName);
                        else if (PureArtClassIds.Contains(cid))
                            AddClassCount(droppedArt, cid, fileName);
                        else
                            AddClassCount(droppedGameplay, cid, fileName);
                    }

                    // 2c. Cache local MonoScripts for m_Script lookup.
                    foreach (var sInfo in afi.file.GetAssetsOfType(AssetClassID.MonoScript))
                    {
                        try
                        {
                            var sbf = am.GetBaseField(afi, sInfo);
                            if (sbf == null) continue;
                            string ns = sbf["m_Namespace"].AsString ?? "";
                            string cn = sbf["m_ClassName"].AsString ?? "";
                            string fn = string.IsNullOrEmpty(ns) ? cn : $"{ns}.{cn}";
                            scriptCache[sInfo.PathId] = (fn, ns, cn);
                        }
                        catch { }
                    }

                    // 2d. Inspect MonoBehaviours for script resolution & TypeTree-vs-CLR field mismatches.
                    foreach (var mbInfo in afi.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
                    {
                        AssetTypeValueField bf;
                        try { bf = am.GetBaseField(afi, mbInfo); }
                        catch { continue; }
                        if (bf == null || bf.IsDummy) continue;

                        var sp = bf["m_Script"];
                        if (sp.IsDummy || sp["m_FileID"].AsInt != 0)
                            continue; // external MonoScript lives in another bundle; skip unless local.

                        long spid = sp["m_PathID"].AsLong;
                        if (!scriptCache.TryGetValue(spid, out var script) || string.IsNullOrEmpty(script.ClassName))
                            continue;

                        if ((!string.IsNullOrEmpty(script.Namespace) && AssetBundleHydrator.IgnoredNamespaces.Any(p => script.Namespace.StartsWith(p, StringComparison.Ordinal))) ||
                            AssetBundleHydrator.IgnoredClassNames.Contains(script.ClassName))
                        {
                            ignoredScripts++;
                            continue;
                        }

                        TypeDef hotfixTd = hotfixTypes.GetValueOrDefault(script.FullName);
                        bool resolvedInAot = hotfixTd == null && ResolveShimTypeExists(script.FullName, inspector);
                        if (hotfixTd == null && !resolvedInAot)
                        {
                            if (!unresolvedScripts.TryGetValue(script.FullName, out var u))
                                unresolvedScripts[script.FullName] = u = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                            u.Count++;
                            if (u.Bundles.Count < 5) u.Bundles.Add(fileName);
                            unresolvedScripts[script.FullName] = u;
                            continue;
                        }

                        resolvedScripts++;
                        if (hotfixTd != null && checkedScriptFields.Add(script.FullName))
                        {
                            CompareTypeTreeWithHotfixType(bf, hotfixTd, hotfixTypes, fileName, typeTreeMismatches);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (abReport.ScanErrors.Count < 20)
                    abReport.ScanErrors.Add($"Scan failed for {fileName}: {ex.Message}");
            }

            if (scanned % 25 == 0)
                am.UnloadAll();
        }
        am.UnloadAll();
        sw.Stop();

        abReport.ScannedBundleCount = scanned;
        abReport.ScanElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
        abReport.ResolvedScriptCount = resolvedScripts;
        abReport.IgnoredScriptCount = ignoredScripts;

        abReport.SupportedClassCounts = ToSortedClassCounts(supportedCounts);
        abReport.DroppedGameplayClasses = ToSortedClassCounts(droppedGameplay);
        abReport.DroppedArtClasses = ToSortedClassCounts(droppedArt);
        abReport.UnresolvedScripts = unresolvedScripts
            .Select(kv => new ScriptResolutionEntry
            {
                ScriptFullName = kv.Key,
                Count = kv.Value.Count,
                SampleBundles = kv.Value.Bundles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .OrderByDescending(x => x.Count)
            .ToList();
        abReport.SiblingBundleGaps = siblingGaps
            .Select(kv => new SiblingBundleGap
            {
                SourcePattern = kv.Key.SourcePattern,
                TargetSuffix = kv.Key.TargetSuffix,
                MissingOnDisk = kv.Key.MissingOnDisk,
                OccurrenceCount = kv.Value.Count,
                SamplePairs = kv.Value.Samples.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .OrderByDescending(x => x.MissingOnDisk)
            .ThenByDescending(x => x.OccurrenceCount)
            .ToList();
        abReport.TypeTreeMismatches = typeTreeMismatches
            .Select(kv => new TypeTreeFieldMismatch
            {
                ClrType = kv.Key.ClrType,
                FieldName = kv.Key.FieldName,
                TreeFieldType = kv.Key.TreeType,
                Kind = kv.Key.Kind,
                OccurrenceCount = kv.Value.Count,
                SampleBundles = kv.Value.Bundles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .OrderByDescending(x => x.OccurrenceCount)
            .ThenBy(x => x.ClrType, StringComparer.Ordinal)
            .ToList();
    }

    private static void CheckExternalCabs(
        AssetsFileInstance afi,
        string sourceBase,
        string sourceFileName,
        Dictionary<string, string> cabToBundle,
        Dictionary<string, string> allBundleFiles,
        Dictionary<(string, string, bool), (int Count, HashSet<string> Samples)> gaps)
    {
        // Only check combo / config / weapon / scene bundles where Hydrator pre-opens siblings.
        var matchingRule = AssetBundleHydrator.ComboSiblingSuffixRules
            .FirstOrDefault(r => sourceBase.EndsWith(r.TriggerSuffix, StringComparison.OrdinalIgnoreCase));
        bool isScene = sourceBase.Equals("adventuremodulescene", StringComparison.OrdinalIgnoreCase);

        if (matchingRule.TriggerSuffix == null && !isScene)
            return;

        string sourcePrefix = matchingRule.TriggerSuffix != null
            ? sourceBase.Substring(0, sourceBase.Length - matchingRule.TriggerSuffix.Length)
            : sourceBase;

        var preOpenedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (matchingRule.TriggerSuffix != null)
        {
            foreach (var suf in matchingRule.SiblingSuffixes)
                preOpenedTargets.Add(sourcePrefix + suf + ".unity3d");
        }
        if (isScene)
            preOpenedTargets.Add(sourceBase + "_assets.unity3d");

        foreach (var ext in afi.file.Metadata.Externals)
        {
            string path = ext.PathName ?? "";
            if (string.IsNullOrEmpty(path) ||
                path.Contains("unity default resources", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("unity_builtin_extra", StringComparison.OrdinalIgnoreCase))
                continue;

            string normCab = Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant();
            if (!normCab.StartsWith("cab-", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!cabToBundle.TryGetValue(normCab, out string targetFileName))
            {
                string srcPat = matchingRule.TriggerSuffix != null ? NormalizeBundlePattern(sourceBase) : sourceBase;
                RecordGap(gaps, srcPat, "<unknown-cab>", true, $"{sourceFileName} -> {normCab}");
                continue;
            }

            if (targetFileName.Equals(sourceFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (preOpenedTargets.Contains(targetFileName))
                continue;

            string targetBase = Path.GetFileNameWithoutExtension(targetFileName);
            string targetSuffix = targetBase.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase)
                ? (targetBase.Length == sourcePrefix.Length ? "<base>" : targetBase.Substring(sourcePrefix.Length))
                : NormalizeBundlePattern(targetBase);

            string sourcePattern = matchingRule.TriggerSuffix != null ? NormalizeBundlePattern(sourceBase) : sourceBase;
            bool missingOnDisk = !allBundleFiles.ContainsKey(targetFileName);
            RecordGap(gaps, sourcePattern, targetSuffix, missingOnDisk, $"{sourceFileName} -> {targetFileName}");
        }
    }

    private static string NormalizeBundlePattern(string bundleBase)
    {
        var cm = CharBundlePrefixRegex.Match(bundleBase);
        if (cm.Success)
            return "char_*" + bundleBase.Substring(cm.Groups[1].Length);
        var mm = MonsBundlePrefixRegex.Match(bundleBase);
        if (mm.Success)
            return "mons_*" + bundleBase.Substring(mm.Groups[1].Length);
        return bundleBase;
    }

    private static void RecordGap(
        Dictionary<(string, string, bool), (int Count, HashSet<string> Samples)> gaps,
        string srcPat,
        string targetSuf,
        bool missing,
        string sample)
    {
        var key = (srcPat, targetSuf, missing);
        if (!gaps.TryGetValue(key, out var cur))
            cur = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        cur.Count++;
        if (cur.Samples.Count < 4) cur.Samples.Add(sample);
        gaps[key] = cur;
    }

    private static void CompareTypeTreeWithHotfixType(
        AssetTypeValueField bf,
        TypeDef hotfixTd,
        Dictionary<string, TypeDef> hotfixTypes,
        string bundleFileName,
        Dictionary<(string, string, string, string), (int Count, HashSet<string> Bundles)> mismatches)
    {
        var clrFields = new HashSet<string>(StringComparer.Ordinal);
        var cur = hotfixTd;
        for (int depth = 0; cur != null && depth < 12; depth++)
        {
            foreach (var f in cur.Fields)
            {
                if (!f.IsStatic && !f.IsInitOnly)
                    clrFields.Add(f.Name.String);
            }
            if (cur.BaseType == null) break;
            if (!hotfixTypes.TryGetValue(ShimInspector.NormalizeBaseTypeFullName(cur.BaseType), out cur))
                break;
        }

        // Ignore fields inherited from AOT MonoBehaviour/Component/Object when we stopped at AOT base.
        foreach (var child in bf.Children)
        {
            string fname = child.FieldName ?? "";
            if (string.IsNullOrEmpty(fname) || UnityHeaderFields.Contains(fname))
                continue;
            string ttype = child.TypeName ?? "";

            if (!clrFields.Contains(fname))
            {
                // Skip fields that may live in an AOT base class (e.g., RichAI / AIBase / MonoBehaviour) unless it's clearly a Hotfix mismatch.
                if (hotfixTd.BaseType != null && !hotfixTypes.ContainsKey(ShimInspector.NormalizeBaseTypeFullName(hotfixTd.BaseType)) &&
                    hotfixTd.BaseType.FullName != "UnityEngine.MonoBehaviour" &&
                    hotfixTd.BaseType.FullName != "UnityEngine.ScriptableObject")
                    continue;

                AddMismatch(mismatches, hotfixTd.FullName, fname, ttype, "MissingOnClr", bundleFileName);
            }
            else if ((ttype == "AnimationCurve" && !AssetBundleHydrator.ExplicitlyHandledFieldTypes.Contains("UnityEngine.AnimationCurve")) ||
                     (ttype == "Gradient" && !AssetBundleHydrator.ExplicitlyHandledFieldTypes.Contains("UnityEngine.Gradient")))
            {
                AddMismatch(mismatches, hotfixTd.FullName, fname, ttype, "UnhandledTreeType", bundleFileName);
            }
        }
    }

    private static void AddMismatch(
        Dictionary<(string, string, string, string), (int Count, HashSet<string> Bundles)> dict,
        string clrType,
        string fieldName,
        string treeType,
        string kind,
        string bundle)
    {
        var key = (clrType, fieldName, treeType, kind);
        if (!dict.TryGetValue(key, out var cur))
            cur = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        cur.Count++;
        if (cur.Bundles.Count < 4) cur.Bundles.Add(bundle);
        dict[key] = cur;
    }

    private static bool ResolveShimTypeExists(string fullName, ShimInspector inspector)
    {
        foreach (var asm in ShimInspector.Tier2ShimAssemblies)
        {
            if (inspector.TypeExists(asm, fullName))
                return true;
        }
        return false;
    }

    private static void AddClassCount(Dictionary<AssetClassID, (int Count, HashSet<string> Bundles)> dict, AssetClassID cid, string bundle)
    {
        if (!dict.TryGetValue(cid, out var cur))
            cur = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        cur.Count++;
        if (cur.Bundles.Count < 4) cur.Bundles.Add(bundle);
        dict[cid] = cur;
    }

    private static List<AssetClassCount> ToSortedClassCounts(Dictionary<AssetClassID, (int Count, HashSet<string> Bundles)> dict)
    {
        return dict.Select(kv => new AssetClassCount
        {
            ClassName = kv.Key.ToString(),
            ClassId = (int)kv.Key,
            Count = kv.Value.Count,
            SampleBundles = kv.Value.Bundles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
        })
        .OrderByDescending(x => x.Count)
        .ToList();
    }
}
