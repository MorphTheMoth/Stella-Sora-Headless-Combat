using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using dnlib.DotNet;
using Pathfinding;
using Pathfinding.RVO;
using PathologicalGames;
using StellaSoraHeadless.Host;
using TrueSync;
using UnityEngine;
using UnityEngine.Playables;
using Xunit;
using MethodImplAttributes = dnlib.DotNet.MethodImplAttributes;
using Object = UnityEngine.Object;
using Path = System.IO.Path;

namespace StellaSoraHeadless.Verification;

[Collection("HotfixRuntime")]
public sealed class ShimReadinessTests
{
    [Fact]
    public void DummyDllHygieneStripsInternalCallsAcrossTier3Modules()
    {
        var paths = HeadlessPaths.FromDefaults();
        foreach (var asmName in new[] { "UnityEngine.ParticleSystemModule", "UnityEngine.DirectorModule", "UnityEngine.UIModule", "UnityEngine.ImageConversionModule", "UnityEngine.AIModule" })
        {
            string dllPath = Path.Combine(paths.DummyDllDir, asmName + ".dll");
            Assert.True(File.Exists(dllPath), $"Expected DummyDll: {dllPath}");
            byte[] patched = DummyDllHygiene.PatchInMemory(File.ReadAllBytes(dllPath), asmName);
            using var mod = ModuleDefMD.Load(patched);
            var remaining = mod.GetTypes()
                .SelectMany(t => t.Methods)
                .Where(m => (m.ImplAttributes & MethodImplAttributes.InternalCall) != 0 && !m.IsRuntime)
                .Select(m => m.FullName)
                .ToList();
            Assert.Empty(remaining);
        }
    }

    [Fact]
    public void UnityMathematicsPatchedHelpersAndImplicitConversionsWork()
    {
        var paths = HeadlessPaths.FromDefaults();
        var ctx = HotfixLoadContext.Load(paths);
        _ = ctx;

        string mathDll = Path.Combine(paths.DummyDllDir, "Unity.Mathematics.dll");
        var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Unity.Mathematics");
        if (asm == null)
        {
            byte[] patched = DummyDllHygiene.PatchInMemory(File.ReadAllBytes(mathDll), "Unity.Mathematics");
            using var ms = new MemoryStream(patched);
            asm = AssemblyLoadContext.Default.LoadFromStream(ms);
        }

        var mathType = asm.GetType("Unity.Mathematics.math")!;
        var maxLong = mathType.GetMethod("max", new[] { typeof(long), typeof(long) })!;
        var minLong = mathType.GetMethod("min", new[] { typeof(long), typeof(long) })!;
        var clampLong = mathType.GetMethod("clamp", new[] { typeof(long), typeof(long), typeof(long) })!;
        var ceilDouble = mathType.GetMethod("ceil", new[] { typeof(double) })!;
        var floorDouble = mathType.GetMethod("floor", new[] { typeof(double) })!;
        var absLong = mathType.GetMethod("abs", new[] { typeof(long) })!;

        Assert.Equal(42L, (long)maxLong.Invoke(null, new object[] { 10L, 42L })!);
        Assert.Equal(10L, (long)minLong.Invoke(null, new object[] { 10L, 42L })!);
        Assert.Equal(50L, (long)clampLong.Invoke(null, new object[] { 99L, 0L, 50L })!);
        Assert.Equal(4.0, (double)ceilDouble.Invoke(null, new object[] { 3.1 })!);
        Assert.Equal(3.0, (double)floorDouble.Invoke(null, new object[] { 3.9 })!);
        Assert.Equal(12L, (long)absLong.Invoke(null, new object[] { -12L })!);

        var float2Type = asm.GetType("Unity.Mathematics.float2")!;
        var f2 = float2Type.GetMethod("op_Implicit", new[] { typeof(Vector2) })!.Invoke(null, new object[] { new Vector2(1.5f, -2.5f) })!;
        Assert.Equal(1.5f, (float)float2Type.GetField("x")!.GetValue(f2)!);
        Assert.Equal(-2.5f, (float)float2Type.GetField("y")!.GetValue(f2)!);

        var float3Type = asm.GetType("Unity.Mathematics.float3")!;
        var f3 = float3Type.GetMethod("op_Implicit", new[] { typeof(Vector3) })!.Invoke(null, new object[] { new Vector3(1f, 2f, 3f) })!;
        Assert.Equal(1f, (float)float3Type.GetField("x")!.GetValue(f3)!);
        Assert.Equal(2f, (float)float3Type.GetField("y")!.GetValue(f3)!);
        Assert.Equal(3f, (float)float3Type.GetField("z")!.GetValue(f3)!);

        var quatType = asm.GetType("Unity.Mathematics.quaternion")!;
        var q = quatType.GetMethod("op_Implicit", new[] { typeof(Quaternion) })!.Invoke(null, new object[] { new Quaternion(0.1f, 0.2f, 0.3f, 0.9f) })!;
        var val = quatType.GetField("value")!.GetValue(q)!;
        var f4Type = val.GetType();
        Assert.Equal(0.1f, (float)f4Type.GetField("x")!.GetValue(val)!);
        Assert.Equal(0.2f, (float)f4Type.GetField("y")!.GetValue(val)!);
        Assert.Equal(0.3f, (float)f4Type.GetField("z")!.GetValue(val)!);
        Assert.Equal(0.9f, (float)f4Type.GetField("w")!.GetValue(val)!);
    }

    [Fact]
    public void PlayableDirectorBridgeTracksStateTimeAndFiresStopped()
    {
        var paths = HeadlessPaths.FromDefaults();
        _ = HotfixLoadContext.Load(paths);

        var dirAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "UnityEngine.DirectorModule");
        if (dirAsm == null)
        {
            byte[] patched = DummyDllHygiene.PatchInMemory(File.ReadAllBytes(Path.Combine(paths.DummyDllDir, "UnityEngine.DirectorModule.dll")), "UnityEngine.DirectorModule");
            using var ms = new MemoryStream(patched);
            dirAsm = AssemblyLoadContext.Default.LoadFromStream(ms);
        }

        var dirType = dirAsm.GetType("UnityEngine.Playables.PlayableDirector")!;
        var go = new GameObject("DirectorTest");
        var director = go.AddComponent(dirType);
        bool stoppedFired = false;
        PlayableDirectorBridge.AddStopped(director, new Action<object>(_ => stoppedFired = true));
        Assert.Equal((int)PlayState.Paused, (int)dirType.GetProperty("state")!.GetValue(director)!);
        dirType.GetMethod("Play", Type.EmptyTypes)!.Invoke(director, null);
        Assert.Equal((int)PlayState.Playing, (int)dirType.GetProperty("state")!.GetValue(director)!);
        PlayableDirectorBridge.StepActive(0.25f, 0.25f);
        Assert.True((double)dirType.GetProperty("time")!.GetValue(director)! >= 0.24);
        dirType.GetMethod("Stop", Type.EmptyTypes)!.Invoke(director, null);
        Assert.True(stoppedFired);
        Assert.Equal((int)PlayState.Paused, (int)dirType.GetProperty("state")!.GetValue(director)!);
        Object.DestroyImmediate(go);
    }

    [Fact]
    public void SpawnPoolsDictRichAIAndRvoControllerBehaveCorrectly()
    {
        var dict = new SpawnPoolsDict();
        var go = new GameObject("TestPool");
        var pool = go.AddComponent<SpawnPool>();
        pool.poolName = "FX";
        dict["FX"] = pool;
        Assert.True(dict.TryGetValue("fx", out var found));
        Assert.Same(pool, found);
        Assert.Same(pool, dict["FX"]);

        var ai = go.AddComponent<RichAI>();
        ai.Teleport(new TSVector(0, 0, 0));
        ai.destination = new TSVector(0, 0, 0);
        Assert.True(ai.reachedDestination);
        ai.destination = new TSVector(5, 0, 5);
        Assert.False(ai.reachedDestination);
        var pathBuf = new List<TSVector>();
        ai.GetRemainingPath(pathBuf, out bool stale);
        Assert.False(stale);
        Assert.Equal(2, pathBuf.Count);

        var rvo = go.AddComponent<RVOController>();
        Assert.Equal(MovementPlane.XZ, rvo.movementPlane);
        var p2 = rvo.To2D(new TSVector(3, 7, 9), out var elev);
        Assert.Equal((FP)3, p2.x);
        Assert.Equal((FP)9, p2.y);
        Assert.Equal((FP)7, elev);
        rvo.Move(new TSVector(1, 0, 2));
        rvo.SetCollisionNormal(TSVector.forward);
        Object.DestroyImmediate(go);
    }

    [Fact]
    public void AnimationCurveEvaluatesAndHydratesAreaEffectMoveComponent()
    {
        var lin = AnimationCurve.Linear(0f, 2f, 4f, 10f);
        Assert.Equal(2, lin.length);
        Assert.InRange(lin.Evaluate(2f), 5.99f, 6.01f);
        Assert.InRange(lin.Evaluate(-5f), 1.99f, 2.01f);
        Assert.InRange(lin.Evaluate(9f), 9.99f, 10.01f);

        lin.postWrapMode = WrapMode.Loop;
        Assert.InRange(lin.Evaluate(5f), 3.99f, 4.01f);

        var ease = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
        Assert.InRange(ease.Evaluate(0.5f), 0.49f, 0.51f);
        Assert.True(ease.Evaluate(0.25f) < 0.25f);

        var paths = HeadlessPaths.FromDefaults();
        var ctx = HotfixLoadContext.Load(paths);
        using var hydrator = new AssetBundleHydrator(paths, ctx.HotfixAssembly);
        if (hydrator.ResolveBundleFilePath("adventure_fatecard.unity3d") != null)
        {
            var afi = hydrator.OpenBundleByName("adventure_fatecard.unity3d");
            Assert.NotNull(afi);
            bool foundCurve = false;
            foreach (var info in afi.file.GetAssetsOfType(AssetsTools.NET.Extra.AssetClassID.MonoBehaviour))
            {
                var obj = hydrator.LoadObjectByPathId("adventure_fatecard.unity3d", info.PathId);
                if (obj?.GetType().Name == "AreaEffect_MoveComponent")
                {
                    var moveX = obj.GetType().GetField("moveCurveX")?.GetValue(obj) as AnimationCurve;
                    if (moveX != null)
                    {
                        foundCurve = true;
                        break;
                    }
                }
            }
            Assert.True(foundCurve, "Expected AreaEffect_MoveComponent.moveCurveX to hydrate as AnimationCurve.");
        }
    }

    [Fact]
    public void HybirdAnimatorControllerMatchesEnumValuesAndInvokesEightArgCallback()
    {
        Assert.Equal(0, (int)HybirdAnimatorController.ActionAnimationType.ActionWithMask);
        Assert.Equal(1, (int)HybirdAnimatorController.ActionAnimationType.ActionOverride);
        Assert.Equal(2, (int)HybirdAnimatorController.ActionAnimationType.AnimationAdditive);
        Assert.Equal(10, (int)HybirdAnimatorController.ActionAnimationType.BaseOverrideWithMask);

        var go = new GameObject("AnimTest");
        var ctrl = go.AddComponent<HybirdAnimatorController>();
        var clip = new AnimationClip { name = "AimStart", length = 0.4f };
        bool completed = false;
        ctrl.AddActionAnimationClip(clip, HybirdAnimatorController.ActionAnimationType.BaseOverrideWithMask);
        ctrl.PlayActionAnimation(clip, HybirdAnimatorController.ActionAnimationType.BaseOverrideWithMask, 0.05f, 0.05f, 2f, 1, false, () => completed = true);
        Assert.True(ctrl.IsPlaying(HybirdAnimatorController.ActionAnimationType.BaseOverrideWithMask));
        ctrl.Step(0.15f);
        Assert.False(completed);
        ctrl.Step(0.1f);
        Assert.True(completed);
        Assert.False(ctrl.IsPlaying(HybirdAnimatorController.ActionAnimationType.BaseOverrideWithMask));
        ctrl.SetInteger(123, 7);
        Assert.Equal(7, ctrl.GetInteger(123));
        Object.DestroyImmediate(go);
    }

    [Fact]
    public void CoreUnityUtilitiesAndPlayerContextWork()
    {
        var go = new GameObject("DelayedDestroy");
        go.SetActive(false);
        Assert.Contains(go, Resources.FindObjectsOfTypeAll<GameObject>());
        Object.Destroy(go, 0.2f);
        Object.StepPendingDestroys(0.1f);
        Assert.True(go != null);
        Object.StepPendingDestroys(0.15f);
        Assert.True(go == null);

        var vel = Vector3.zero;
        var next = Vector3.SmoothDamp(Vector3.zero, new Vector3(10, 0, 0), ref vel, 0.5f);
        Assert.True(next.x > 0f);
        Assert.True(UnityEngine.Random.insideUnitCircle.sqrMagnitude <= 1.0001f);
        Assert.InRange(UnityEngine.Random.onUnitSphere.magnitude, 0.999f, 1.001f);

        PlayerContext.PlayerUid = 987654321L;
        Assert.Equal(987654321L, PlayerContext.PlayerUid);
    }

    [Fact]
    public void GetMonsterValueTempleteAdjustResolvesDummy1ByLongKey()
    {
        var paths = HeadlessPaths.FromDefaults();
        if (!GameDataController.Instance.loaded)
            GameDataController.Instance.OpenArchive(paths.DataArcxPath);
        var ctx = HotfixLoadContext.Load(paths);
        var hdcType = ctx.HotfixAssembly.GetType("HotfixDataController")!;
        var getAdj = hdcType.GetMethod("GetMonsterValueTempleteAdjust", new[] { typeof(long) });
        Assert.NotNull(getAdj);
        var hdc = typeof(Singleton<>).MakeGenericType(hdcType).GetProperty("Instance")!.GetValue(null)!;
        var adj = getAdj.Invoke(hdc, new object[] { 6310010L });
        Assert.NotNull(adj);
    }

    [Fact]
    public void DOTweenFactoriesAndFluentExtensionsReturnNonNullInstances()
    {
        var paths = HeadlessPaths.FromDefaults();
        _ = HotfixLoadContext.Load(paths);

        var dotweenAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "DOTween");
        if (dotweenAsm == null)
        {
            byte[] patched = DummyDllHygiene.PatchInMemory(
                File.ReadAllBytes(Path.Combine(paths.DummyDllDir, "DOTween.dll")),
                "DOTween");
            using var ms = new MemoryStream(patched);
            dotweenAsm = AssemblyLoadContext.Default.LoadFromStream(ms);
        }

        var dotweenType = dotweenAsm.GetType("DG.Tweening.DOTween")!;
        var tweenType = dotweenAsm.GetType("DG.Tweening.Tween")!;
        var tweenerType = dotweenAsm.GetType("DG.Tweening.Tweener")!;
        var seqType = dotweenAsm.GetType("DG.Tweening.Sequence")!;
        var extType = dotweenAsm.GetType("DG.Tweening.TweenSettingsExtensions")!;
        var easeType = dotweenAsm.GetType("DG.Tweening.Ease")!;
        var callbackType = dotweenAsm.GetType("DG.Tweening.TweenCallback")!;

        var seq = dotweenType.GetMethod("Sequence", Type.EmptyTypes)!.Invoke(null, null);
        Assert.NotNull(seq);
        Assert.True(seqType.IsInstanceOfType(seq));

        var append = extType.GetMethod("Append", new[] { seqType, tweenType })!;
        var appended = append.Invoke(null, new object[] { seq, null });
        Assert.Same(seq, appended);

        var shake = dotweenType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "Shake" && tweenerType.IsAssignableFrom(m.ReturnType) &&
                                 m.GetParameters().Any(p => p.ParameterType == typeof(Vector3)))
            ?? dotweenType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "Shake" && tweenerType.IsAssignableFrom(m.ReturnType));

        var shakeArgs = shake.GetParameters()
            .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
            .ToArray();
        var tweener = shake.Invoke(null, shakeArgs);
        Assert.NotNull(tweener);
        Assert.True(tweenerType.IsInstanceOfType(tweener));

        var setEaseGeneric = extType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "SetEase" && m.IsGenericMethodDefinition &&
                        m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == easeType);
        var eased = setEaseGeneric.MakeGenericMethod(tweenerType)
            .Invoke(null, new[] { tweener, Enum.Parse(easeType, "Linear") });
        Assert.Same(tweener, eased);

        var noop = Delegate.CreateDelegate(callbackType, typeof(ShimReadinessTests).GetMethod(nameof(NoOpCallback), BindingFlags.NonPublic | BindingFlags.Static)!);
        tweenType.GetField("onUpdate", BindingFlags.Public | BindingFlags.Instance)!.SetValue(eased, noop);
        tweenType.GetField("onComplete", BindingFlags.Public | BindingFlags.Instance)!.SetValue(eased, noop);
        Assert.Same(noop, tweenType.GetField("onUpdate", BindingFlags.Public | BindingFlags.Instance)!.GetValue(eased));
        Assert.Same(noop, tweenType.GetField("onComplete", BindingFlags.Public | BindingFlags.Instance)!.GetValue(eased));
    }

    [Fact]
    public void PostProcessVolumeGameGraphicsAndCameraAllCamerasWork()
    {
        var paths = HeadlessPaths.FromDefaults();
        _ = HotfixLoadContext.Load(paths);

        Assembly LoadOrPatch(string asmName)
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == asmName);
            if (loaded != null) return loaded;
            byte[] patched = DummyDllHygiene.PatchInMemory(
                File.ReadAllBytes(Path.Combine(paths.DummyDllDir, asmName + ".dll")),
                asmName);
            using var ms = new MemoryStream(patched);
            return AssemblyLoadContext.Default.LoadFromStream(ms);
        }

        _ = LoadOrPatch("Unity.RenderPipelines.Core.Runtime");
        var ggAsm = LoadOrPatch("GameGraphics");

        var ppExt = ggAsm.GetType("SRPPostProcessVolumeExtensions")!;
        var quickCreate = ppExt.GetMethod("QuickCreatePostProcessVolume", BindingFlags.Public | BindingFlags.Static)!;
        var vol = quickCreate.Invoke(null, new object[] { true, 31, 100f, null, null });
        Assert.NotNull(vol);
        var volComp = Assert.IsAssignableFrom<Component>(vol);
        Assert.NotNull(volComp.gameObject);
        volComp.gameObject.SetActive(true);
        Assert.True(volComp.gameObject.activeSelf);
        var profile = vol.GetType().GetProperty("profile", BindingFlags.Public | BindingFlags.Instance)!.GetValue(vol);
        Assert.NotNull(profile);
        Object.DestroyImmediate(volComp.gameObject);

        var occType = ggAsm.GetType("OcclusionRendererManager")!;
        var occ = occType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        Assert.NotNull(occ);
        occType.GetMethod("PauseDetect", Type.EmptyTypes)!.Invoke(occ, null);
        occType.GetMethod("ResumeDetect", Type.EmptyTypes)!.Invoke(occ, null);

        var outlinableType = ggAsm.GetType("Game.Graphics.HighlightOutliner.Outlinable")!;
        var go = new GameObject("OutlinableTest");
        var outlinable = go.AddComponent(outlinableType);
        var outlineParams = outlinableType.GetProperty("OutlineParameters", BindingFlags.Public | BindingFlags.Instance)!.GetValue(outlinable);
        Assert.NotNull(outlineParams);
        Object.DestroyImmediate(go);

        Assert.NotNull(Camera.allCameras);
    }

    [Fact]
    public void VisualFxShimsProvideNonNullCollectionsAndSetup()
    {
        var paths = HeadlessPaths.FromDefaults();
        _ = HotfixLoadContext.Load(paths);

        var go = new GameObject("VisualFxTest");
        try
        {
            var stackComp = RendererMaterialStackComponent.Setup(go);
            Assert.NotNull(stackComp);
            Assert.NotNull(stackComp.rendererMaterialStacks);
            stackComp.InitRendererMaterialStacks(false, true, true, false);
            Assert.NotNull(stackComp.rendererMaterialStacks);
            Assert.Equal(1, (int)RendererMaterialStackComponent.StencilMode.Replace);
            Assert.Equal(RendererMaterialStack.kMaterialID_Origin, stackComp.currentMaterialID);

            var afterImg = AfterImageEffectComponentGroup.Setup(go);
            Assert.NotNull(afterImg);
            Assert.NotNull(afterImg.GetAfterImageEffectComponents());
            afterImg.UpdateMaterialPropertyName("_TintColor");
            Assert.Equal("_TintColor", afterImg.tintPropertyName);

            var ggAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "GameGraphics");
            if (ggAsm == null)
            {
                byte[] patched = DummyDllHygiene.PatchInMemory(
                    File.ReadAllBytes(Path.Combine(paths.DummyDllDir, "GameGraphics.dll")),
                    "GameGraphics");
                using var ms = new MemoryStream(patched);
                ggAsm = AssemblyLoadContext.Default.LoadFromStream(ms);
            }
            var overdrawableType = ggAsm.GetType("Game.Graphics.Overdrawer.Overdrawable")!;
            var overdrawable = go.AddComponent(overdrawableType);
            var renderers = overdrawableType.GetField("renderers", BindingFlags.Public | BindingFlags.Instance)!.GetValue(overdrawable);
            Assert.NotNull(renderers);
            var instances = overdrawableType.GetField("Instances", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
            Assert.NotNull(instances);
        }
        finally
        {
            Object.DestroyImmediate(go);
        }
    }

    [Fact]
    public void AssetBundleHydratorSelectsGameObjectOverSubAssetMonoBehaviours()
    {
        var paths = HeadlessPaths.FromDefaults();
        var ctx = HotfixLoadContext.Load(paths);
        using var hydrator = new AssetBundleHydrator(paths, ctx.HotfixAssembly);

        var pet = hydrator.LoadAsset("Assets/AssetBundles/Actor/Character/12301/12301_Pet.prefab", typeof(GameObject));
        Assert.IsType<GameObject>(pet);

        var anim = hydrator.LoadAsset("Assets/AssetBundles/Actor/Character/12301/12301_animation.prefab", typeof(GameObject));
        Assert.IsType<GameObject>(anim);
    }

    [Fact]
    public void HeadlessCompatibilityWeaverNoOpsCustomCameraAndMiniMapAwake()
    {
        var paths = HeadlessPaths.FromDefaults();
        var ctx = HotfixLoadContext.Load(paths);
        var asm = ctx.HotfixAssembly;

        var camType = asm.GetType("AdventureCustomCameraControlHandler")!;
        var camObj = RuntimeHelpers.GetUninitializedObject(camType);
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (string name in new[] { "Awake", "Start", "LateUpdate", "Active", "DeActive" })
            camType.GetMethod(name, bf, null, Type.EmptyTypes, null)!.Invoke(camObj, null);

        var matFxType = asm.GetType("AdventureFXPlayer_Material")!;
        var matFxObj = RuntimeHelpers.GetUninitializedObject(matFxType);
        matFxType.GetMethod("Play_Internal", bf, null, Type.EmptyTypes, null)!.Invoke(matFxObj, null);

        var miniMapType = asm.GetType("AdventureMiniMapController")!;
        var instProp = typeof(SceneSingleton<>).MakeGenericType(miniMapType)
            .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!;
        var existing = instProp.GetValue(null);
        var go = new GameObject("MiniMapTest");
        try
        {
            var mm = go.AddComponent(miniMapType);
            Assert.NotNull(mm);
            var inst = instProp.GetValue(null);
            Assert.NotNull(inst);
            Assert.Same(existing ?? mm, inst);
        }
        finally
        {
            Object.DestroyImmediate(go);
        }
    }

    [Fact]
    public void CinemachineVirtualCameraFollowAndLookAtPersist()
    {
        var paths = HeadlessPaths.FromDefaults();
        var cmAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Cinemachine");
        if (cmAsm == null)
        {
            byte[] patched = DummyDllHygiene.PatchInMemory(
                File.ReadAllBytes(Path.Combine(paths.DummyDllDir, "Cinemachine.dll")),
                "Cinemachine");
            using var ms = new MemoryStream(patched);
            cmAsm = AssemblyLoadContext.Default.LoadFromStream(ms);
        }

        var vcamGo = new GameObject("TestVCam");
        var beaconGo = new GameObject("TestBeacon");
        try
        {
            var vcamType = cmAsm.GetType("Cinemachine.CinemachineVirtualCamera")!;
            var vcam = vcamGo.AddComponent(vcamType);
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var followProp = vcamType.GetProperty("Follow", bf)!;
            var lookAtProp = vcamType.GetProperty("LookAt", bf)!;

            Assert.Null(followProp.GetValue(vcam));
            Assert.Null(lookAtProp.GetValue(vcam));

            followProp.SetValue(vcam, beaconGo.transform);
            lookAtProp.SetValue(vcam, beaconGo.transform);

            Assert.Same(beaconGo.transform, followProp.GetValue(vcam));
            Assert.Same(beaconGo.transform, lookAtProp.GetValue(vcam));

            followProp.SetValue(vcam, null);
            lookAtProp.SetValue(vcam, null);

            Assert.Null(followProp.GetValue(vcam));
            Assert.Null(lookAtProp.GetValue(vcam));
        }
        finally
        {
            Object.DestroyImmediate(vcamGo);
            Object.DestroyImmediate(beaconGo);
        }
    }

    [Fact]
    public void NonPreloadEmptyAssetPathStillLogsHardAssetMiss()
    {
        var paths = HeadlessPaths.FromDefaults();
        using var hydrator = new AssetBundleHydrator(paths);
        var logs = new List<string>();
        var prev = UnityEngine.Debug.LogHandler;
        UnityEngine.Debug.LogHandler = msg => logs.Add(msg);
        try
        {
            var result = hydrator.LoadAsset("Assets/AssetBundles/.prefab", typeof(GameObject));
            Assert.Null(result);
            Assert.Contains(logs, m => m.Contains("[Hydrator] Asset miss: path=Assets/AssetBundles/.prefab", StringComparison.Ordinal));
        }
        finally
        {
            UnityEngine.Debug.LogHandler = prev;
        }
    }

    [Fact]
    public void NebulaParserSupportsCAllAndIgnoresNonTeamCLinesAfterBuild()
    {
        string nebula = """
            build 127 125 107 214070 214048 214019 214071 214041 214040 510707:6 90016:20 @10001
            disc 214070 lv80 a8 c5 @10001
            emblem 127 1 2704 402 601 101 @10001
            c all s9 t3 f20 @10001
            c 111 s10 t5 f30 @10001
            c 127 t5 @10001
            """;

        var cfg = BuildImporter.ParseNebulaCommands(nebula);
        Assert.Equal(new[] { 127, 125, 107 }, cfg.Team.Select(c => c.Id).ToArray());
        Assert.Equal(new[] { 9, 9, 9, 9 }, cfg.Team[0].Skills);
        Assert.Equal(5, cfg.Team[0].Talent);
        Assert.Equal(20, cfg.Team[0].Affinity);
        Assert.Equal(3, cfg.Team[1].Talent);
        Assert.Equal(20, cfg.Team[1].Affinity);
        Assert.Equal(80, cfg.Discs.Single(d => d.Id == 214070).Level);
        Assert.Equal(5, cfg.Discs.Single(d => d.Id == 214070).Star);
    }

    [Fact]
    public void HydratorAndHandoffWarningsAreNotSwallowed()
    {
        var diag = new List<string>();
        var logs = new List<string>();
        var prev = UnityEngine.Debug.LogHandler;
        UnityEngine.Debug.LogHandler = msg => logs.Add(msg);
        try
        {
            var dummy = new DummyHandoffDto();
            SimulationRunner.SetPropOrField(dummy, "DoesNotExist", 123, diag);
            SimulationRunner.SetPropOrField(dummy, "Count", "not-an-int", diag);
            SimulationRunner.SetPropOrField(dummy, "RcdMarkDmgRatio", 10000, diag, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RcdMarkDmgRatio" });
            Assert.Contains(diag, m => m.Contains("[Handoff WARN] Missing member DummyHandoffDto.DoesNotExist", StringComparison.Ordinal));
            Assert.Contains(diag, m => m.Contains("[Handoff WARN] Failed setting DummyHandoffDto.Count", StringComparison.Ordinal));
            Assert.DoesNotContain(diag, m => m.Contains("RcdMarkDmgRatio", StringComparison.Ordinal));
            SimulationRunner.SetPropOrField(dummy, "RcdMarkDmgRatio", 12000, diag, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RcdMarkDmgRatio" });
            Assert.Contains(diag, m => m.Contains("[Handoff WARN] Missing member DummyHandoffDto.RcdMarkDmgRatio", StringComparison.Ordinal));
            Assert.Contains(logs, m => m.Contains("[Handoff WARN]", StringComparison.Ordinal));
        }
        finally
        {
            UnityEngine.Debug.LogHandler = prev;
        }
    }

    private sealed class DummyHandoffDto
    {
        public int Count { get; set; }
    }

    [Fact]
    public void SslogCompactorProducesValidGzippedSslogV1()
    {
        string ndjson = string.Join("\n", new[]
        {
            "=== JSON log started 12:00:00 ===",
            """{"Type":"Reset","Time":"00:00.000","ResetId":"headless-42","Simulated":true}""",
            """{"Type":"Record","Time":"00:00.000","mode":"bossblitz","team":[127]}""",
            """{"Type":"Hit","Time":"00:01.000","Attacker":"p:127","HitConfig":{"sourceType":1,"hitDamageId":127100001},"AttackerStats":{"attrs":[{"id":1,"origin":100,"base":10,"pct":0,"abs":0}]},"AttackerBuffs":{"buffs":[{"configId":1001,"stacks":2,"totalTime":10,"leftTime":5}]},"DamageParams":{"skillLevel":10,"isCrit":true,"isDot":false,"hudColor":1,"skillPercentAmend":0,"talentGroupPercentAmend":0,"skillAbsAmend":0,"talentGroupAbsAmend":0,"perkIntensityRatio":1,"slotDmgRatio":1,"fromEE":1,"erAmend":1,"defAmend":1,"rcdSlotDmgRatio":1,"toEERCD":1,"skillIntensityRatio":1,"toughnessBrokenDmgRatio":1,"critRatio":1.5,"envAmendRatio":1,"finalDamage":12345}}"""
        });

        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ndjson));
        byte[] gz = SslogCompactor.CompactStreamToGzipBytes(ms);
        Assert.True(gz.Length > 18);
        Assert.Equal(0x1f, gz[0]);
        Assert.Equal(0x8b, gz[1]);

        using var inMs = new MemoryStream(gz);
        using var gzs = new System.IO.Compression.GZipStream(inMs, System.IO.Compression.CompressionMode.Decompress);
        using var sr = new StreamReader(gzs);
        var doc = Newtonsoft.Json.Linq.JObject.Parse(sr.ReadToEnd());
        Assert.Equal("sslog-v1", (string)doc["format"]);
        Assert.True((bool)doc["events"]![0]!["Simulated"]!);
        Assert.Equal(0, (int)doc["events"]![2]!["_hc"]!);
        Assert.Equal(12345L, (long)doc["events"]![2]!["_dp"]![19]!);
        Assert.Equal(1, (int)doc["events"]![2]!["_dp"]![1]!);
        Assert.Single(doc["pools"]!["st"]!);
        Assert.Single(doc["pools"]!["bf"]!);
    }

    private static void NoOpCallback() { }
}
