using System;
using System.Collections.Generic;
using UnityEngine;

public class RendererMaterialPropertyBlockGroupComponent : MonoBehaviour
{
    public List<Renderer> rendererGroup { get; protected set; } = new();
    protected MaterialPropertyBlock _mpb;

    public MaterialPropertyBlock mpb => _mpb ??= new MaterialPropertyBlock();

    public void InitRendererGroup(bool includeInactive = false)
    {
        rendererGroup ??= new List<Renderer>();
    }

    public void ReleaseRendererGroup()
    {
        rendererGroup?.Clear();
    }

    public void EachRenderer(Action<Renderer> callback) { }

    public void ClearMaterialPropertyBlock() { }

    protected virtual void OnDestroy()
    {
        ReleaseRendererGroup();
    }
}

public class RendererMaterialStack
{
    public const int kMaterialID_Invalid = 0;
    public const int kMaterialID_Origin = -1;
    public const int kMaterialID_Shared = -2;

    protected Renderer _renderer;

    public RendererMaterialStack() { }

    public RendererMaterialStack(Renderer renderer)
    {
        _renderer = renderer;
    }

    public Renderer renderer => _renderer;
    public Material[] sharedMaterials => Array.Empty<Material>();
    public Material[] originMaterials => Array.Empty<Material>();
    public Material[] materials => Array.Empty<Material>();
    public int materialCount => 0;
    public int stackCount => 0;
    public int currentMaterialID => kMaterialID_Origin;

    public void Init(Renderer renderer)
    {
        _renderer = renderer;
    }

    public Material[] CreateMaterial(Material material, bool overrideMode = false, string[] overrideKeywords = null)
        => Array.Empty<Material>();

    public static void DestroyMaterials(Material[] materials) { }
}

public class RendererMaterialStackComponent : RendererMaterialPropertyBlockGroupComponent
{
    public enum StencilMode
    {
        Off = 0,
        Replace = 1,
        Greater = 2,
        GreaterEqual = 3,
        Less = 4,
        LessEqual = 5,
        Equal = 6,
        NotEqual = 7
    }

    public List<RendererMaterialStack> rendererMaterialStacks { get; protected set; } = new();
    public int stackCount => rendererMaterialStacks?.Count ?? 0;
    public int currentMaterialID => RendererMaterialStack.kMaterialID_Origin;

    public void InitRendererMaterialStacks(
        bool includeInactive = false,
        bool includeMeshRenderer = true,
        bool includeSkinnedMeshRenderer = true,
        bool includeParticleSystemRenderer = true,
        bool includeLineRenderer = false,
        bool includeTrailRenderer = false)
    {
        rendererMaterialStacks ??= new List<RendererMaterialStack>();
    }

    public void ReleaseRendererMaterialStacks(bool destroyOriginMaterials = false)
    {
        rendererMaterialStacks?.Clear();
    }

    public static RendererMaterialStackComponent Setup(
        GameObject gameObject,
        bool includeInactive = false,
        bool includeMeshRenderer = true,
        bool includeSkinnedMeshRenderer = true,
        bool includeParticleSystemRenderer = true,
        bool includeLineRenderer = false,
        bool includeTrailRenderer = false)
    {
        if (gameObject == null)
            return null;
        if (!gameObject.TryGetComponent<RendererMaterialStackComponent>(out var comp))
            comp = gameObject.AddComponent<RendererMaterialStackComponent>();
        comp.InitRendererMaterialStacks(
            includeInactive,
            includeMeshRenderer,
            includeSkinnedMeshRenderer,
            includeParticleSystemRenderer,
            includeLineRenderer,
            includeTrailRenderer);
        return comp;
    }

    public RendererMaterialStack GetRendererMaterialStack(Renderer renderer) => null;
    public RendererMaterialStack GetRendererMaterialStack(GameObject gameobject) => null;
    public RendererMaterialStack AddRendererMaterialStack(Renderer renderer) => null;
    public Bounds GetRendererEncapsulateBounds() => default;
}

public class AfterImageEffectComponent : MonoBehaviour
{
    public bool disableEffect;
    public AfterImageEffectComponentGroup owner { get; set; }

    public void DisableEffect() => disableEffect = true;
    public void EnableEffect() => disableEffect = false;
    public void ClearAfterImage() { }
}

public class AfterImageEffectComponentGroup : MonoBehaviour
{
    [Serializable]
    public class AfterImageEffectComponentSetting
    {
        public string name;
        public float sampleInterval;
        public float minSampleDistance;
        public int afterImageCount;
        public Material afterImageMaterial;
        public Gradient tintGradient;
    }

    public bool independentUpdate;
    public string tintPropertyName;
    public string normalizedTimePropertyName;
    public AfterImageEffectComponentSetting[] settings;
    protected AfterImageEffectComponent[] _components = Array.Empty<AfterImageEffectComponent>();

    public AfterImageEffectComponentSetting activedAfterImageSetting { get; protected set; }
    public float effectTimeScale { get; set; } = 1f;

    public AfterImageEffectComponent[] GetAfterImageEffectComponents()
        => _components ??= Array.Empty<AfterImageEffectComponent>();

    public AfterImageEffectComponent GetAfterImageEffectComponent(GameObject gameobject) => null;

    public void UpdateMaterialPropertyName(string tintPropertyName, string normalizedTimePropertyName = "_NormalizedTime")
    {
        this.tintPropertyName = tintPropertyName;
        if (normalizedTimePropertyName != null)
            this.normalizedTimePropertyName = normalizedTimePropertyName;
    }

    public void EnableAfterImageEffect(string settingName) { }

    public void EnableAfterImageEffect(AfterImageEffectComponentSetting setting)
    {
        activedAfterImageSetting = setting;
    }

    public void DisableAfterImageEffect()
    {
        activedAfterImageSetting = null;
    }

    public void SetupAfterImageEffectComponents()
    {
        _components ??= Array.Empty<AfterImageEffectComponent>();
    }

    public static AfterImageEffectComponentGroup Setup(GameObject go)
    {
        if (go == null)
            return null;
        if (!go.TryGetComponent<AfterImageEffectComponentGroup>(out var comp))
            comp = go.AddComponent<AfterImageEffectComponentGroup>();
        comp.SetupAfterImageEffectComponents();
        return comp;
    }
}
