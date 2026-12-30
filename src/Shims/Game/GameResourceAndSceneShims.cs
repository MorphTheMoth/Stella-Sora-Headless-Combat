using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using TrueSync;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public static class GameResourceLoader
{
    public const string RootPath = "Assets/AssetBundles/";
    public const string MetaBundleName = "res_meta";
    public const string ConfigureDataPath = "Assets/AssetBundles/_Meta/GameResourceConfig.asset";

    public enum ResourceType
    {
        Any = 0,
        Global = 100,
        Module = 150,
        UI = 200,
        Icon = 300,
        Image = 350,
        Actor2D = 400,
        Actor = 500,
        Env = 600,
        FX = 700,
        Script = 1000,
        Audio = 1100,
        Shader = 1200
    }

    public static Func<string, bool> AssetExistsHandler;
    public static Func<string, Type, Object> AssetLoadHandler;
    public static Func<string, List<string>, Type, List<Object>> AssetsLoadHandler;
    public static Func<string, string, Type, Object> SubAssetLoadHandler;
    public static Func<string, Type, List<Object>> AllSubAssetsLoadHandler;

    public static List<string> ActivedAssetOverrideTags { get; } = new();

    public static void Setup() { }
    public static BundleGroup GetPresetBundleGroup(string groupName) => new(groupName);
    public static BundleGroup CloneBundleGroup(string groupName) => new(groupName);
    public static void ReleaseBundleGroup(BundleGroup bundleGroup) { }
    public static void DestroyBundleGroup(BundleGroup bundleGroup) { }
    public static void LoadAssetBundle(string presetGroupName, string bundleOrAssetDirName) { }
    public static void LoadAssetBundle(BundleGroup bundleGroup, string bundleOrAssetDirName) { }
    public static void Unload() { }
    public static void Unload(string bundleGroupName, string assetOrBundleName) { }

    public static bool ExistsAsset(string assetName, BundleGroup bundleGroup = null)
        => AssetExistsHandler != null && AssetExistsHandler(assetName);

    public static Object LoadAsset(ResourceType resType, string assetName, Type assetType, BundleGroup bundleGroup = null)
        => AssetLoadHandler?.Invoke(assetName, assetType);

    public static void LoadAssetAsync(ResourceType resType, string assetName, Type assetType, BundleHandler.LoadAssetAsyncCallback callback, BundleGroup bundleGroup = null)
    {
        var asset = LoadAsset(resType, assetName, assetType, bundleGroup);
        callback?.Invoke(asset);
    }

    public static List<Object> LoadAssets(ResourceType resType, List<string> assetNames, Type assetType, BundleGroup bundleGroup = null)
    {
        var list = new List<Object>(assetNames?.Count ?? 0);
        if (assetNames == null) return list;
        foreach (var n in assetNames)
            list.Add(LoadAsset(resType, n, assetType, bundleGroup));
        return list;
    }

    public static void LoadAssetsAsync(ResourceType resType, List<string> assetNames, Type assetType, BundleHandler.LoadAssetsAsyncCallback callback, BundleGroup bundleGroup = null)
    {
        callback?.Invoke(LoadAssets(resType, assetNames, assetType, bundleGroup));
    }

    public static Object LoadSubAsset(ResourceType resType, string assetName, string subAssetName, Type assetType, BundleGroup bundleGroup = null)
        => SubAssetLoadHandler?.Invoke(assetName, subAssetName, assetType);

    public static void LoadSubAssetAsync(ResourceType resType, string assetName, string subAssetName, Type assetType, BundleHandler.LoadAssetAsyncCallback callback, BundleGroup bundleGroup = null)
        => callback?.Invoke(LoadSubAsset(resType, assetName, subAssetName, assetType, bundleGroup));

    public static List<Object> LoadSubAssets(ResourceType resType, string assetName, List<string> subAssetNames, Type assetType, BundleGroup bundleGroup = null)
    {
        var list = new List<Object>(subAssetNames?.Count ?? 0);
        if (subAssetNames == null) return list;
        foreach (var s in subAssetNames)
            list.Add(LoadSubAsset(resType, assetName, s, assetType, bundleGroup));
        return list;
    }

    public static void LoadSubAssetsAsync(ResourceType resType, string assetName, List<string> subAssetNames, Type assetType, BundleHandler.LoadAssetsAsyncCallback callback, BundleGroup bundleGroup = null)
        => callback?.Invoke(LoadSubAssets(resType, assetName, subAssetNames, assetType, bundleGroup));

    public static List<Object> LoadAllSubAssets(ResourceType resType, string assetName, Type assetType, BundleGroup bundleGroup = null)
        => AllSubAssetsLoadHandler?.Invoke(assetName, assetType) ?? new List<Object>();

    public static void LoadAllSubAssetsAsync(ResourceType resType, string assetName, Type assetType, BundleHandler.LoadAssetsAsyncCallback callback, BundleGroup bundleGroup = null)
        => callback?.Invoke(LoadAllSubAssets(resType, assetName, assetType, bundleGroup));
}

public class SceneLoaderController : MonoSingleton<SceneLoaderController>
{
    public const string SceneAssetsBundleSuffix = "_assets";

    public delegate void LoadDelegate(Scene scene);

    public static Func<string, LoadSceneMode, Scene> SceneLoadHandler;
    public static Func<string, string, Type, Object> SceneAssetLoadHandler;

    private readonly Dictionary<string, Scene> _loadedScenes = new(StringComparer.OrdinalIgnoreCase);

    public bool isInitialized { get; protected set; } = true;

    public bool IsSceneLoaded(string scenePath) => !string.IsNullOrEmpty(scenePath) && _loadedScenes.ContainsKey(scenePath);

    public bool TryGetLoadedScene(string scenePath, out Scene scene)
    {
        if (!string.IsNullOrEmpty(scenePath) && _loadedScenes.TryGetValue(scenePath, out scene))
            return true;
        scene = default;
        return false;
    }

    public Scene[] GetLoadedScenes()
    {
        var arr = new Scene[_loadedScenes.Count];
        _loadedScenes.Values.CopyTo(arr, 0);
        return arr;
    }

    public Scene LoadSceneImmediate(string scenePath, LoadSceneMode loadSceneMode = LoadSceneMode.Single)
    {
        Scene scene = SceneLoadHandler != null
            ? SceneLoadHandler(scenePath, loadSceneMode)
            : SceneManager.CreateOrGetScene(scenePath);
        if (!string.IsNullOrEmpty(scenePath))
            _loadedScenes[scenePath] = scene;
        return scene;
    }

    public void LoadScene(string scenePath, LoadSceneMode loadSceneMode, LocalPhysicsMode localPhysicsMode = LocalPhysicsMode.None, LoadDelegate onLoad = null)
    {
        var scene = LoadSceneImmediate(scenePath, loadSceneMode);
        onLoad?.Invoke(scene);
    }

    public void LoadSceneAsync(string scenePath, LoadSceneMode loadSceneMode, LocalPhysicsMode localPhysicsMode = LocalPhysicsMode.None, BundleHandler.LoadSceneAsyncCallback onLoad = null)
    {
        var scene = LoadSceneImmediate(scenePath, loadSceneMode);
        onLoad?.Invoke(scene.name, BundleHandler.SceneLoadedProgress);
        onLoad?.Invoke(scene.name, BundleHandler.SceneActivedProgress);
    }

    public void UnloadAdditiveSceneAsync(string scenePath, UnloadSceneOptions unloadOptions = UnloadSceneOptions.None, BundleHandler.LoadSceneAsyncCallback onUnload = null, bool unloadBundle = false)
    {
        if (!string.IsNullOrEmpty(scenePath))
            _loadedScenes.Remove(scenePath);
        onUnload?.Invoke(scenePath, BundleHandler.SceneUnloadedProgress);
    }

    public void UnloadAdditiveSceneAsync(Scene scene, UnloadSceneOptions unloadOptions = UnloadSceneOptions.None, BundleHandler.LoadSceneAsyncCallback onUnload = null, bool unloadBundle = false)
    {
        onUnload?.Invoke(scene.name, BundleHandler.SceneUnloadedProgress);
    }

    public void ReleaseAdditiveScenes() => _loadedScenes.Clear();

    public Object LoadAsset(string scenePath, string assetName, Type assetType, LoadSceneMode loadSceneMode = LoadSceneMode.Additive)
        => SceneAssetLoadHandler?.Invoke(scenePath, assetName, assetType)
           ?? GameResourceLoader.LoadAsset(GameResourceLoader.ResourceType.Env, assetName, assetType, null);
}

public class ActionAnimationMixerPlayable
{
    public AnimationClip playingAnimationClip { get; set; }
    public float totalPlayingTime { get; set; }
    public float speed { get; set; } = 1f;
    public bool isPlaying { get; set; }
    public bool isPaused { get; set; }
    public int maxLoopCount { get; set; } = 1;
    public bool pauseOnEnd { get; set; }
    public Action onComplete { get; set; }
    public int currentStateHash { get; set; }
}

public class HybirdAnimatorController : MonoBehaviour
{
    private readonly Dictionary<int, bool> _boolParameters = new();
    private readonly Dictionary<int, float> _floatParameters = new();
    private readonly Dictionary<int, int> _intParameters = new();
    private readonly Dictionary<int, float> _secondaryFloatParameters = new();
    private readonly Dictionary<int, bool> _secondaryBoolParameters = new();
    private readonly List<AnimationClip> _registeredClips = new();
    private bool _baseAnimatorClipsLoaded;

    public float playbackTimeScale { get; set; } = 1f;
    public Transform rootBoneNode { get; set; }
    public Vector3 rootBoneOffset { get; set; }
    public bool rootBoneRotationLocked { get; set; }

    public Action<AnimationClip, ActionAnimationType> onPlayActionAnimation;
    public Action<AnimationClip, ActionAnimationType> onPauseActionAnimation;
    public Action<AnimationClip, ActionAnimationType> onResumeActionAnimation;
    public Action<AnimationClip, ActionAnimationType> onFinishActionAnimation;
    public Action<AnimationClip, ActionAnimationType> onStopActionAnimation;

    public bool GetBool(string name) => GetBool(Animator.StringToHash(name));
    public bool GetBool(int id) => _boolParameters.TryGetValue(id, out var value) && value;
    public void SetBool(string name, bool value) => SetBool(Animator.StringToHash(name), value);
    public void SetBool(int id, bool value, bool isSecCtr = false)
        => (isSecCtr ? _secondaryBoolParameters : _boolParameters)[id] = value;
    public float GetFloat(string name) => GetFloat(Animator.StringToHash(name));
    public float GetFloat(int id, bool isSecCtr = false)
        => (isSecCtr ? _secondaryFloatParameters : _floatParameters).TryGetValue(id, out var value) ? value : 0f;
    public void SetFloat(string name, float value) => SetFloat(Animator.StringToHash(name), value);
    public void SetFloat(int id, float value, bool isSecCtr = false)
        => (isSecCtr ? _secondaryFloatParameters : _floatParameters)[id] = value;
    public int GetInteger(string name) => GetInteger(Animator.StringToHash(name));
    public int GetInteger(int id) => _intParameters.TryGetValue(id, out var value) ? value : 0;
    public void SetInteger(string name, int value) => SetInteger(Animator.StringToHash(name), value);
    public void SetInteger(int id, int value) => _intParameters[id] = value;

    public enum LayerNames
    {
        Base = 0,
        BaseOverrideWithMask = 1,
        ActionOverride = 2,
        ActionWithMask = 3,
        AnimationAdditive = 4,
        LayerCount = 5
    }

    public enum ActionAnimationType
    {
        ActionWithMask = 0,
        ActionOverride = 1,
        AnimationAdditive = 2,
        BaseOverrideWithMask = 10
    }

    public class PlayableStateInfo
    {
        public AnimationClip playingAnimationClip;
        public float totalPlayingTime;
        public float speed = 1f;
        public bool isPlaying;
        public Action onComplete;
        public int currentStateHash;
    }

    public static readonly int LeaveStateHash = Animator.StringToHash("Leave");

    public ActionAnimationMixerPlayable actionWithMaskPlayable { get; } = new();
    public ActionAnimationMixerPlayable actionOverridePlayable { get; } = new();
    public ActionAnimationMixerPlayable animationAdditivePlayable { get; } = new();
    public ActionAnimationMixerPlayable baseOverrideWithMaskPlayable { get; } = new();
    private AvatarMask _actionAvatarMask;
    private UnityEngine.Animations.AnimatorControllerPlayable _defaultAnimatorControllerPlayable;
    private float _leaveRemaining;
    public UnityEngine.Animations.AnimatorControllerPlayable defaultAnimatorControllerPlayable => _defaultAnimatorControllerPlayable;
    public Dictionary<string, AnimationClip> overriddenClips { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, float> _actionTimers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action> _actionCallbacks = new(StringComparer.OrdinalIgnoreCase);

    private ActionAnimationMixerPlayable GetMixer(ActionAnimationType type) => type switch
    {
        ActionAnimationType.ActionWithMask => actionWithMaskPlayable,
        ActionAnimationType.ActionOverride => actionOverridePlayable,
        ActionAnimationType.AnimationAdditive => animationAdditivePlayable,
        ActionAnimationType.BaseOverrideWithMask => baseOverrideWithMaskPlayable,
        _ => baseOverrideWithMaskPlayable
    };

    private IEnumerable<(ActionAnimationType Type, ActionAnimationMixerPlayable Mixer)> AllMixers()
    {
        yield return (ActionAnimationType.ActionWithMask, actionWithMaskPlayable);
        yield return (ActionAnimationType.ActionOverride, actionOverridePlayable);
        yield return (ActionAnimationType.AnimationAdditive, animationAdditivePlayable);
        yield return (ActionAnimationType.BaseOverrideWithMask, baseOverrideWithMaskPlayable);
    }

    public AnimationClip GetPlayingActionAnimationClip(ActionAnimationType actionAnimType)
    {
        var mixer = GetMixer(actionAnimType);
        return mixer.isPlaying ? mixer.playingAnimationClip : null;
    }

    public void AddActionAnimationClip(AnimationClip animationClip, ActionAnimationType actionAnimType)
    {
        if (animationClip == null) return;
        if (!_registeredClips.Contains(animationClip))
            _registeredClips.Add(animationClip);
        if (!string.IsNullOrEmpty(animationClip.name))
            overriddenClips[animationClip.name] = animationClip;
    }

    public void RemoveActionAnimationClip(AnimationClip animationClip, ActionAnimationType actionAnimType)
    {
        if (animationClip == null) return;
        _registeredClips.Remove(animationClip);
    }

    public void SetActionAnimationAvatarMask(AvatarMask avatarMask)
    {
        _actionAvatarMask = avatarMask;
    }

    public bool IsPlaying(ActionAnimationType actionAnimType)
        => GetMixer(actionAnimType).isPlaying;

    public bool IsPaused(ActionAnimationType actionAnimType)
        => GetMixer(actionAnimType).isPaused;

    public bool IsPlaying(string animName = null)
    {
        if (string.IsNullOrEmpty(animName))
        {
            if (_actionTimers.Count > 0) return true;
            foreach (var (_, mixer) in AllMixers())
                if (mixer.isPlaying) return true;
            return false;
        }
        return _actionTimers.ContainsKey(animName);
    }

    public void PlayActionAnimation(
        AnimationClip animationClip,
        ActionAnimationType actionAnimType,
        float fadeIn,
        float fadeOut,
        float speed = 1f,
        int maxLoopCount = 1,
        bool pauseOnEnd = false,
        Action onComplete = null)
    {
        if (animationClip == null)
        {
            onComplete?.Invoke();
            return;
        }
        var mixer = GetMixer(actionAnimType);
        mixer.playingAnimationClip = animationClip;
        mixer.totalPlayingTime = 0f;
        mixer.speed = speed > 0f ? speed : 1f;
        mixer.maxLoopCount = maxLoopCount;
        mixer.pauseOnEnd = pauseOnEnd;
        mixer.isPaused = false;
        mixer.isPlaying = true;
        mixer.onComplete = onComplete;
        onPlayActionAnimation?.Invoke(animationClip, actionAnimType);
        if (maxLoopCount > 0 && animationClip.length <= 0f)
        {
            var cb = mixer.onComplete;
            mixer.onComplete = null;
            if (!pauseOnEnd)
                mixer.isPlaying = false;
            else
                mixer.isPaused = true;
            onFinishActionAnimation?.Invoke(animationClip, actionAnimType);
            cb?.Invoke();
        }
    }

    public void PlayActionAnimation(string animName, Action onComplete = null, float speed = 1f)
    {
        if (string.IsNullOrEmpty(animName))
        {
            onComplete?.Invoke();
            return;
        }
        EnsureBaseAnimatorClipsLoaded();
        float len = 0.5f;
        AnimationClip clip = null;
        if (overriddenClips.TryGetValue(animName, out var found) && found != null && found.length > 0f)
        {
            clip = found;
            len = found.length;
        }
        else
        {
            for (int i = 0; i < _registeredClips.Count; i++)
            {
                var rc = _registeredClips[i];
                if (rc != null && rc.length > 0f && string.Equals(rc.name, animName, StringComparison.OrdinalIgnoreCase))
                {
                    clip = rc;
                    len = rc.length;
                    break;
                }
            }
        }
        baseOverrideWithMaskPlayable.playingAnimationClip = clip ?? new AnimationClip { name = animName, length = len };
        baseOverrideWithMaskPlayable.totalPlayingTime = 0f;
        baseOverrideWithMaskPlayable.speed = speed > 0f ? speed : 1f;
        baseOverrideWithMaskPlayable.maxLoopCount = 1;
        baseOverrideWithMaskPlayable.pauseOnEnd = false;
        baseOverrideWithMaskPlayable.isPaused = false;
        baseOverrideWithMaskPlayable.isPlaying = true;
        baseOverrideWithMaskPlayable.onComplete = onComplete;
        _actionTimers[animName] = len / baseOverrideWithMaskPlayable.speed;
        if (onComplete != null)
            _actionCallbacks[animName] = onComplete;
    }

    public void SetActionAnimationPlaybackSpeed(ActionAnimationType actionAnimType, float playbackSpeed)
    {
        GetMixer(actionAnimType).speed = playbackSpeed > 0f ? playbackSpeed : 0f;
    }

    public void StopActionAnimation(ActionAnimationType actionAnimType, float fadeOut)
        => ForceStopActionAnimation(actionAnimType);

    public void ForceStopActionAnimation(ActionAnimationType actionAnimType)
    {
        var mixer = GetMixer(actionAnimType);
        if (!mixer.isPlaying && mixer.playingAnimationClip == null)
            return;
        var clip = mixer.playingAnimationClip;
        mixer.isPlaying = false;
        mixer.isPaused = false;
        mixer.totalPlayingTime = 0f;
        mixer.onComplete = null;
        if (clip != null)
            onStopActionAnimation?.Invoke(clip, actionAnimType);
    }

    public void StopActionAnimation(string animName = null)
    {
        if (string.IsNullOrEmpty(animName))
        {
            ForceStopAllActionAnimation();
            return;
        }
        _actionTimers.Remove(animName);
        _actionCallbacks.Remove(animName);
        if (_actionTimers.Count == 0)
            baseOverrideWithMaskPlayable.isPlaying = false;
    }

    public void ForceStopAllActionAnimation()
    {
        _actionTimers.Clear();
        _actionCallbacks.Clear();
        foreach (var (type, mixer) in AllMixers())
        {
            if (mixer.isPlaying && mixer.playingAnimationClip != null)
                onStopActionAnimation?.Invoke(mixer.playingAnimationClip, type);
            mixer.isPlaying = false;
            mixer.isPaused = false;
            mixer.totalPlayingTime = 0f;
            mixer.onComplete = null;
        }
    }

    public void ResetAnimatorControllerDefaultState()
    {
        _defaultAnimatorControllerPlayable = new UnityEngine.Animations.AnimatorControllerPlayable(0);
        _leaveRemaining = 0f;
    }

    public void SetLeaveTrigger()
    {
        _defaultAnimatorControllerPlayable = new UnityEngine.Animations.AnimatorControllerPlayable(LeaveStateHash);
        _leaveRemaining = ResolveLeaveClipLength();
    }

    private void EnsureBaseAnimatorClipsLoaded()
    {
        if (_baseAnimatorClipsLoaded) return;
        _baseAnimatorClipsLoaded = true;
        var anim = gameObject?.GetComponent<Animator>();
        if (anim?.runtimeAnimatorController == null) return;
        var rac = anim.runtimeAnimatorController;
        if (rac is AnimatorOverrideController aoc)
        {
            var list = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            aoc.GetOverrides(list);
            foreach (var kv in list)
            {
                if (kv.Value != null)
                {
                    if (kv.Key != null && !string.IsNullOrEmpty(kv.Key.name))
                        overriddenClips.TryAdd(kv.Key.name, kv.Value);
                    if (!string.IsNullOrEmpty(kv.Value.name))
                        overriddenClips.TryAdd(kv.Value.name, kv.Value);
                }
            }
        }
        var extraClips = rac.animationClips;
        if (extraClips != null)
        {
            for (int i = 0; i < extraClips.Length; i++)
            {
                var clip = extraClips[i];
                if (clip != null && !string.IsNullOrEmpty(clip.name))
                    overriddenClips.TryAdd(clip.name, clip);
            }
        }
    }

    private float ResolveLeaveClipLength()
    {
        var clip = FindLeaveClip(overriddenClips.Values);
        if (clip != null) return clip.length;

        // Normal characters never call SwitchActorAnimationGroup, so HybirdAnimatorController
        // only has comboGroup clips while Out_Anim/<char>_Out01 lives on the sibling Animator's
        // runtimeAnimatorController (played natively in Unity when LeaveHash is triggered).
        EnsureBaseAnimatorClipsLoaded();
        var anim = gameObject?.GetComponent<Animator>();
        if (anim?.runtimeAnimatorController is AnimatorOverrideController aoc)
        {
            var list = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            aoc.GetOverrides(list);
            clip = FindLeaveClipFromOverrides(list);
            if (clip != null) return clip.length;
        }
        clip = FindLeaveClip(overriddenClips.Values);
        if (clip != null) return clip.length;

        clip = FindLeaveClip(_registeredClips);
        if (clip != null) return clip.length;

        return 0.5f;
    }

    private static AnimationClip FindLeaveClipFromOverrides(List<KeyValuePair<AnimationClip, AnimationClip>> overrides)
    {
        for (int i = 0; i < overrides.Count; i++)
        {
            var kv = overrides[i];
            var ovr = kv.Value;
            if (ovr == null || ovr.length <= 0f) continue;
            if (kv.Key != null && string.Equals(kv.Key.name, "Out_Anim", StringComparison.OrdinalIgnoreCase))
                return ovr;
            if (kv.Key != null && string.Equals(kv.Key.name, "Leave", StringComparison.OrdinalIgnoreCase))
                return ovr;
        }
        var ovrClips = new List<AnimationClip>(overrides.Count);
        for (int i = 0; i < overrides.Count; i++)
            if (overrides[i].Value != null) ovrClips.Add(overrides[i].Value);
        return FindLeaveClip(ovrClips);
    }

    private static AnimationClip FindLeaveClip(IEnumerable<AnimationClip> clips)
    {
        if (clips == null) return null;
        AnimationClip outFallback = null;
        foreach (var clip in clips)
        {
            if (clip == null || clip.length <= 0f) continue;
            var name = clip.name;
            if (string.IsNullOrEmpty(name) || name.Contains("Summon", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.Equals("Out_Anim", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Leave", StringComparison.OrdinalIgnoreCase))
                return clip;
            if (name.EndsWith("_Out01", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Out01", StringComparison.OrdinalIgnoreCase))
                return clip;
            if (outFallback == null &&
                (name.EndsWith("_Out", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Out", StringComparison.OrdinalIgnoreCase)))
                outFallback = clip;
        }
        return outFallback;
    }

    public void SetTrigger(int id)
    {
        if (id == Animator.StringToHash("leave")) SetLeaveTrigger();
    }

    public void OverrideAnimatorControllerClips(Dictionary<string, AnimationClip> clips)
    {
        if (clips == null) return;
        foreach (var kv in clips)
            overriddenClips[kv.Key] = kv.Value;
    }

    public void OverrideAnimatorControllerClips(RuntimeAnimatorController runtimeAnimatorController)
    {
        if (runtimeAnimatorController == null) return;
        if (runtimeAnimatorController is AnimatorOverrideController aoc)
        {
            OverrideAnimatorControllerClips(aoc);
            return;
        }
        var clips = runtimeAnimatorController.animationClips;
        if (clips == null) return;
        for (int i = 0; i < clips.Length; i++)
        {
            var clip = clips[i];
            if (clip != null && !string.IsNullOrEmpty(clip.name))
                overriddenClips[clip.name] = clip;
        }
    }

    public void OverrideAnimatorControllerClips(AnimatorOverrideController aoc)
    {
        if (aoc == null) return;
        var list = new List<KeyValuePair<AnimationClip, AnimationClip>>();
        aoc.GetOverrides(list);
        foreach (var kv in list)
        {
            if (kv.Value != null)
            {
                if (kv.Key != null && !string.IsNullOrEmpty(kv.Key.name))
                    overriddenClips[kv.Key.name] = kv.Value;
                if (!string.IsNullOrEmpty(kv.Value.name))
                    overriddenClips[kv.Value.name] = kv.Value;
            }
        }
        var extraClips = aoc.animationClips;
        if (extraClips != null)
        {
            for (int i = 0; i < extraClips.Length; i++)
            {
                var clip = extraClips[i];
                if (clip != null && !string.IsNullOrEmpty(clip.name))
                    overriddenClips[clip.name] = clip;
            }
        }
    }

    public void Step(float dt)
    {
        float scaledDt = dt * playbackTimeScale;
        if (_leaveRemaining > 0f)
        {
            _leaveRemaining -= scaledDt;
            if (_leaveRemaining <= 0f)
                _defaultAnimatorControllerPlayable = new UnityEngine.Animations.AnimatorControllerPlayable(0);
        }
        foreach (var (type, mixer) in AllMixers())
        {
            if (!mixer.isPlaying || mixer.isPaused) continue;
            mixer.totalPlayingTime += scaledDt * mixer.speed;
            if (mixer.maxLoopCount > 0 && mixer.playingAnimationClip != null)
            {
                float targetLen = mixer.playingAnimationClip.length * mixer.maxLoopCount;
                if (targetLen > 0f && mixer.totalPlayingTime >= targetLen)
                {
                    var clip = mixer.playingAnimationClip;
                    var cb = mixer.onComplete;
                    mixer.onComplete = null;
                    if (mixer.pauseOnEnd)
                    {
                        mixer.isPaused = true;
                        mixer.totalPlayingTime = targetLen;
                    }
                    else
                    {
                        mixer.isPlaying = false;
                    }
                    onFinishActionAnimation?.Invoke(clip, type);
                    cb?.Invoke();
                }
            }
        }

        if (_actionTimers.Count == 0) return;
        List<string> done = null;
        var keys = new List<string>(_actionTimers.Keys);
        foreach (var k in keys)
        {
            float rem = _actionTimers[k] - scaledDt;
            if (rem <= 0f)
                (done ??= new List<string>()).Add(k);
            else
                _actionTimers[k] = rem;
        }
        if (done != null)
        {
            foreach (var k in done)
            {
                _actionTimers.Remove(k);
                if (_actionCallbacks.Remove(k, out var cb))
                    cb?.Invoke();
            }
            if (_actionTimers.Count == 0)
                baseOverrideWithMaskPlayable.isPlaying = false;
        }
    }

    private void Update() => Step(Time.deltaTime);
}

public class AnimationSlotConfigComponent : MonoBehaviour
{
    public enum SlotType
    {
        Base = -1,
        None = 0,
        Root = 1,
        MassCenter = 2,
        Body = 3,
        Head = 4,
        HeadTop = 5,
        LeftShoulder = 6,
        LeftHand = 7,
        RightShoulder = 8,
        RightHand = 9,
        LeftFoot = 10,
        LeftFoot2 = 110,
        RightFoot = 11,
        RightFoot2 = 111,
        TargetFlag = 120,
        Extra_1 = 51,
        Extra_2 = 52,
        Extra_3 = 53,
        Extra_4 = 54,
        Extra_5 = 55,
        Extra_6 = 56,
        Extra_7 = 57,
        Extra_8 = 58,
        Extra_9 = 59,
        Extra_10 = 60
    }

    [Serializable]
    public class AnimationSlotConfigVariantGroup
    {
        public string name;
        public Transform massCenterSlot;
        public Transform bodySlot;
        public Transform headSlot;
        public Transform headTopSlot;
        public Transform leftShoulderSlot;
        public Transform leftHandSlot;
        public Transform rightShoulderSlot;
        public Transform rightHandSlot;
        public Transform leftFootSlot;
        public Transform leftFoot2Slot;
        public Transform rightFootSlot;
        public Transform rightFoot2Slot;
        public Transform targetFlagSlot;
        public Transform extraSlot_1;
        public Transform extraSlot_2;
        public Transform extraSlot_3;
        public Transform extraSlot_4;
        public Transform extraSlot_5;
        public Transform extraSlot_6;
        public Transform extraSlot_7;
        public Transform extraSlot_8;
        public Transform extraSlot_9;
        public Transform extraSlot_10;
        public Transform markSlot_Root;
        public Transform markSlot_1;
        public Transform markSlot_2;
        public Transform markSlot_3;
    }

    public Transform rootSlot;
    public Vector3 rootSlotOffset;
    public Transform massCenterSlot;
    public Transform bodySlot;
    public Transform headSlot;
    public Transform headTopSlot;
    public Transform leftShoulderSlot;
    public Transform leftHandSlot;
    public Transform rightShoulderSlot;
    public Transform rightHandSlot;
    public Transform leftFootSlot;
    public Transform leftFoot2Slot;
    public Transform rightFootSlot;
    public Transform rightFoot2Slot;
    public Transform targetFlagSlot;
    public Transform extraSlot_1;
    public Transform extraSlot_2;
    public Transform extraSlot_3;
    public Transform extraSlot_4;
    public Transform extraSlot_5;
    public Transform extraSlot_6;
    public Transform extraSlot_7;
    public Transform extraSlot_8;
    public Transform extraSlot_9;
    public Transform extraSlot_10;
    public Transform markSlot_Root;
    public Transform markSlot_1;
    public Transform markSlot_2;
    public Transform markSlot_3;
    public AnimationSlotConfigVariantGroup[] variantGroups;

    public Action onSlotGroupChange { get; set; }

    private AnimationSlotConfigVariantGroup _activedVariantGroup;

    public void ActiveDefaultSlotGroup()
    {
        if (_activedVariantGroup == null) return;
        _activedVariantGroup = null;
        onSlotGroupChange?.Invoke();
    }

    public bool ActiveVariantSlotGroup(string name)
    {
        if (string.IsNullOrEmpty(name) || variantGroups == null) return false;
        for (int i = 0; i < variantGroups.Length; i++)
        {
            var g = variantGroups[i];
            if (g != null && g.name == name)
            {
                _activedVariantGroup = g;
                onSlotGroupChange?.Invoke();
                return true;
            }
        }
        return false;
    }

    public Transform GetSlotNode(SlotType slotType, bool fallbackToRoot = false)
    {
        var v = _activedVariantGroup;
        Transform node = slotType switch
        {
            SlotType.Base => transform,
            SlotType.None => null,
            SlotType.Root => rootSlot != null ? rootSlot : transform,
            SlotType.MassCenter => v?.massCenterSlot != null ? v.massCenterSlot : massCenterSlot,
            SlotType.Body => v?.bodySlot != null ? v.bodySlot : bodySlot,
            SlotType.Head => v?.headSlot != null ? v.headSlot : headSlot,
            SlotType.HeadTop => v?.headTopSlot != null ? v.headTopSlot : headTopSlot,
            SlotType.LeftShoulder => v?.leftShoulderSlot != null ? v.leftShoulderSlot : leftShoulderSlot,
            SlotType.LeftHand => v?.leftHandSlot != null ? v.leftHandSlot : leftHandSlot,
            SlotType.RightShoulder => v?.rightShoulderSlot != null ? v.rightShoulderSlot : rightShoulderSlot,
            SlotType.RightHand => v?.rightHandSlot != null ? v.rightHandSlot : rightHandSlot,
            SlotType.LeftFoot => v?.leftFootSlot != null ? v.leftFootSlot : leftFootSlot,
            SlotType.LeftFoot2 => v?.leftFoot2Slot != null ? v.leftFoot2Slot : leftFoot2Slot,
            SlotType.RightFoot => v?.rightFootSlot != null ? v.rightFootSlot : rightFootSlot,
            SlotType.RightFoot2 => v?.rightFoot2Slot != null ? v.rightFoot2Slot : rightFoot2Slot,
            SlotType.TargetFlag => v?.targetFlagSlot != null ? v.targetFlagSlot : targetFlagSlot,
            SlotType.Extra_1 => v?.extraSlot_1 != null ? v.extraSlot_1 : extraSlot_1,
            SlotType.Extra_2 => v?.extraSlot_2 != null ? v.extraSlot_2 : extraSlot_2,
            SlotType.Extra_3 => v?.extraSlot_3 != null ? v.extraSlot_3 : extraSlot_3,
            SlotType.Extra_4 => v?.extraSlot_4 != null ? v.extraSlot_4 : extraSlot_4,
            SlotType.Extra_5 => v?.extraSlot_5 != null ? v.extraSlot_5 : extraSlot_5,
            SlotType.Extra_6 => v?.extraSlot_6 != null ? v.extraSlot_6 : extraSlot_6,
            SlotType.Extra_7 => v?.extraSlot_7 != null ? v.extraSlot_7 : extraSlot_7,
            SlotType.Extra_8 => v?.extraSlot_8 != null ? v.extraSlot_8 : extraSlot_8,
            SlotType.Extra_9 => v?.extraSlot_9 != null ? v.extraSlot_9 : extraSlot_9,
            SlotType.Extra_10 => v?.extraSlot_10 != null ? v.extraSlot_10 : extraSlot_10,
            _ => null
        };
        if (node == null && fallbackToRoot)
            return rootSlot != null ? rootSlot : transform;
        return node;
    }

    public Vector3 GetRootSlotOffset() => rootSlotOffset;

    // Visual-only overhead buff mark icons are disabled in headless mode.
    public Transform GetMarkSlotRoot() => null;

    public Transform GetMarkSlot(int slotIndex)
    {
        var v = _activedVariantGroup;
        return slotIndex switch
        {
            0 => v?.markSlot_1 != null ? v.markSlot_1 : markSlot_1,
            1 => v?.markSlot_2 != null ? v.markSlot_2 : markSlot_2,
            2 => v?.markSlot_3 != null ? v.markSlot_3 : markSlot_3,
            _ => null
        };
    }

    public Transform[] GetMarkSlotList() => new[] { GetMarkSlot(0), GetMarkSlot(1), GetMarkSlot(2) };

    public Transform GetSlotTransform(SlotType slotType) => GetSlotNode(slotType, fallbackToRoot: true);
    public Transform GetSlotTransform(int slotType) => GetSlotNode((SlotType)slotType, fallbackToRoot: true);
}

public static class CrossPlatformInputManager
{
    public static void ActiveRealButtonsAtFirstTime() { }
    public static void ClearButtonState() { }
    public static void ClearButtonState(string name) { }
    public static float GetAxis(string name) => 0f;
    public static float GetAxis(string name, bool raw) => 0f;
    public static int GetButtonState(string name) => 0;
    public static Vector3 GetRealMousePosition() => Vector3.zero;
    public static void RegisterRealAxisButton(string name, object key = null) { }
    public static void RegisterRealButton(string name, object key = null) { }
    public static void RegisterRealMouseButton(string name, int btn = 0) { }
    public static void RegisterVirtualButton(object btn) { }
    public static void RegisterVirtualJoystick(object joy) { }
    public static void SetNormalSupport(bool enable) { }
    public static void SetRealButtonActive(string name, bool active) { }
    public static void SetTouchScreenSupport(bool enable) { }
    public static void UnRegisterRealAxisButton(string name) { }
    public static void UnRegisterRealButton(string name) { }
    public static void UnRegisterRealMouseButton(string name) { }
    public static void UnRegisterVirtualButton(object btn) { }
    public static void UnRegisterVirtualJoystick(object joy) { }
    public static void Update() { }
}

public class InputManager : MonoSingleton<InputManager>
{
    public static void ActiveRealButtonsAtFirstTime() { }
    public static void ClearButtonState() { }
    public static void ClearButtonState(string name) { }
    public static float GetAxis(string name) => 0f;
    public static float GetAxis(string name, bool raw) => 0f;
    public static int GetButtonState(string name) => 0;
    public static Vector3 GetRealMousePosition() => Vector3.zero;
    public static void RegisterRealAxisButton(string name, object key = null) { }
    public static void RegisterRealButton(string name, object key = null) { }
    public static void RegisterRealMouseButton(string name, int btn = 0) { }
    public static void RegisterVirtualButton(object btn) { }
    public static void RegisterVirtualJoystick(object joy) { }
    public static void SetNormalSupport(bool enable) { }
    public static void SetRealButtonActive(string name, bool active) { }
    public static void SetTouchScreenSupport(bool enable) { }
    public static void UnRegisterRealAxisButton(string name) { }
    public static void UnRegisterRealButton(string name) { }
    public static void UnRegisterRealMouseButton(string name) { }
    public static void UnRegisterVirtualButton(object btn) { }
    public static void UnRegisterVirtualJoystick(object joy) { }
    public static void Update() { }

    public bool GetKey(KeyCode key) => false;
    public bool GetKeyDown(KeyCode key) => false;
    public Vector3 GetMousePosition() => Vector3.zero;
}

public class ClientManager : MonoSingleton<ClientManager>
{
    public string localLanguage { get; set; } = "en_US";
    public string voiceLanguage { get; set; } = "ja_JP";
    public bool isOpenGM { get; set; }
    public bool blockInputEnabled { get; set; }
    public Vector2Int currentWindowResolution { get; set; } = new(1920, 1080);

    public string GetPublicVersion() => "2.3.0";
    public string GetServerResourceVersion() => "2.3.0";
    public int GetMemoryType() => 0;
    public void SetFrameRate(int fps) { }
    public void EnableInputBlock() => blockInputEnabled = true;
    public void DisableInputBlock() => blockInputEnabled = false;
    public void OpenLoadingView(Action onOpen = null, float fadeIn = 0f, float fadeOut = 0f, string tip = null, int style = 0) => onOpen?.Invoke();
    public void CloseLoadingView(Action onClose = null, float fadeIn = 0f, float fadeOut = 0f, string tip = null, int style = 0) => onClose?.Invoke();
    public void UpdateLoadingView(float progress, string tip = null) { }
    public void OpenPerformanceMonitorView() { }
    public void ClosePerformanceMonitorView() { }
}

public class GameCameraStackManager : MonoSingleton<GameCameraStackManager>
{
    public enum CameraMode
    {
        None = 0,
        MainMaster = 1,
        MainSlave = 2,
        UIMaster = 3,
        UISlave = 4
    }

    public Camera mainCamera { get; set; }
    public Camera uiCamera { get; set; }
    public float overrideCameraRenderDistance { get; set; }

    protected override void Awake()
    {
        base.Awake();
        if (mainCamera == null)
        {
            var camGo = new GameObject("MainCamera");
            camGo.tag = "MainCamera";
            mainCamera = camGo.AddComponent<Camera>();
        }
        if (uiCamera == null)
        {
            var uiCamGo = new GameObject("UICamera");
            uiCamera = uiCamGo.AddComponent<Camera>();
        }
    }

    public void SetCameraMode(Camera camera, CameraMode mode) { }
    public void InsertCameraToCameraStack(Camera camera, int index, CameraMode mode) { }
    public void RemoveCameraFromCameraStack(Camera camera) { }
    public void DisableMainCameraBrainDefaultBlendSetting() { }
    public void SetMainCameraBrainDefaultBlendSetting(int style, float time) { }

    public void StopMainCameraBlackScreenTransition(float duration = 0f, Action onComplete = null)
        => onComplete?.Invoke();
}
