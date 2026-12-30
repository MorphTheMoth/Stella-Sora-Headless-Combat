using System;
using System.Collections.Generic;

namespace UnityEngine
{
    public enum AnimatorUpdateMode
    {
        Normal = 0,
        AnimatePhysics = 1,
        UnscaledTime = 2
    }

    public enum AnimatorCullingMode
    {
        AlwaysAnimate = 0,
        CullUpdateTransforms = 1,
        CullCompletely = 2
    }

    public class Motion : Object
    {
        public bool isLooping { get; set; }
    }

    public class AnimationEvent
    {
        public float floatParameter { get; set; }
        public int intParameter { get; set; }
        public string stringParameter { get; set; } = string.Empty;
        public string functionName { get; set; } = string.Empty;
    }

    public readonly struct StreamedCurveKey
    {
        public readonly uint CurveIndex;
        public readonly float C0;
        public readonly float C1;
        public readonly float C2;
        public readonly float C3;

        public StreamedCurveKey(uint curveIndex, float c0, float c1, float c2, float c3)
        {
            CurveIndex = curveIndex;
            C0 = c0;
            C1 = c1;
            C2 = c2;
            C3 = c3;
        }
    }

    public readonly struct StreamedClipFrame
    {
        public readonly float Time;
        public readonly StreamedCurveKey[] Keys;

        public StreamedClipFrame(float time, StreamedCurveKey[] keys)
        {
            Time = time;
            Keys = keys;
        }
    }

    public readonly struct TransformCurveBinding
    {
        public readonly uint PathHash;
        public readonly uint Attribute;
        public readonly int CurveOffset;

        public TransformCurveBinding(uint pathHash, uint attribute, int curveOffset)
        {
            PathHash = pathHash;
            Attribute = attribute;
            CurveOffset = curveOffset;
        }
    }

    public sealed class DenseClipData
    {
        public int FrameCount { get; set; }
        public int CurveCount { get; set; }
        public float SampleRate { get; set; }
        public float BeginTime { get; set; }
        public float[] SampleArray { get; set; } = Array.Empty<float>();
    }

    public class AnimationClip : Motion
    {
        public float length { get; set; }
        public AnimationEvent[] events { get; set; } = Array.Empty<AnimationEvent>();

        private TransformCurveBinding[] _transformBindings = Array.Empty<TransformCurveBinding>();
        private StreamedClipFrame[] _streamedFrames = Array.Empty<StreamedClipFrame>();
        private int _streamedCurveCount;
        private DenseClipData _denseClip;
        private float[] _constantData = Array.Empty<float>();

        public void SetTransformCurveData(
            TransformCurveBinding[] bindings,
            StreamedClipFrame[] streamedFrames,
            int streamedCurveCount,
            DenseClipData denseClip,
            float[] constantData)
        {
            _transformBindings = bindings ?? Array.Empty<TransformCurveBinding>();
            _streamedFrames = streamedFrames ?? Array.Empty<StreamedClipFrame>();
            _streamedCurveCount = streamedCurveCount;
            _denseClip = denseClip;
            _constantData = constantData ?? Array.Empty<float>();
        }

        public void SampleTransforms(Transform root, float time, Dictionary<uint, Transform> pathCache = null)
        {
            if (root == null || _transformBindings.Length == 0)
                return;

            float t = time;
            if (length > 0f)
            {
                if (isLooping)
                {
                    t %= length;
                    if (t < 0f) t += length;
                }
                else
                {
                    if (t < 0f) t = 0f;
                    else if (t > length) t = length;
                }
            }

            if (pathCache == null)
            {
                pathCache = new Dictionary<uint, Transform>();
                BuildPathCache(root, string.Empty, pathCache);
            }
            else if (pathCache.Count == 0)
            {
                BuildPathCache(root, string.Empty, pathCache);
            }

            for (int i = 0; i < _transformBindings.Length; i++)
            {
                var binding = _transformBindings[i];
                if (!pathCache.TryGetValue(binding.PathHash, out var target) || target == null)
                    continue;

                int c = binding.CurveOffset;
                switch (binding.Attribute)
                {
                    case 1: // m_LocalPosition (x, y, z)
                        target.localPosition = new Vector3(
                            EvaluateCurve(c, t),
                            EvaluateCurve(c + 1, t),
                            EvaluateCurve(c + 2, t));
                        break;
                    case 2: // m_LocalRotation (x, y, z, w)
                        target.localRotation = new Quaternion(
                            EvaluateCurve(c, t),
                            EvaluateCurve(c + 1, t),
                            EvaluateCurve(c + 2, t),
                            EvaluateCurve(c + 3, t));
                        break;
                    case 3: // m_LocalScale (x, y, z)
                        target.localScale = new Vector3(
                            EvaluateCurve(c, t),
                            EvaluateCurve(c + 1, t),
                            EvaluateCurve(c + 2, t));
                        break;
                    case 4: // localEulerAnglesRaw (x, y, z)
                        target.localEulerAngles = new Vector3(
                            EvaluateCurve(c, t),
                            EvaluateCurve(c + 1, t),
                            EvaluateCurve(c + 2, t));
                        break;
                }
            }
        }

        private float EvaluateCurve(int curveIndex, float time)
        {
            if (curveIndex < 0) return 0f;
            if (curveIndex < _streamedCurveCount)
            {
                uint targetIdx = (uint)curveIndex;
                for (int i = _streamedFrames.Length - 1; i >= 0; i--)
                {
                    var frame = _streamedFrames[i];
                    if (frame.Time > time) continue;
                    var keys = frame.Keys;
                    for (int k = 0; k < keys.Length; k++)
                    {
                        var key = keys[k];
                        if (key.CurveIndex != targetIdx) continue;
                        if (frame.Time < -1e30f)
                            return key.C3;
                        float dt = time - frame.Time;
                        return ((key.C0 * dt + key.C1) * dt + key.C2) * dt + key.C3;
                    }
                }
                return 0f;
            }

            int denseIndex = curveIndex - _streamedCurveCount;
            if (_denseClip != null && denseIndex < _denseClip.CurveCount)
            {
                int fc = _denseClip.FrameCount;
                int cc = _denseClip.CurveCount;
                if (fc <= 0 || cc <= 0 || _denseClip.SampleArray.Length < fc * cc)
                    return 0f;
                float fPos = (time - _denseClip.BeginTime) * _denseClip.SampleRate;
                if (fPos <= 0f)
                    return _denseClip.SampleArray[denseIndex];
                int f0 = (int)fPos;
                if (f0 >= fc - 1)
                    return _denseClip.SampleArray[(fc - 1) * cc + denseIndex];
                float frac = fPos - f0;
                float v0 = _denseClip.SampleArray[f0 * cc + denseIndex];
                float v1 = _denseClip.SampleArray[(f0 + 1) * cc + denseIndex];
                return v0 + (v1 - v0) * frac;
            }

            int constIndex = denseIndex - (_denseClip?.CurveCount ?? 0);
            if (constIndex >= 0 && constIndex < _constantData.Length)
                return _constantData[constIndex];

            return 0f;
        }

        private static void BuildPathCache(Transform tr, string relPath, Dictionary<uint, Transform> cache)
        {
            uint hash = relPath.Length == 0 ? 0u : unchecked((uint)Animator.StringToHash(relPath));
            cache[hash] = tr;
            int n = tr.childCount;
            for (int i = 0; i < n; i++)
            {
                var child = tr.GetChild(i);
                if (child == null) continue;
                string childName = child.gameObject != null ? child.gameObject.name : child.name;
                string nextPath = relPath.Length == 0 ? childName : relPath + "/" + childName;
                BuildPathCache(child, nextPath, cache);
            }
        }
    }

    public class RuntimeAnimatorController : Object
    {
        public AnimationClip[] animationClips { get; set; } = Array.Empty<AnimationClip>();
    }

    public class AnimatorOverrideController : RuntimeAnimatorController
    {
        internal readonly List<KeyValuePair<AnimationClip, AnimationClip>> Overrides = new();

        public void GetOverrides(List<KeyValuePair<AnimationClip, AnimationClip>> overrides)
        {
            overrides.Clear();
            overrides.AddRange(Overrides);
        }

        public void ApplyOverrides(IList<KeyValuePair<AnimationClip, AnimationClip>> overrides)
        {
            Overrides.Clear();
            if (overrides != null)
                Overrides.AddRange(overrides);
        }
    }

    public struct AnimatorStateInfo
    {
        internal int _shortNameHash;
        internal float _length;
        internal float _normalizedTime;

        public int shortNameHash => _shortNameHash;
        public float length => _length;
        public float normalizedTime => _normalizedTime;
        public bool IsName(string name) => _shortNameHash == Animator.StringToHash(name);
    }

    public sealed class AvatarMask : Object { }

    public class Animator : Behaviour
    {
        public RuntimeAnimatorController runtimeAnimatorController { get; set; }
        public float speed { get; set; } = 1f;
        public bool applyRootMotion { get; set; }
        public AnimatorCullingMode cullingMode { get; set; }
        public AnimatorUpdateMode updateMode { get; set; }
        public int CurrentStateHash { get; set; }

        public static int StringToHash(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            // Must equal Unity's Animator.StringToHash (CRC32 of the UTF-8 bytes): game tables store
            // pre-hashed tags (e.g. HitDamage.DamageTag) that scripts compare against StringToHash(...).
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(name))
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return unchecked((int)~crc);
        }

        public AnimatorStateInfo GetCurrentAnimatorStateInfo(int layerIndex)
            => new AnimatorStateInfo { _shortNameHash = CurrentStateHash };

        public void Play(int stateNameHash, int layer = -1, float normalizedTime = float.NegativeInfinity)
            => CurrentStateHash = stateNameHash;

        public void Play(string stateName) => CurrentStateHash = StringToHash(stateName);
        public void Play(string stateName, int layer, float normalizedTime) => CurrentStateHash = StringToHash(stateName);
        public void CrossFade(string stateName, float normalizedTransitionDuration) => CurrentStateHash = StringToHash(stateName);
        public void CrossFadeInFixedTime(string stateName, float fixedTransitionDuration, int layer = -1) => CurrentStateHash = StringToHash(stateName);
        public bool HasState(int layerIndex, int stateID) => true;
        public void Rebind() { }
        public void SetFloat(int id, float value) { }
        public void Update(float deltaTime) { }
    }

    public class StateMachineBehaviour : ScriptableObject { }
}

namespace UnityEngine.Animations
{
    public struct AnimatorControllerPlayable
    {
        internal int _stateHash;
        public AnimatorControllerPlayable(int stateHash) => _stateHash = stateHash;
        public AnimatorStateInfo GetCurrentAnimatorStateInfo(int layerIndex)
            => new AnimatorStateInfo { _shortNameHash = _stateHash };
        public void SetLayerWeight(int layerIndex, float weight) { }
    }

    public struct AnimationLayerMixerPlayable { }
}
