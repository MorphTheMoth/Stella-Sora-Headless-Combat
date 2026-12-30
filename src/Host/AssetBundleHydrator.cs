using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using TrueSync;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Hydrates Unity GameObjects, Transforms, colliders, AnimationClips, TextAssets,
/// and combat MonoBehaviour/ScriptableObjects directly from live .unity3d bundles
/// (PatchedBundlesDir overlay over InstallResourceDir) with zero file copies.
/// </summary>
public sealed class AssetBundleHydrator : IDisposable
{
    public sealed class RouteRule
    {
        public int Priority;
        public string AssetRootPath = "";
        public int BundleMapPatternType;
        public string BundleMapPattern = "";
        public int BundleMapSubdivisionLevel;
    }

    private readonly HeadlessPaths _paths;
    private readonly BundleManifestResolver _bundleResolver;
    private readonly Assembly _hotfixAssembly;
    private readonly AssetsManager _am = new();
    private readonly List<RouteRule> _routes = new();
    private readonly Dictionary<string, string> _bundlePathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssetsFileInstance> _cabMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _cabBundlePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BundleFileInstance> _loadedBundles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, List<long>>> _containerMaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string cab, long pathId), object> _objectCache = new();
    private readonly Dictionary<string, Type> _typeCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cabIndexBuiltFor = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unresolvableCabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingProjectileReferences = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingAssetWarnings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hydratorWarnings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AssetsFileInstance> _sceneFiles = new();

    private static readonly object GlobalCabLock = new();
    private static string _globalCabIndexKey;
    private static Dictionary<string, string> _globalCabToBundlePath;

    private static readonly string[] LazyCabExcludedPrefixes =
    {
        "char_2d_", "char_avg_", "char_l2d_", "char_sd_"
    };

    private static readonly string[] LazyCabExcludedSuffixes =
    {
        "_textures.unity3d", "_materials.unity3d", "_models.unity3d",
        "_towerdefense.unity3d", "_breakout.unity3d", "_audio.unity3d"
    };

    private static readonly string[] IgnoredPPtrTypePrefixes =
    {
        "UnityEngine.Material", "UnityEngine.Shader", "UnityEngine.Texture",
        "UnityEngine.Mesh", "UnityEngine.AudioClip", "UnityEngine.Sprite",
        "UnityEngine.ParticleSystem", "UnityEngine.Renderer", "UnityEngine.MeshRenderer",
        "UnityEngine.SkinnedMeshRenderer", "UnityEngine.LineRenderer", "UnityEngine.TrailRenderer",
        "UnityEngine.Light", "UnityEngine.Camera"
    };

    public static readonly IReadOnlyList<string> IgnoredNamespaces = new[]
    {
        "UnityEngine.UI", "TMPro", "UnityEngine.Rendering", "UnityEngine.Audio", "Cinemachine", "Spine", "Coffee.UIExtensions",
        "MagicaCloth", "UnityEngine.Timeline", "PostProcess", "E3DMeshPainter", "Game.Graphics", "UnityEngine.EventSystems",
        "AK.Wwise", "UnityEngine.Events"
    };

    public static readonly IReadOnlyList<string> IgnoredClassNames = new[]
    {
        "MeshRenderer", "SkinnedMeshRenderer", "MeshFilter", "ParticleSystem", "ParticleSystemRenderer",
        "TrailRenderer", "LineRenderer", "Light", "Camera", "AudioSource", "AudioListener",
        "Canvas", "CanvasRenderer", "GraphicRaycaster", "CanvasScaler", "Image", "Text", "Button",
        "AdventureModuleDebugHelper",
        "OcclusionRendererTransparentOccluder", "OcclusionRendererOccluder",
        "CinemachineShot", "CinemachineTrack", "CinemachineTouchInputMapper",
        "AkGameObj", "AkTimelineEventPlayable", "AkTimelineEventTrack",
        "BillboardObject", "DrawMeshInstanceBatcher", "SceneFogOverride", "ProFlareBatch",
        "AdventureHighlightBlob", "AdventureShadowBlob",
        // Stripped debug/statistics MonoBehaviours left in AdventureModuleScene (0 refs in Hotfix.dll).
        "AdventureStatisticsBattleManager", "AdventureStatisticsManager", "DesignerBattleLogManager"
    };

    public static readonly IReadOnlySet<AssetClassID> SupportedAssetClassIds = new HashSet<AssetClassID>
    {
        AssetClassID.GameObject,
        AssetClassID.Transform,
        AssetClassID.BoxCollider,
        AssetClassID.SphereCollider,
        AssetClassID.CapsuleCollider,
        AssetClassID.MeshCollider,
        AssetClassID.Rigidbody,
        AssetClassID.PlayableDirector,
        AssetClassID.AnimationClip,
        AssetClassID.Animator,
        AssetClassID.AnimatorController,
        AssetClassID.AnimatorOverrideController,
        AssetClassID.AvatarMask,
        AssetClassID.TextAsset,
        AssetClassID.MonoBehaviour
    };

    // Verified presentation/scene/constraint AssetClassIDs across 1,493 combat bundles (shim-audit.md §5).
    private static readonly HashSet<AssetClassID> IgnoredAssetClassIds = new()
    {
        (AssetClassID)20,         // Camera
        (AssetClassID)21,         // Material
        (AssetClassID)23,         // MeshRenderer
        (AssetClassID)28,         // Texture2D
        (AssetClassID)29,         // OcclusionCullingSettings
        (AssetClassID)33,         // MeshFilter
        (AssetClassID)43,         // Mesh
        (AssetClassID)48,         // Shader
        (AssetClassID)81,         // AudioListener
        (AssetClassID)82,         // AudioSource
        (AssetClassID)83,         // AudioClip
        (AssetClassID)89,         // Cubemap
        (AssetClassID)90,         // Avatar
        (AssetClassID)96,         // TrailRenderer
        (AssetClassID)104,        // RenderSettings
        (AssetClassID)108,        // Light
        (AssetClassID)115,        // MonoScript
        (AssetClassID)120,        // LineRenderer
        (AssetClassID)124,        // Behaviour/FlareLayer
        (AssetClassID)137,        // SkinnedMeshRenderer
        (AssetClassID)142,        // AssetBundle
        (AssetClassID)150,        // PreloadData
        (AssetClassID)157,        // LightmapSettings
        (AssetClassID)196,        // NavMeshSettings
        (AssetClassID)198,        // ParticleSystem
        (AssetClassID)199,        // ParticleSystemRenderer
        (AssetClassID)213,        // Sprite
        (AssetClassID)215,        // ReflectionProbe
        (AssetClassID)222,        // CanvasRenderer
        (AssetClassID)223,        // Canvas
        (AssetClassID)224,        // RectTransform
        (AssetClassID)258,        // LightProbes
        (AssetClassID)330,        // ParticleSystemForceField
        (AssetClassID)363,        // OcclusionCullingData
        (AssetClassID)687078895,  // SpriteAtlas
        (AssetClassID)850595691,  // LightingSettings
        (AssetClassID)1183024399, // LookAtConstraint
        (AssetClassID)1542919678, // StreamingController
        (AssetClassID)1818360608, // PositionConstraint
        (AssetClassID)1818360609, // RotationConstraint
    };

    private static readonly HashSet<string> PresentationFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "fx", "fxPrefab", "trailPrefab", "muzzleFlashPrefab", "hitPrefab", "hittedPrefab",
        "hittedEffectPrefab", "finishPrefab", "explosionPrefab", "effectPrefab",
        "earlyWarningPrefab", "blockFinishFx", "switchInEffect", "switchOutEffect",
        "oneShotEffectPrefab", "pointPrefab"
    };

    private void LogHydratorWarn(string key, string message)
    {
        if (_hydratorWarnings.Add(key))
            UnityEngine.Debug.LogWarning($"[Hydrator WARN] {message}");
    }

    private static bool IsBuiltinOrExcludedExternalPath(string extPath)
    {
        if (string.IsNullOrEmpty(extPath)) return false;
        string lower = extPath.ToLowerInvariant();
        if (lower.Contains("unity default resources") || lower.Contains("unity_builtin_extra") || lower == "audio.unity3d")
            return true;
        string fileName = Path.GetFileName(lower.Replace('\\', '/'));
        return LazyCabExcludedPrefixes.Any(p => fileName.StartsWith(p, StringComparison.Ordinal))
            || LazyCabExcludedSuffixes.Any(s => fileName.EndsWith(s, StringComparison.Ordinal));
    }

    private static bool IsPresentationType(Type type)
    {
        if (type == null) return false;
        string full = type.FullName ?? type.Name;
        if (full == "UnityEngine.Gradient") return true;
        if (IgnoredPPtrTypePrefixes.Any(p => full.StartsWith(p, StringComparison.Ordinal))) return true;
        if (IgnoredNamespaces.Any(p => full.StartsWith(p + ".", StringComparison.Ordinal) || full == p)) return true;
        if (IgnoredClassNames.Contains(type.Name)) return true;
        if (type.Name.StartsWith("AdventureFX", StringComparison.Ordinal)
            || type.Name.StartsWith("AdventureCamera", StringComparison.Ordinal)
            || type.Name.StartsWith("AdventureIndicator", StringComparison.Ordinal)
            || type.Name.StartsWith("Ak", StringComparison.Ordinal)
            || type.Name.StartsWith("Wwise", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool IsPresentationField(Type declaringType, FieldInfo field)
    {
        if (IsPresentationType(declaringType) || IsPresentationType(field.FieldType))
            return true;
        string name = field.Name;
        if (PresentationFieldNames.Contains(name))
            return true;
        return name.Contains("FX", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Material", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Audio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Timeline", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Feedback", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Camera", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Indicator", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Sound", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Gradient", StringComparison.OrdinalIgnoreCase);
    }

    public static readonly IReadOnlyList<(string TriggerSuffix, string[] SiblingSuffixes)> ComboSiblingSuffixRules = new[]
    {
        ("_combos_monster", new[] { "_configs_monster", "_weapons_monster", "_configs", "_weapons", "_animations", "_combos", "_fx" }),
        ("_combos", new[] { "_configs", "_config", "_weapons", "_weapon", "_weapons_monster", "_animations", "_buff", "_soldier", "_fx" }),
        ("_combo", new[] { "_config", "_configs", "_weapon", "_weapons", "_animations", "_animation", "_buff", "_areaeffect", "_soldier", "_fx" })
    };

    public static readonly IReadOnlySet<string> ExplicitlyHandledFieldTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Int32",
        "System.UInt32",
        "System.Int64",
        "System.UInt64",
        "System.Single",
        "System.Double",
        "System.Boolean",
        "System.String",
        "System.Byte",
        "System.Int16",
        "UnityEngine.Vector2",
        "UnityEngine.Vector3",
        "UnityEngine.Vector4",
        "UnityEngine.Quaternion",
        "UnityEngine.Color",
        "UnityEngine.Color32",
        "UnityEngine.AnimationCurve",
        "TrueSync.FP",
        "TrueSync.FDP",
        "TrueSync.TSVector",
        "TrueSync.TSVector2",
        "TrueSync.TSQuaternion"
    };

    public IReadOnlyList<RouteRule> RouteRules => _routes;

    public AssetBundleHydrator(HeadlessPaths paths, Assembly hotfixAssembly = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _bundleResolver = new BundleManifestResolver(_paths);
        _hotfixAssembly = hotfixAssembly;
        LoadRoutingRules();
    }

    public void RegisterWithGameLoaders()
    {
        GameResourceLoader.AssetExistsHandler = ExistsAsset;
        GameResourceLoader.AssetLoadHandler = (name, type) => LoadAsset(name, type);
        GameResourceLoader.SubAssetLoadHandler = (name, sub, type) => LoadAsset(name, type);
        GameResourceLoader.AllSubAssetsLoadHandler = (name, type) => LoadAllSubAssets(name, type);
        SceneLoaderController.SceneLoadHandler = (scenePath, mode) => LoadScene(scenePath, mode);
        SceneLoaderController.SceneAssetLoadHandler = (scenePath, assetName, type) =>
        {
            var bundleName = ResolveBundleNameForScene(scenePath, assetsBundle: true);
            var obj = LoadAssetFromBundle(bundleName, assetName, type);
            if (obj == null)
                UnityEngine.Debug.LogWarning($"[Hydrator] SceneAsset miss: bundle={bundleName} asset={assetName}");
            return obj;
        };
    }

    public string ResolveBundleFilePath(string bundleName)
    {
        if (string.IsNullOrEmpty(bundleName))
            return null;
        string key = bundleName.Trim().ToLowerInvariant();
        if (!key.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase))
            key += ".unity3d";

        if (_bundlePathCache.TryGetValue(key, out var cached))
            return cached;

        string resolved = _bundleResolver.Resolve(key);
        if (resolved != null)
            return _bundlePathCache[key] = resolved;

        // Fallback: check exact without .unity3d
        string bare = Path.GetFileNameWithoutExtension(key);
        resolved = _bundleResolver.Resolve(bare);
        if (resolved != null)
            return _bundlePathCache[key] = resolved;

        return null;
    }

    public string ResolveBundleNameForAsset(string assetPath)
    {
        if (string.IsNullOrEmpty(assetPath))
            return null;
        string normalized = assetPath.Replace('\\', '/');

        foreach (var r in _routes)
        {
            if (normalized.StartsWith(r.AssetRootPath, StringComparison.OrdinalIgnoreCase))
            {
                if (r.BundleMapPatternType == 0)
                    return r.BundleMapPattern;

                string rest = normalized.Substring(r.AssetRootPath.Length);
                var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    return r.BundleMapPattern.Replace("*", "");

                string seg0 = (parts.Length == 1 ? Path.GetFileNameWithoutExtension(parts[0]) : parts[0]).ToLowerInvariant();
                string baseBundle = r.BundleMapPattern.Replace("*", seg0);

                if (r.BundleMapSubdivisionLevel > 0 && parts.Length > 2)
                {
                    var subParts = new List<string> { baseBundle };
                    int maxSub = Math.Min(r.BundleMapSubdivisionLevel, parts.Length - 2);
                    for (int i = 1; i <= maxSub; i++)
                        subParts.Add(parts[i].ToLowerInvariant());
                    string subBundle = string.Join("_", subParts);
                    if (ResolveBundleFilePath(subBundle) != null)
                        return subBundle;
                }
                return baseBundle;
            }
        }

        // Scene fallback
        if (normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(normalized).ToLowerInvariant();

        return null;
    }

    private static string ResolveBundleNameForScene(string scenePath, bool assetsBundle)
    {
        string baseName = Path.GetFileNameWithoutExtension((scenePath ?? "").Replace('\\', '/')).ToLowerInvariant();
        return assetsBundle && !baseName.EndsWith("_assets", StringComparison.OrdinalIgnoreCase)
            ? baseName + "_assets"
            : baseName;
    }

    private void LoadRoutingRules()
    {
        string metaPath = ResolveBundleFilePath("res_meta");
        if (metaPath == null)
            return;

        var afile = OpenBundleAssetsFile(metaPath);
        if (afile == null)
            return;

        foreach (var info in afile.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
        {
            var bf = TryGetBaseField(afile, info);
            if (bf == null) continue;
            var rulesField = bf["assetRouteConfigs"];
            if (rulesField.IsDummy) continue;
            var arr = rulesField["Array"];
            if (arr.IsDummy) continue;
            foreach (var item in arr.Children)
            {
                _routes.Add(new RouteRule
                {
                    Priority = item["Priority"].AsInt,
                    AssetRootPath = item["AssetRootPath"].AsString ?? "",
                    BundleMapPatternType = item["BundleMapPatternType"].AsInt,
                    BundleMapPattern = item["BundleMapPattern"].AsString ?? "",
                    BundleMapSubdivisionLevel = item["BundleMapSubdivisionLevel"].AsInt
                });
            }
            break;
        }

        _routes.Sort((a, b) =>
        {
            int c = b.Priority.CompareTo(a.Priority);
            return c != 0 ? c : b.AssetRootPath.Length.CompareTo(a.AssetRootPath.Length);
        });
    }

    public AssetsFileInstance OpenBundleByName(string bundleName)
    {
        string path = ResolveBundleFilePath(bundleName);
        return path != null ? OpenBundleAssetsFile(path) : null;
    }

    public AssetsFileInstance OpenBundleAssetsFile(string bundlePath)
    {
        string norm = Path.GetFullPath(bundlePath);
        if (_loadedBundles.TryGetValue(norm, out var existingBun))
        {
            AssetsFileInstance firstExisting = null;
            AssetsFileInstance preferredExisting = null;
            foreach (var dir in existingBun.file.BlockAndDirInfo.DirectoryInfos)
            {
                if (dir.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                    dir.Name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                    continue;
                var cab = NormalizeCabName(dir.Name);
                if (_cabMap.TryGetValue(cab, out var afi))
                {
                    firstExisting ??= afi;
                    if (!dir.Name.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase))
                        preferredExisting ??= afi;
                }
            }
            if (preferredExisting != null || firstExisting != null)
                return preferredExisting ?? firstExisting;
        }

        BundleFileInstance bun;
        try
        {
            bun = _am.LoadBundleFile(norm, true);
        }
        catch (Exception ex)
        {
            LogHydratorWarn($"bundle-open:{norm}", $"Failed to open bundle '{Path.GetFileName(norm)}': {ex.Message}");
            return null;
        }
        _loadedBundles[norm] = bun;

        AssetsFileInstance first = null;
        AssetsFileInstance preferred = null;
        for (int i = 0; i < bun.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
        {
            var dir = bun.file.BlockAndDirInfo.DirectoryInfos[i];
            if (dir.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                dir.Name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                continue;

            AssetsFileInstance afi;
            try
            {
                afi = _am.LoadAssetsFileFromBundle(bun, i, loadDeps: false);
            }
            catch (Exception ex)
            {
                LogHydratorWarn($"bundle-afi:{norm}:{dir.Name}", $"Failed to load serialized file '{dir.Name}' from '{Path.GetFileName(norm)}': {ex.Message}");
                continue;
            }
            string cab = NormalizeCabName(dir.Name);
            _cabMap[cab] = afi;
            _cabBundlePaths[cab] = norm;
            BuildContainerMap(afi, cab);
            first ??= afi;
            if (!dir.Name.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase))
                preferred ??= afi;
        }

        return preferred ?? first;
    }

    private static string GetFirstCabName(BundleFileInstance bun)
    {
        foreach (var dir in bun.file.BlockAndDirInfo.DirectoryInfos)
        {
            if (dir.Name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
                return NormalizeCabName(dir.Name);
        }
        return null;
    }

    private static string NormalizeCabName(string name)
    {
        return Path.GetFileName((name ?? "").Replace('\\', '/')).ToLowerInvariant();
    }

    private void BuildContainerMap(AssetsFileInstance afi, string cab)
    {
        if (!_cabIndexBuiltFor.Add(cab))
            return;

        var map = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in afi.file.GetAssetsOfType(AssetClassID.AssetBundle))
        {
            var bf = TryGetBaseField(afi, info);
            if (bf == null) continue;
            var container = bf["m_Container"]["Array"];
            if (container.IsDummy) continue;
            foreach (var entry in container.Children)
            {
                string key = entry["first"].AsString;
                var assetPtr = entry["second"]["asset"];
                long pid = assetPtr["m_PathID"].AsLong;
                if (!string.IsNullOrEmpty(key) && pid != 0)
                {
                    string normKey = key.Replace('\\', '/');
                    if (!map.TryGetValue(normKey, out var list))
                    {
                        list = new List<long>();
                        map[normKey] = list;
                    }
                    if (!list.Contains(pid))
                        list.Add(pid);
                }
            }
        }
        _containerMaps[cab] = map;
    }

    public bool ExistsAsset(string assetPath)
    {
        string bundleName = ResolveBundleNameForAsset(assetPath);
        if (bundleName == null)
            return false;
        var afi = OpenBundleByName(bundleName);
        if (afi == null)
            return false;
        string cab = NormalizeCabName(afi.name);
        if (_containerMaps.TryGetValue(cab, out var map))
        {
            if (map.ContainsKey(assetPath.Replace('\\', '/')))
                return true;
            string fname = Path.GetFileName(assetPath);
            return map.Keys.Any(k => k.EndsWith("/" + fname, StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    private static readonly string[] IgnoredAssetPathTokens =
    {
        "_2d_", "_l2d_", "_avg_", "_sd_", "/UI/", "/Audio/", "/Textures/", "/Materials/", "/Models/", "/Timeline/"
    };

    private static bool IsIgnoredPresentationAsset(string assetPath, Type requestedType)
    {
        if (!string.IsNullOrEmpty(assetPath))
        {
            foreach (var tok in IgnoredAssetPathTokens)
            {
                if (assetPath.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        if (requestedType != null)
        {
            string rtName = requestedType.FullName ?? requestedType.Name;
            if (IgnoredPPtrTypePrefixes.Any(p => rtName.StartsWith(p, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsDirectRelatedResPreloadCaller()
    {
        var st = new System.Diagnostics.StackTrace(skipFrames: 1, fNeedFileInfo: false);
        for (int i = 0; i < st.FrameCount; i++)
        {
            var m = st.GetFrame(i)?.GetMethod();
            var dt = m?.DeclaringType;
            if (dt == null)
                continue;
            string dtName = dt.FullName ?? dt.Name;
            if (dtName.StartsWith("StellaSoraHeadless.Host.AssetBundleHydrator", StringComparison.Ordinal) ||
                dtName == "GameResourceLoader" ||
                dtName == "SceneLoaderController")
                continue;
            return dtName == "AdventureModulePreloadAssetsMrg" && m.Name == "PreloadAssets_RelatedRes";
        }
        return false;
    }

    public Object LoadAsset(string assetPath, Type requestedType = null)
    {
        if (string.IsNullOrEmpty(assetPath))
            return null;
        string bundleName = ResolveBundleNameForAsset(assetPath);
        Object obj = bundleName != null ? LoadAssetFromBundle(bundleName, assetPath, requestedType) : null;
        if (obj == null && !IsIgnoredPresentationAsset(assetPath, requestedType))
        {
            string key = $"{assetPath}|{bundleName ?? "<none>"}|{requestedType?.Name ?? "any"}";
            if (_missingAssetWarnings.Add(key))
            {
                bool isEmptyPreloadPath =
                    assetPath.Equals("Assets/AssetBundles/.prefab", StringComparison.OrdinalIgnoreCase) ||
                    assetPath.Equals("Assets/AssetBundles/", StringComparison.OrdinalIgnoreCase);
                bool bundleExists = bundleName != null && ResolveBundleFilePath(bundleName) != null;
                if ((bundleExists || isEmptyPreloadPath) && IsDirectRelatedResPreloadCaller())
                    UnityEngine.Debug.LogWarning($"[Hydrator] Preload stale path miss ({(isEmptyPreloadPath ? "empty path" : "not in bundle")}): path={assetPath} bundle={bundleName ?? "<none>"} type={requestedType?.Name ?? "any"}");
                else
                    UnityEngine.Debug.LogWarning($"[Hydrator] Asset miss: path={assetPath} bundle={bundleName ?? "<none>"} type={requestedType?.Name ?? "any"}");
            }
        }
        return obj;
    }

    public List<Object> LoadAllSubAssets(string assetPath, Type requestedType = null)
    {
        var results = new List<Object>();
        if (string.IsNullOrEmpty(assetPath))
            return results;
        string bundleName = ResolveBundleNameForAsset(assetPath);
        if (bundleName == null)
            return results;
        var afi = OpenBundleByName(bundleName);
        if (afi == null)
            return results;

        string cab = NormalizeCabName(afi.name);
        if (!_containerMaps.TryGetValue(cab, out var map))
            return results;

        string target = assetPath.Replace('\\', '/');
        string fname = Path.GetFileName(target);
        string fnameNoExt = Path.GetFileNameWithoutExtension(target);
        List<long> pids = null;
        if (!map.TryGetValue(target, out pids))
        {
            foreach (var kv in map)
            {
                if (kv.Key.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.EndsWith("/" + fname, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileNameWithoutExtension(kv.Key).Equals(fnameNoExt, StringComparison.OrdinalIgnoreCase))
                {
                    pids = kv.Value;
                    break;
                }
            }
        }
        if (pids == null)
            return results;

        foreach (long pid in pids)
        {
            var obj = HydrateByPPtr(afi, 0, pid, requestedType) as Object;
            if (obj != null && (requestedType == null || requestedType.IsInstanceOfType(obj)))
                results.Add(obj);
        }
        return results;
    }

    public Object LoadAssetFromBundle(string bundleName, string assetPathOrName, Type requestedType = null)
    {
        // Combo assets contain references to related-resource configs, projectiles,
        // and FX prefabs in sibling bundles. Register their CABs before hydration.
        if (bundleName != null)
        {
            foreach (var (triggerSuffix, siblingSuffixes) in ComboSiblingSuffixRules)
            {
                if (bundleName.EndsWith(triggerSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string prefix = bundleName.Substring(0, bundleName.Length - triggerSuffix.Length);
                    foreach (string suffix in siblingSuffixes)
                        OpenBundleByName(prefix + suffix);
                    break;
                }
            }
        }
        var afi = OpenBundleByName(bundleName);
        if (afi == null)
            return null;
        return FindAndHydrateAsset(afi, assetPathOrName, requestedType) as Object;
    }

    public GameObject LoadPrefabFromBundle(string bundleName, string assetPathOrName)
        => LoadAssetFromBundle(bundleName, assetPathOrName, typeof(GameObject)) as GameObject;

    public object LoadObjectByPathId(string bundleName, long pathId)
    {
        var afi = OpenBundleByName(bundleName);
        if (afi == null)
            return null;
        return HydrateByPPtr(afi, 0, pathId);
    }

    public Scene LoadScene(string scenePath, LoadSceneMode mode = LoadSceneMode.Single)
    {
        string sceneBundle = ResolveBundleNameForScene(scenePath, assetsBundle: false);
        string assetsBundle = ResolveBundleNameForScene(scenePath, assetsBundle: true);

        // Pre-open companion _assets bundle so cross-bundle PPtrs resolve.
        OpenBundleByName(assetsBundle);
        var sceneAfi = OpenBundleByName(sceneBundle);
        var scene = SceneManager.CreateOrGetScene(Path.GetFileNameWithoutExtension(scenePath));
        if (sceneAfi == null)
            return scene;
        _sceneFiles.Add(sceneAfi);

        var roots = new List<GameObject>();
        foreach (var info in sceneAfi.file.GetAssetsOfType(AssetClassID.Transform))
        {
            var bf = TryGetBaseField(sceneAfi, info);
            if (bf == null) continue;
            long fatherPid = bf["m_Father"]["m_PathID"].AsLong;
            if (fatherPid != 0) continue;

            long goPid = bf["m_GameObject"]["m_PathID"].AsLong;
            if (goPid == 0) continue;
            if (HydrateByPPtr(sceneAfi, 0, goPid) is GameObject go)
                roots.Add(go);
        }

        foreach (var root in roots)
        {
            if (root != null)
                SceneManager.MoveGameObjectToScene(root, scene);
        }
        if (mode == LoadSceneMode.Single)
            SceneManager.SetActiveScene(scene);

        foreach (var root in roots)
        {
            if (root != null && root.activeSelf)
                root.AwakeAndEnableTree();
        }
        return scene;
    }

    private long SelectContainerPathId(AssetsFileInstance afi, List<long> pids, Type requestedType)
    {
        if (pids == null || pids.Count == 0)
            return 0;
        if (pids.Count == 1)
            return pids[0];

        AssetClassID GetClassId(long pid)
        {
            var info = afi.file.GetAssetInfo(pid);
            return info != null ? (AssetClassID)info.TypeId : 0;
        }

        if (requestedType == null || requestedType == typeof(GameObject) || requestedType == typeof(Object))
        {
            foreach (long pid in pids)
                if (GetClassId(pid) == AssetClassID.GameObject)
                    return pid;
            foreach (long pid in pids)
            {
                var cid = GetClassId(pid);
                if (cid is AssetClassID.AnimationClip or AssetClassID.AnimatorOverrideController
                    or AssetClassID.AnimatorController or AssetClassID.TextAsset)
                    return pid;
            }
            foreach (long pid in pids)
                if (SupportedAssetClassIds.Contains(GetClassId(pid)))
                    return pid;
            return pids[0];
        }

        if (requestedType == typeof(AnimationClip))
        {
            foreach (long pid in pids)
                if (GetClassId(pid) == AssetClassID.AnimationClip)
                    return pid;
            return pids[0];
        }

        if (requestedType == typeof(TextAsset))
        {
            foreach (long pid in pids)
                if (GetClassId(pid) == AssetClassID.TextAsset)
                    return pid;
            return pids[0];
        }

        if (typeof(RuntimeAnimatorController).IsAssignableFrom(requestedType))
        {
            foreach (long pid in pids)
                if (GetClassId(pid) is AssetClassID.AnimatorOverrideController or AssetClassID.AnimatorController)
                    return pid;
            return pids[0];
        }

        if (typeof(Component).IsAssignableFrom(requestedType) || typeof(ScriptableObject).IsAssignableFrom(requestedType))
        {
            foreach (long pid in pids)
            {
                if (GetClassId(pid) != AssetClassID.MonoBehaviour)
                    continue;
                var info = afi.file.GetAssetInfo(pid);
                var bf = info != null ? TryGetBaseField(afi, info) : null;
                if (bf == null) continue;
                var scriptPtr = bf["m_Script"];
                var (safi, spid) = ResolvePPtr(afi, scriptPtr["m_FileID"].AsInt, scriptPtr["m_PathID"].AsLong);
                if (safi == null || spid == 0) continue;
                var sinfo = safi.file.GetAssetInfo(spid);
                var sbf = sinfo != null ? TryGetBaseField(safi, sinfo) : null;
                if (sbf == null) continue;
                string className = sbf["m_ClassName"].AsString;
                string ns = sbf["m_Namespace"].AsString;
                if (string.IsNullOrEmpty(className)) continue;
                string fullName = string.IsNullOrEmpty(ns) ? className : $"{ns}.{className}";
                var clrType = ResolveType(fullName);
                if (clrType != null && requestedType.IsAssignableFrom(clrType))
                    return pid;
            }
            if (typeof(Component).IsAssignableFrom(requestedType))
            {
                foreach (long pid in pids)
                    if (GetClassId(pid) == AssetClassID.GameObject)
                        return pid;
            }
            return pids[0];
        }

        return pids[0];
    }

    private object FindAndHydrateAsset(AssetsFileInstance afi, string assetPathOrName, Type requestedType)
    {
        string cab = NormalizeCabName(afi.name);
        string target = (assetPathOrName ?? "").Replace('\\', '/');
        string fname = Path.GetFileName(target);
        string fnameNoExt = Path.GetFileNameWithoutExtension(target);

        if (_containerMaps.TryGetValue(cab, out var map))
        {
            if (map.TryGetValue(target, out var exactPids))
            {
                long selected = SelectContainerPathId(afi, exactPids, requestedType);
                if (selected != 0)
                    return HydrateByPPtr(afi, 0, selected, requestedType);
            }

            foreach (var kv in map)
            {
                if (kv.Key.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.EndsWith("/" + fname, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileNameWithoutExtension(kv.Key).Equals(fnameNoExt, StringComparison.OrdinalIgnoreCase))
                {
                    long selected = SelectContainerPathId(afi, kv.Value, requestedType);
                    if (selected != 0)
                        return HydrateByPPtr(afi, 0, selected, requestedType);
                }
            }
        }

        // Fallback: scan by m_Name in GameObject/MonoBehaviour/AnimationClip/TextAsset.
        foreach (var info in afi.file.AssetInfos)
        {
            var cid = (AssetClassID)info.TypeId;
            if (cid != AssetClassID.GameObject && cid != AssetClassID.MonoBehaviour &&
                cid != AssetClassID.AnimationClip && cid != AssetClassID.TextAsset &&
                cid != AssetClassID.AnimatorOverrideController)
                continue;

            var bf = TryGetBaseField(afi, info);
            if (bf == null) continue;
            string name = bf["m_Name"].AsString;
            if (string.Equals(name, fnameNoExt, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, fname, StringComparison.OrdinalIgnoreCase))
            {
                return HydrateByPPtr(afi, 0, info.PathId, requestedType);
            }
        }

        return null;
    }

    private (AssetsFileInstance afi, long pathId) ResolvePPtr(AssetsFileInstance currentAfi, int fileId, long pathId, Type expectedType = null)
    {
        if (pathId == 0)
            return (null, 0);
        if (fileId == 0)
            return (currentAfi, pathId);

        int idx = fileId - 1;
        var externals = currentAfi.file.Metadata.Externals;
        if (idx < 0 || idx >= externals.Count)
        {
            LogHydratorWarn($"pptr-idx:{currentAfi.name}:{fileId}", $"Out-of-range PPtr fileId={fileId} (externals={externals.Count}) in '{currentAfi.name}'.");
            return (null, 0);
        }

        string extPath = externals[idx].PathName;
        string cab = NormalizeCabName(extPath);
        if (_cabMap.TryGetValue(cab, out var targetAfi))
            return (targetAfi, pathId);

        if (string.IsNullOrEmpty(cab) || !cab.StartsWith("cab-", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsBuiltinOrExcludedExternalPath(extPath))
                LogHydratorWarn($"pptr-ext:{currentAfi.name}:{extPath}", $"Invalid external PPtr path '{extPath}' in '{currentAfi.name}'.");
            return (null, 0);
        }
        if (_unresolvableCabs.Contains(cab))
            return (null, 0);

        if (expectedType != null)
        {
            string etName = expectedType.FullName ?? expectedType.Name;
            if (IgnoredPPtrTypePrefixes.Any(p => etName.StartsWith(p, StringComparison.Ordinal)))
                return (null, 0);
        }

        // Lazy on-demand CAB->bundle lookup so cross-skin/cross-unit references resolve automatically.
        var globalIndex = EnsureGlobalCabIndex();
        if (globalIndex.TryGetValue(cab, out string bundlePath))
        {
            OpenBundleAssetsFile(bundlePath);
            if (_cabMap.TryGetValue(cab, out var resolvedAfi))
                return (resolvedAfi, pathId);
        }

        _unresolvableCabs.Add(cab);
        return (null, 0);
    }

    private Dictionary<string, string> EnsureGlobalCabIndex()
    {
        string key = $"{_paths.PatchedBundlesDir}|{_paths.InstallResourceDir}";
        lock (GlobalCabLock)
        {
            if (_globalCabToBundlePath != null && string.Equals(_globalCabIndexKey, key, StringComparison.OrdinalIgnoreCase))
                return _globalCabToBundlePath;

            var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectDir(string dir)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (var f in Directory.EnumerateFiles(dir, "*.unity3d"))
                {
                    string name = Path.GetFileName(f);
                    string lower = name.ToLowerInvariant();
                    if (lower == "audio.unity3d") continue;
                    if (LazyCabExcludedPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal))) continue;
                    if (LazyCabExcludedSuffixes.Any(s => lower.EndsWith(s, StringComparison.Ordinal))) continue;
                    candidateNames.Add(name);
                }
            }
            CollectDir(_paths.InstallResourceDir);
            CollectDir(_paths.PatchedBundlesDir);
            CollectDir(_bundleResolver.PatchBundlesDir);

            var bundleFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in candidateNames)
            {
                string resolved = ResolveBundleFilePath(name);
                if (resolved != null)
                    bundleFiles[name] = resolved;
            }

            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var am = new AssetsManager();
            int count = 0;
            foreach (var fullPath in bundleFiles.Values)
            {
                try
                {
                    var bun = am.LoadBundleFile(fullPath, false);
                    foreach (var dir in bun.file.BlockAndDirInfo.DirectoryInfos)
                    {
                        if (dir.Name.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
                            index.TryAdd(NormalizeCabName(dir.Name), fullPath);
                    }
                }
                catch (Exception ex)
                {
                    LogHydratorWarn($"cab-index:{fullPath}", $"Failed indexing bundle header '{Path.GetFileName(fullPath)}': {ex.Message}");
                }
                count++;
                if (count % 50 == 0)
                    am.UnloadAll();
            }
            am.UnloadAll();

            _globalCabIndexKey = key;
            _globalCabToBundlePath = index;
            return index;
        }
    }

    private AssetTypeValueField TryGetBaseField(AssetsFileInstance afi, AssetFileInfo info)
    {
        try
        {
            return _am.GetBaseField(afi, info);
        }
        catch (Exception ex)
        {
            if (info != null)
            {
                var cid = (AssetClassID)info.TypeId;
                if (SupportedAssetClassIds.Contains(cid) || cid == AssetClassID.AssetBundle || cid == AssetClassID.MonoScript)
                    LogHydratorWarn($"basefield:{afi.name}:{info.PathId}", $"Failed reading TypeTree for {cid} (pathId={info.PathId}) in '{afi.name}': {ex.Message}");
            }
            return null;
        }
    }

    private object HydrateByPPtr(AssetsFileInstance currentAfi, int fileId, long pathId, Type expectedType = null)
    {
        var (afi, pid) = ResolvePPtr(currentAfi, fileId, pathId, expectedType);
        if (afi == null || pid == 0)
        {
            if (pathId != 0 && fileId > 0 && expectedType?.Name == "ActorRelatedResourceConfig")
            {
                var externals = currentAfi.file.Metadata.Externals;
                string dependency = fileId <= externals.Count ? externals[fileId - 1].PathName : "<invalid>";
                Debug.LogWarning($"[Hydrator] Related resource configuration unavailable: {dependency} (from {currentAfi.name}).");
            }
            return null;
        }

        string cab = NormalizeCabName(afi.name);
        if (_objectCache.TryGetValue((cab, pid), out var cached))
            return cached;

        var info = afi.file.GetAssetInfo(pid);
        if (info == null)
        {
            LogHydratorWarn($"dangling-pid:{cab}:{pid}", $"Dangling PathID {pid} in '{afi.name}' (expected {expectedType?.Name ?? "any"}).");
            return null;
        }

        // Avoid parsing large asset payloads for classes this hydrator does not
        // support. In particular particle systems are presentation-only and the
        // switch below has always discarded them after parsing.
        var cid = (AssetClassID)info.TypeId;
        if (!SupportedAssetClassIds.Contains(cid))
        {
            if (!IgnoredAssetClassIds.Contains(cid))
                LogHydratorWarn($"unsupported-cid:{(int)cid}", $"Unsupported AssetClassID {cid} ({(int)cid}) encountered in '{afi.name}' (pathId={pid}).");
            return null;
        }

        var bf = TryGetBaseField(afi, info);
        if (bf == null)
            return null;

        switch (cid)
        {
            case AssetClassID.GameObject:
                return HydrateGameObject(afi, cab, pid, bf);
            case AssetClassID.Transform:
                return HydrateTransform(afi, cab, pid, bf);
            case AssetClassID.BoxCollider:
                return HydrateBoxCollider(afi, cab, pid, bf);
            case AssetClassID.SphereCollider:
                return HydrateSphereCollider(afi, cab, pid, bf);
            case AssetClassID.CapsuleCollider:
                return HydrateCapsuleCollider(afi, cab, pid, bf);
            case AssetClassID.MeshCollider:
                return HydrateMeshCollider(cab, pid, bf);
            case AssetClassID.Rigidbody:
                return HydrateRigidbody(cab, pid, bf);
            case AssetClassID.PlayableDirector:
                return HydratePlayableDirector(cab, pid);
            case AssetClassID.AnimationClip:
                return HydrateAnimationClip(cab, pid, bf);
            case AssetClassID.Animator:
                return HydrateAnimator(afi, cab, pid, bf);
            case AssetClassID.AnimatorController:
                return HydrateAnimatorController(afi, cab, pid, bf);
            case AssetClassID.AnimatorOverrideController:
                return HydrateAnimatorOverrideController(afi, cab, pid, bf);
            case AssetClassID.AvatarMask:
                return HydrateAvatarMask(cab, pid, bf);
            case AssetClassID.TextAsset:
                return HydrateTextAsset(cab, pid, bf);
            case AssetClassID.MonoBehaviour:
                return HydrateMonoBehaviour(afi, cab, pid, bf, expectedType);
            default:
                return null;
        }
    }

    private GameObject HydrateGameObject(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var go = new GameObject(bf["m_Name"].AsString ?? "");
        // Collision queries filter on GameObject.layer, including for children
        // whose layer is serialized in the prefab rather than set by gameplay.
        if (!bf["m_Layer"].IsDummy)
            go.layer = bf["m_Layer"].AsInt;
        go.SetActiveInternal(bf["m_IsActive"].AsBool, fireLifecycle: false);
        _objectCache[(cab, pid)] = go;

        var comps = bf["m_Component"]["Array"];
        if (!comps.IsDummy)
        {
            foreach (var entry in comps.Children)
            {
                var ptr = entry["component"];
                long compPid = ptr["m_PathID"].AsLong;
                int compFid = ptr["m_FileID"].AsInt;
                if (compPid == 0) continue;

                var compObj = HydrateByPPtr(afi, compFid, compPid);
                if (compObj is Transform tr)
                {
                    // Copy hydrated transform state onto go.transform.
                    go.transform.localPosition = tr.localPosition;
                    go.transform.localRotation = tr.localRotation;
                    go.transform.localScale = tr.localScale;
                    _objectCache[(cab, compPid)] = go.transform;
                }
                else if (compObj is Component comp)
                {
                    go.AddComponentInstance(comp);
                }
            }
        }

        // Link parent transform after go.transform exists.
        if (!comps.IsDummy)
        {
            foreach (var entry in comps.Children)
            {
                var ptr = entry["component"];
                var (tafi, tpid) = ResolvePPtr(afi, ptr["m_FileID"].AsInt, ptr["m_PathID"].AsLong);
                if (tafi == null) continue;
                var tinfo = tafi.file.GetAssetInfo(tpid);
                if (tinfo == null || (AssetClassID)tinfo.TypeId != AssetClassID.Transform) continue;
                var tbf = TryGetBaseField(tafi, tinfo);
                if (tbf == null) continue;
                var fptr = tbf["m_Father"];
                if (fptr["m_PathID"].AsLong != 0)
                {
                    if (HydrateByPPtr(tafi, fptr["m_FileID"].AsInt, fptr["m_PathID"].AsLong) is Transform parent)
                        go.transform.SetParent(parent, worldPositionStays: false);
                }
                var children = tbf["m_Children"]["Array"];
                if (!children.IsDummy)
                {
                    foreach (var cptr in children.Children)
                    {
                        long cpid = cptr["m_PathID"].AsLong;
                        if (cpid == 0) continue;
                        if (HydrateByPPtr(tafi, cptr["m_FileID"].AsInt, cpid) is Transform childTr && childTr.parent != go.transform)
                            childTr.SetParent(go.transform, worldPositionStays: false);
                    }
                }
                break;
            }
        }

        if (!_sceneFiles.Contains(afi))
            go.ExcludeFromScene();
        return go;
    }

    private Transform HydrateTransform(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var goPtr = bf["m_GameObject"];
        if (!goPtr.IsDummy)
        {
            long goPid = goPtr["m_PathID"].AsLong;
            int goFid = goPtr["m_FileID"].AsInt;
            if (goPid != 0)
            {
                var (gafi, resolvedGoPid) = ResolvePPtr(afi, goFid, goPid);
                if (gafi != null && !_objectCache.ContainsKey((NormalizeCabName(gafi.name), resolvedGoPid)))
                {
                    HydrateByPPtr(afi, goFid, goPid);
                    if (_objectCache.TryGetValue((cab, pid), out var mapped))
                        return mapped as Transform;
                }
            }
        }

        var tr = new Transform
        {
            localPosition = ReadVec3(bf["m_LocalPosition"]),
            localRotation = ReadQuat(bf["m_LocalRotation"]),
            localScale = ReadVec3(bf["m_LocalScale"])
        };
        _objectCache[(cab, pid)] = tr;
        return tr;
    }

    private BoxCollider HydrateBoxCollider(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var c = new BoxCollider
        {
            center = ReadVec3(bf["m_Center"]),
            size = ReadVec3(bf["m_Size"]),
            isTrigger = bf["m_IsTrigger"].AsBool,
            enabled = bf["m_Enabled"].AsBool
        };
        _objectCache[(cab, pid)] = c;
        return c;
    }

    private SphereCollider HydrateSphereCollider(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var c = new SphereCollider
        {
            center = ReadVec3(bf["m_Center"]),
            radius = bf["m_Radius"].AsFloat,
            isTrigger = bf["m_IsTrigger"].AsBool,
            enabled = bf["m_Enabled"].AsBool
        };
        _objectCache[(cab, pid)] = c;
        return c;
    }

    private CapsuleCollider HydrateCapsuleCollider(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var c = new CapsuleCollider
        {
            center = ReadVec3(bf["m_Center"]),
            radius = bf["m_Radius"].AsFloat,
            height = bf["m_Height"].AsFloat,
            direction = bf["m_Direction"].AsInt,
            isTrigger = bf["m_IsTrigger"].AsBool,
            enabled = bf["m_Enabled"].AsBool
        };
        _objectCache[(cab, pid)] = c;
        return c;
    }

    private MeshCollider HydrateMeshCollider(string cab, long pid, AssetTypeValueField bf)
    {
        var c = new MeshCollider
        {
            isTrigger = bf["m_IsTrigger"].AsBool,
            enabled = bf["m_Enabled"].AsBool,
            convex = !bf["m_Convex"].IsDummy && bf["m_Convex"].AsBool,
            cookingOptions = !bf["m_CookingOptions"].IsDummy ? (MeshColliderCookingOptions)bf["m_CookingOptions"].AsInt : MeshColliderCookingOptions.None
        };
        _objectCache[(cab, pid)] = c;
        return c;
    }

    private RuntimeAnimatorController HydrateAnimatorController(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var rac = new RuntimeAnimatorController { name = bf["m_Name"].AsString ?? "" };
        _objectCache[(cab, pid)] = rac;
        var clipsArr = bf["m_AnimationClips"]["Array"];
        if (!clipsArr.IsDummy && clipsArr.Children.Count > 0)
        {
            var list = new List<AnimationClip>(clipsArr.Children.Count);
            foreach (var ptr in clipsArr.Children)
            {
                if (HydrateByPPtr(afi, ptr["m_FileID"].AsInt, ptr["m_PathID"].AsLong, typeof(AnimationClip)) is AnimationClip clip)
                    list.Add(clip);
            }
            rac.animationClips = list.ToArray();
        }
        return rac;
    }

    private AvatarMask HydrateAvatarMask(string cab, long pid, AssetTypeValueField bf)
    {
        var mask = new AvatarMask { name = bf["m_Name"].AsString ?? "" };
        _objectCache[(cab, pid)] = mask;
        return mask;
    }

    private Rigidbody HydrateRigidbody(string cab, long pid, AssetTypeValueField bf)
    {
        var rb = new Rigidbody
        {
            isKinematic = !bf["m_IsKinematic"].IsDummy && bf["m_IsKinematic"].AsBool
        };
        _objectCache[(cab, pid)] = rb;
        return rb;
    }

    private object HydratePlayableDirector(string cab, long pid)
    {
        var type = ResolveType("UnityEngine.Playables.PlayableDirector");
        if (type == null)
        {
            try
            {
                var asm = System.Reflection.Assembly.Load("UnityEngine.DirectorModule");
                type = asm?.GetType("UnityEngine.Playables.PlayableDirector");
            }
            catch (Exception ex)
            {
                LogHydratorWarn("playable-director-load", $"Failed loading UnityEngine.DirectorModule for PlayableDirector: {ex.Message}");
            }
        }
        if (type == null)
        {
            LogHydratorWarn("playable-director-type", "PlayableDirector type could not be resolved during hydration.");
            return null;
        }
        var obj = Activator.CreateInstance(type);
        _objectCache[(cab, pid)] = obj;
        return obj;
    }

    private AnimationClip HydrateAnimationClip(string cab, long pid, AssetTypeValueField bf)
    {
        float len = 0f;
        bool isLooping = false;
        var muscle = bf["m_MuscleClip"];
        if (!muscle.IsDummy && !muscle["m_StopTime"].IsDummy)
            len = muscle["m_StopTime"].AsFloat;
        var muscleInfo = bf["m_MuscleClipInfo"];
        if (!muscleInfo.IsDummy && !muscleInfo["m_LoopTime"].IsDummy)
            isLooping = muscleInfo["m_LoopTime"].AsBool;

        var clip = new AnimationClip
        {
            name = bf["m_Name"].AsString ?? "",
            length = len,
            isLooping = isLooping
        };

        var bindingArr = bf["m_ClipBindingConstant"]["genericBindings"]["Array"];
        var clipData = muscle["m_Clip"]["data"];
        if (!bindingArr.IsDummy && !clipData.IsDummy)
        {
            var bindings = new List<TransformCurveBinding>();
            int curveOffset = 0;
            for (int i = 0; i < bindingArr.Children.Count; i++)
            {
                var b = bindingArr.Children[i];
                if (!b["isPPtrCurve"].IsDummy && b["isPPtrCurve"].AsInt != 0)
                    continue;
                int typeId = b["typeID"].IsDummy ? 0 : b["typeID"].AsInt;
                uint attr = b["attribute"].IsDummy ? 0u : b["attribute"].AsUInt;
                uint pathHash = b["path"].IsDummy ? 0u : b["path"].AsUInt;
                int width = 1;
                if (typeId == 4) // Transform
                {
                    if (attr == 1 || attr == 3 || attr == 4) width = 3;
                    else if (attr == 2) width = 4;
                    if (width > 1)
                        bindings.Add(new TransformCurveBinding(pathHash, attr, curveOffset));
                }
                curveOffset += width;
            }

            if (bindings.Count > 0)
            {
                int streamedCurveCount = 0;
                StreamedClipFrame[] streamedFrames = Array.Empty<StreamedClipFrame>();
                var sc = clipData["m_StreamedClip"];
                if (!sc.IsDummy)
                {
                    streamedCurveCount = sc["curveCount"].IsDummy ? 0 : sc["curveCount"].AsInt;
                    var scData = sc["data"]["Array"];
                    if (!scData.IsDummy && scData.Children.Count > 0)
                        streamedFrames = DecodeStreamedClip(scData.Children);
                }

                DenseClipData denseClip = null;
                var dc = clipData["m_DenseClip"];
                if (!dc.IsDummy)
                {
                    int fc = dc["m_FrameCount"].IsDummy ? 0 : dc["m_FrameCount"].AsInt;
                    int cc = dc["m_CurveCount"].IsDummy ? 0 : dc["m_CurveCount"].AsInt;
                    if (fc > 0 && cc > 0)
                    {
                        var sa = dc["m_SampleArray"]["Array"];
                        var samples = new float[sa.IsDummy ? 0 : sa.Children.Count];
                        for (int i = 0; i < samples.Length; i++)
                            samples[i] = sa.Children[i].AsFloat;
                        denseClip = new DenseClipData
                        {
                            FrameCount = fc,
                            CurveCount = cc,
                            SampleRate = dc["m_SampleRate"].IsDummy ? 60f : dc["m_SampleRate"].AsFloat,
                            BeginTime = dc["m_BeginTime"].IsDummy ? 0f : dc["m_BeginTime"].AsFloat,
                            SampleArray = samples
                        };
                    }
                }

                float[] constantData = Array.Empty<float>();
                var ccData = clipData["m_ConstantClip"]["data"]["Array"];
                if (!ccData.IsDummy && ccData.Children.Count > 0)
                {
                    constantData = new float[ccData.Children.Count];
                    for (int i = 0; i < constantData.Length; i++)
                        constantData[i] = ccData.Children[i].AsFloat;
                }

                clip.SetTransformCurveData(bindings.ToArray(), streamedFrames, streamedCurveCount, denseClip, constantData);
            }
        }

        _objectCache[(cab, pid)] = clip;
        return clip;
    }

    private static StreamedClipFrame[] DecodeStreamedClip(List<AssetTypeValueField> words)
    {
        var bytes = new byte[words.Count * 4];
        for (int i = 0; i < words.Count; i++)
        {
            uint w = words[i].AsUInt;
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 4, 4), w);
        }

        var frames = new List<StreamedClipFrame>();
        int off = 0;
        while (off + 8 <= bytes.Length)
        {
            float time = BitConverter.ToSingle(bytes, off);
            uint count = BitConverter.ToUInt32(bytes, off + 4);
            off += 8;
            if (off + count * 20 > bytes.Length)
                break;
            var keys = count == 0 ? Array.Empty<StreamedCurveKey>() : new StreamedCurveKey[count];
            for (int k = 0; k < count; k++)
            {
                uint idx = BitConverter.ToUInt32(bytes, off);
                float c0 = BitConverter.ToSingle(bytes, off + 4);
                float c1 = BitConverter.ToSingle(bytes, off + 8);
                float c2 = BitConverter.ToSingle(bytes, off + 12);
                float c3 = BitConverter.ToSingle(bytes, off + 16);
                off += 20;
                keys[k] = new StreamedCurveKey(idx, c0, c1, c2, c3);
            }
            frames.Add(new StreamedClipFrame(time, keys));
        }
        return frames.ToArray();
    }

    private Animator HydrateAnimator(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var animator = new Animator();
        _objectCache[(cab, pid)] = animator;
        if (!bf["m_Enabled"].IsDummy)
            animator.enabled = bf["m_Enabled"].AsBool;
        var controller = bf["m_Controller"];
        if (!controller.IsDummy)
            animator.runtimeAnimatorController = HydrateByPPtr(afi, controller["m_FileID"].AsInt,
                controller["m_PathID"].AsLong) as RuntimeAnimatorController;
        return animator;
    }

    private AnimatorOverrideController HydrateAnimatorOverrideController(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf)
    {
        var aoc = new AnimatorOverrideController { name = bf["m_Name"].AsString ?? "" };
        _objectCache[(cab, pid)] = aoc;
        var clips = bf["m_Clips"]["Array"];
        if (!clips.IsDummy)
        {
            var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            var allClips = new List<AnimationClip>();
            foreach (var c in clips.Children)
            {
                var origPtr = c["m_OriginalClip"];
                var ovrPtr = c["m_OverrideClip"];
                var orig = HydrateByPPtr(afi, origPtr["m_FileID"].AsInt, origPtr["m_PathID"].AsLong) as AnimationClip;
                var ovr = HydrateByPPtr(afi, ovrPtr["m_FileID"].AsInt, ovrPtr["m_PathID"].AsLong) as AnimationClip;
                if (orig != null && ovr != null)
                    pairs.Add(new KeyValuePair<AnimationClip, AnimationClip>(orig, ovr));
                if (ovr != null)
                    allClips.Add(ovr);
            }
            aoc.ApplyOverrides(pairs);
            if (allClips.Count > 0)
                aoc.animationClips = allClips.ToArray();
        }
        return aoc;
    }

    private TextAsset HydrateTextAsset(string cab, long pid, AssetTypeValueField bf)
    {
        byte[] bytes = bf["m_Script"].AsByteArray ?? Array.Empty<byte>();
        var ta = new TextAsset(System.Text.Encoding.UTF8.GetString(bytes), bytes)
        {
            name = bf["m_Name"].AsString ?? ""
        };
        _objectCache[(cab, pid)] = ta;
        return ta;
    }

    private object HydrateMonoBehaviour(AssetsFileInstance afi, string cab, long pid, AssetTypeValueField bf, Type expectedType)
    {
        var scriptPtr = bf["m_Script"];
        int scriptFileId = scriptPtr["m_FileID"].AsInt;
        long scriptPathId = scriptPtr["m_PathID"].AsLong;
        string className = null;
        string ns = null;

        var (safi, spid) = ResolvePPtr(afi, scriptFileId, scriptPathId);
        if (safi != null && spid != 0)
        {
            var sinfo = safi.file.GetAssetInfo(spid);
            var sbf = sinfo != null ? TryGetBaseField(safi, sinfo) : null;
            if (sbf != null)
            {
                className = sbf["m_ClassName"].AsString;
                ns = sbf["m_Namespace"].AsString;
            }
        }

        if (string.IsNullOrEmpty(className))
        {
            if (scriptPathId != 0)
            {
                string ext = scriptFileId > 0 && scriptFileId <= afi.file.Metadata.Externals.Count
                    ? afi.file.Metadata.Externals[scriptFileId - 1].PathName
                    : afi.name;
                if (!IsBuiltinOrExcludedExternalPath(ext))
                    LogHydratorWarn($"mb-script:{ext}:{scriptPathId}", $"Failed resolving MonoScript '{ext}:{scriptPathId}' (from '{afi.name}', pathId={pid}).");
            }
            return null;
        }

        if (!string.IsNullOrEmpty(ns) && IgnoredNamespaces.Any(p => ns.StartsWith(p, StringComparison.Ordinal)))
            return null;
        if (IgnoredClassNames.Contains(className))
            return null;

        string fullName = string.IsNullOrEmpty(ns) ? className : $"{ns}.{className}";
        Type clrType = ResolveType(fullName) ?? expectedType;
        if (clrType == null)
        {
            LogHydratorWarn($"mb-type:{fullName}", $"Unresolved MonoBehaviour script type '{fullName}' (from '{afi.name}', pathId={pid}).");
            return null;
        }
        if (clrType.IsAbstract)
            return null;

        object inst;
        try
        {
            inst = Activator.CreateInstance(clrType);
        }
        catch (Exception ex)
        {
            if (ex is not MissingMethodException)
                LogHydratorWarn($"mb-ctor:{fullName}", $"Constructor for '{fullName}' threw ({ex.InnerException?.Message ?? ex.Message}); falling back to uninitialized instance.");
            try { inst = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(clrType); }
            catch (Exception ex2)
            {
                LogHydratorWarn($"mb-alloc:{fullName}", $"Failed allocating MonoBehaviour '{fullName}': {ex2.Message}");
                return null;
            }
        }

        if (inst is Object uo)
            uo.name = bf["m_Name"].AsString ?? "";

        _objectCache[(cab, pid)] = inst;
        PopulateObjectFields(afi, inst, clrType, bf);
        return inst;
    }

    private void PopulateObjectFields(AssetsFileInstance afi, object target, Type type, AssetTypeValueField field)
    {
        if (target == null || field == null || field.IsDummy)
            return;

        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (var f in t.GetFields(bf | BindingFlags.DeclaredOnly))
            {
                if (f.IsStatic || f.IsInitOnly) continue;
                var child = field[f.Name];
                if (child.IsDummy) continue;
                try
                {
                    object val = ConvertFieldValue(afi, f.FieldType, child);
                    if (val == null && !child["m_PathID"].IsDummy && child["m_PathID"].AsLong != 0)
                    {
                        int fileId = child["m_FileID"].AsInt;
                        long refPid = child["m_PathID"].AsLong;
                        var externals = afi.file.Metadata.Externals;
                        string dependency = fileId > 0 && fileId <= externals.Count ? externals[fileId - 1].PathName : afi.name;
                        _cabBundlePaths.TryGetValue(NormalizeCabName(afi.name), out string sourceBundle);
                        if (f.Name == "bulletPrefab")
                        {
                            string reference = $"{dependency}:{refPid}";
                            if (_missingProjectileReferences.Add(reference))
                                Debug.LogWarning($"[Hydrator] Projectile reference unavailable: {dependency}, path ID {refPid} (from {Path.GetFileName(sourceBundle) ?? afi.name}).");
                        }
                        else if (!IsPresentationField(t, f) && !IsBuiltinOrExcludedExternalPath(dependency))
                        {
                            // Only warn if the target isn't intentionally an ignored art/presentation class or unresolved excluded CAB.
                            string depCab = NormalizeCabName(dependency);
                            if (!_unresolvableCabs.Contains(depCab))
                                LogHydratorWarn($"pptr-field:{t.Name}.{f.Name}:{dependency}:{refPid}",
                                    $"Gameplay PPtr {t.Name}.{f.Name} ({f.FieldType.Name}) resolved to null: {dependency}:{refPid} (from {Path.GetFileName(sourceBundle) ?? afi.name}).");
                        }
                    }
                    if (val != null || !f.FieldType.IsValueType)
                        f.SetValue(target, val);
                }
                catch (Exception ex)
                {
                    if (!IsPresentationField(t, f))
                        LogHydratorWarn($"field:{t.Name}.{f.Name}", $"Failed to populate {t.Name}.{f.Name} ({f.FieldType.Name}): {ex.Message}");
                }
            }
        }
    }

    private object ConvertFieldValue(AssetsFileInstance afi, Type targetType, AssetTypeValueField node)
    {
        if (node == null || node.IsDummy)
            return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;

        if (targetType == typeof(int)) return node.AsInt;
        if (targetType == typeof(uint)) return node.AsUInt;
        if (targetType == typeof(long)) return node.AsLong;
        if (targetType == typeof(ulong)) return node.AsULong;
        if (targetType == typeof(float)) return node.AsFloat;
        if (targetType == typeof(double)) return node.AsDouble;
        if (targetType == typeof(bool)) return node.AsBool;
        if (targetType == typeof(string)) return node.AsString ?? "";
        if (targetType == typeof(byte)) return (byte)node.AsInt;
        if (targetType == typeof(short)) return (short)node.AsInt;
        if (targetType.IsEnum) return Enum.ToObject(targetType, node.AsInt);

        if (targetType == typeof(Vector2)) return ReadVec2(node);
        if (targetType == typeof(Vector3)) return ReadVec3(node);
        if (targetType == typeof(Vector4)) return ReadVec4(node);
        if (targetType == typeof(Quaternion)) return ReadQuat(node);
        if (targetType == typeof(Color))
        {
            return new Color(node["r"].AsFloat, node["g"].AsFloat, node["b"].AsFloat, node["a"].IsDummy ? 1f : node["a"].AsFloat);
        }
        if (targetType == typeof(Color32))
        {
            if (!node["rgba"].IsDummy)
                return new Color32 { rgba = unchecked((int)node["rgba"].AsUInt) };
            return new Color32((byte)node["r"].AsInt, (byte)node["g"].AsInt, (byte)node["b"].AsInt, node["a"].IsDummy ? (byte)255 : (byte)node["a"].AsInt);
        }
        if (targetType == typeof(AnimationCurve))
        {
            var curve = new AnimationCurve();
            if (!node["m_PreInfinity"].IsDummy) curve.preWrapMode = (WrapMode)node["m_PreInfinity"].AsInt;
            if (!node["m_PostInfinity"].IsDummy) curve.postWrapMode = (WrapMode)node["m_PostInfinity"].AsInt;
            var keysArr = node["m_Curve"]["Array"];
            if (!keysArr.IsDummy && keysArr.Children.Count > 0)
            {
                var keys = new Keyframe[keysArr.Children.Count];
                for (int i = 0; i < keys.Length; i++)
                {
                    var k = keysArr.Children[i];
                    float inW = k["inWeight"].IsDummy ? 0f : k["inWeight"].AsFloat;
                    float outW = k["outWeight"].IsDummy ? 0f : k["outWeight"].AsFloat;
                    var kf = new Keyframe(
                        k["time"].AsFloat,
                        k["value"].AsFloat,
                        k["inSlope"].IsDummy ? 0f : k["inSlope"].AsFloat,
                        k["outSlope"].IsDummy ? 0f : k["outSlope"].AsFloat,
                        inW,
                        outW);
                    if (!k["weightedMode"].IsDummy)
                        kf.weightedMode = (WeightedMode)k["weightedMode"].AsInt;
                    keys[i] = kf;
                }
                curve.keys = keys;
            }
            return curve;
        }
        if (targetType == typeof(FP))
        {
            var raw = node["_serializedValue"];
            return raw.IsDummy ? FP.FromFloat(node.AsFloat) : new FP(raw.AsLong);
        }
        if (targetType == typeof(FDP))
        {
            var raw = node["_serializedValue"];
            return raw.IsDummy ? FDP.FromDouble(node.AsDouble) : new FDP(raw.AsLong);
        }
        if (targetType == typeof(TSVector))
        {
            var x = node["x"];
            if (!x.IsDummy && !x["_serializedValue"].IsDummy)
                return new TSVector(new FP(x["_serializedValue"].AsLong), new FP(node["y"]["_serializedValue"].AsLong), new FP(node["z"]["_serializedValue"].AsLong));
            return new TSVector((FP)node["x"].AsFloat, (FP)node["y"].AsFloat, (FP)node["z"].AsFloat);
        }
        if (targetType == typeof(TSVector2))
        {
            var x = node["x"];
            if (!x.IsDummy && !x["_serializedValue"].IsDummy)
                return new TSVector2(new FP(x["_serializedValue"].AsLong), new FP(node["y"]["_serializedValue"].AsLong));
            return new TSVector2((FP)node["x"].AsFloat, (FP)node["y"].AsFloat);
        }
        if (targetType == typeof(TSQuaternion))
        {
            var x = node["x"];
            if (!x.IsDummy && !x["_serializedValue"].IsDummy)
                return new TSQuaternion(
                    new FP(x["_serializedValue"].AsLong),
                    new FP(node["y"]["_serializedValue"].AsLong),
                    new FP(node["z"]["_serializedValue"].AsLong),
                    new FP(node["w"]["_serializedValue"].AsLong));
            return new TSQuaternion((FP)node["x"].AsFloat, (FP)node["y"].AsFloat, (FP)node["z"].AsFloat, node["w"].IsDummy ? FP.One : (FP)node["w"].AsFloat);
        }

        // PPtr
        if (!node["m_PathID"].IsDummy && !node["m_FileID"].IsDummy)
        {
            return HydrateByPPtr(afi, node["m_FileID"].AsInt, node["m_PathID"].AsLong, targetType);
        }

        // Array or List<T>
        var arrField = node["Array"];
        if (!arrField.IsDummy)
        {
            if (targetType.IsArray)
            {
                var elem = targetType.GetElementType()!;
                var arr = Array.CreateInstance(elem, arrField.Children.Count);
                for (int i = 0; i < arrField.Children.Count; i++)
                    arr.SetValue(ConvertFieldValue(afi, elem, arrField.Children[i]), i);
                return arr;
            }
            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>))
            {
                var elem = targetType.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(targetType)!;
                foreach (var c in arrField.Children)
                    list.Add(ConvertFieldValue(afi, elem, c));
                return list;
            }
        }

        // Nested serializable class/struct
        if (!targetType.IsPrimitive && targetType != typeof(object))
        {
            object nested;
            try { nested = Activator.CreateInstance(targetType); }
            catch (Exception ex)
            {
                if (!IsPresentationType(targetType))
                    LogHydratorWarn($"nested-alloc:{targetType.FullName}", $"Failed instantiating nested field type '{targetType.FullName}': {ex.Message}");
                return null;
            }
            PopulateObjectFields(afi, nested, targetType, node);
            return nested;
        }

        return null;
    }

    private Type ResolveType(string fullName)
    {
        if (_typeCache.TryGetValue(fullName, out var cached))
            return cached;

        Type found = null;
        try { found = _hotfixAssembly?.GetType(fullName); }
        catch (Exception ex)
        {
            LogHydratorWarn($"resolve-hotfix:{fullName}", $"Error resolving type '{fullName}' in Hotfix assembly: {ex.Message}");
        }
        if (found == null)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { found = asm.GetType(fullName); }
                catch (Exception ex)
                {
                    LogHydratorWarn($"resolve-asm:{asm.GetName().Name}:{fullName}", $"Error resolving type '{fullName}' in '{asm.GetName().Name}': {ex.Message}");
                    continue;
                }
                if (found != null) break;
            }
        }
        _typeCache[fullName] = found;
        return found;
    }

    private static Vector2 ReadVec2(AssetTypeValueField f)
        => f.IsDummy ? Vector2.zero : new Vector2(f["x"].AsFloat, f["y"].AsFloat);

    private static Vector3 ReadVec3(AssetTypeValueField f)
        => f.IsDummy ? Vector3.zero : new Vector3(f["x"].AsFloat, f["y"].AsFloat, f["z"].AsFloat);

    private static Vector4 ReadVec4(AssetTypeValueField f)
        => f.IsDummy ? Vector4.zero : new Vector4(f["x"].AsFloat, f["y"].AsFloat, f["z"].AsFloat, f["w"].AsFloat);

    private static Quaternion ReadQuat(AssetTypeValueField f)
        => f.IsDummy ? Quaternion.identity : new Quaternion(f["x"].AsFloat, f["y"].AsFloat, f["z"].AsFloat, f["w"].AsFloat);

    public void Dispose()
    {
        _am.UnloadAll();
        _loadedBundles.Clear();
        _cabMap.Clear();
        _cabBundlePaths.Clear();
        _unresolvableCabs.Clear();
        _missingProjectileReferences.Clear();
        _missingAssetWarnings.Clear();
        _hydratorWarnings.Clear();
        _containerMaps.Clear();
        _objectCache.Clear();
    }
}
