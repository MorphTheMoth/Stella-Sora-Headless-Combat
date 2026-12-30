using System;
using System.Collections.Generic;

namespace UnityEngine
{
    public enum WeightedMode
    {
        None = 0,
        In = 1,
        Out = 2,
        Both = 3
    }

    [Serializable]
    public struct Keyframe
    {
        private float m_Time;
        private float m_Value;
        private float m_InTangent;
        private float m_OutTangent;
        private int m_WeightedMode;
        private float m_InWeight;
        private float m_OutWeight;

        public Keyframe(float time, float value)
        {
            m_Time = time;
            m_Value = value;
            m_InTangent = 0f;
            m_OutTangent = 0f;
            m_WeightedMode = 0;
            m_InWeight = 0f;
            m_OutWeight = 0f;
        }

        public Keyframe(float time, float value, float inTangent, float outTangent)
        {
            m_Time = time;
            m_Value = value;
            m_InTangent = inTangent;
            m_OutTangent = outTangent;
            m_WeightedMode = 0;
            m_InWeight = 0f;
            m_OutWeight = 0f;
        }

        public Keyframe(float time, float value, float inTangent, float outTangent, float inWeight, float outWeight)
        {
            m_Time = time;
            m_Value = value;
            m_InTangent = inTangent;
            m_OutTangent = outTangent;
            m_WeightedMode = (int)WeightedMode.Both;
            m_InWeight = inWeight;
            m_OutWeight = outWeight;
        }

        public float time { get => m_Time; set => m_Time = value; }
        public float value { get => m_Value; set => m_Value = value; }
        public float inTangent { get => m_InTangent; set => m_InTangent = value; }
        public float outTangent { get => m_OutTangent; set => m_OutTangent = value; }
        public float inWeight { get => m_InWeight; set => m_InWeight = value; }
        public float outWeight { get => m_OutWeight; set => m_OutWeight = value; }
        public WeightedMode weightedMode { get => (WeightedMode)m_WeightedMode; set => m_WeightedMode = (int)value; }
        public int tangentMode { get; set; }
    }

    [Serializable]
    public class AnimationCurve : IEquatable<AnimationCurve>
    {
        private readonly List<Keyframe> _keys = new();
        private WrapMode _preWrapMode = WrapMode.ClampForever;
        private WrapMode _postWrapMode = WrapMode.ClampForever;

        public AnimationCurve() { }

        public AnimationCurve(params Keyframe[] keys)
        {
            if (keys != null)
            {
                _keys.AddRange(keys);
                SortKeys();
            }
        }

        public Keyframe[] keys
        {
            get => _keys.ToArray();
            set
            {
                _keys.Clear();
                if (value != null)
                {
                    _keys.AddRange(value);
                    SortKeys();
                }
            }
        }

        public Keyframe this[int index] => _keys[index];
        public int length => _keys.Count;
        public WrapMode preWrapMode { get => _preWrapMode; set => _preWrapMode = value; }
        public WrapMode postWrapMode { get => _postWrapMode; set => _postWrapMode = value; }

        public static AnimationCurve Constant(float timeStart, float timeEnd, float value)
            => new(new Keyframe(timeStart, value, 0f, 0f), new Keyframe(timeEnd, value, 0f, 0f));

        public static AnimationCurve Linear(float timeStart, float valueStart, float timeEnd, float valueEnd)
        {
            float dt = timeEnd - timeStart;
            float slope = MathF.Abs(dt) > 1e-8f ? (valueEnd - valueStart) / dt : 0f;
            return new(new Keyframe(timeStart, valueStart, 0f, slope), new Keyframe(timeEnd, valueEnd, slope, 0f));
        }

        public static AnimationCurve EaseInOut(float timeStart, float valueStart, float timeEnd, float valueEnd)
            => new(new Keyframe(timeStart, valueStart, 0f, 0f), new Keyframe(timeEnd, valueEnd, 0f, 0f));

        public int AddKey(float time, float value) => AddKey(new Keyframe(time, value));

        public int AddKey(Keyframe key)
        {
            for (int i = 0; i < _keys.Count; i++)
            {
                if (MathF.Abs(_keys[i].time - key.time) <= 1e-7f)
                    return -1;
                if (_keys[i].time > key.time)
                {
                    _keys.Insert(i, key);
                    return i;
                }
            }
            _keys.Add(key);
            return _keys.Count - 1;
        }

        public int MoveKey(int index, Keyframe key)
        {
            _keys.RemoveAt(index);
            int idx = AddKey(key);
            if (idx < 0)
            {
                _keys.Insert(Math.Clamp(index, 0, _keys.Count), key);
                SortKeys();
                return _keys.FindIndex(k => k.time == key.time && k.value == key.value);
            }
            return idx;
        }

        public void RemoveKey(int index) => _keys.RemoveAt(index);
        public void ClearKeys() => _keys.Clear();

        public void CopyFrom(AnimationCurve other)
        {
            if (other == null) return;
            _keys.Clear();
            _keys.AddRange(other._keys);
            _preWrapMode = other._preWrapMode;
            _postWrapMode = other._postWrapMode;
        }

        public float Evaluate(float time)
        {
            int count = _keys.Count;
            if (count == 0) return 0f;
            if (count == 1) return _keys[0].value;

            float t0 = _keys[0].time;
            float tN = _keys[count - 1].time;
            float span = tN - t0;

            if (time < t0)
            {
                if (_preWrapMode == WrapMode.Loop && span > 0f)
                    time = t0 + Mathf.Repeat(time - t0, span);
                else if (_preWrapMode == WrapMode.PingPong && span > 0f)
                    time = t0 + PingPong(time - t0, span);
                else
                    return _keys[0].value;
            }
            else if (time > tN)
            {
                if (_postWrapMode == WrapMode.Loop && span > 0f)
                    time = t0 + Mathf.Repeat(time - t0, span);
                else if (_postWrapMode == WrapMode.PingPong && span > 0f)
                    time = t0 + PingPong(time - t0, span);
                else
                    return _keys[count - 1].value;
            }

            for (int i = 0; i < count - 1; i++)
            {
                var k0 = _keys[i];
                var k1 = _keys[i + 1];
                if (time >= k0.time && time <= k1.time)
                {
                    if (float.IsInfinity(k0.outTangent) || float.IsInfinity(k1.inTangent))
                        return k0.value;

                    float dt = k1.time - k0.time;
                    if (dt <= 1e-8f)
                        return k0.value;

                    float t = (time - k0.time) / dt;
                    float t2 = t * t;
                    float t3 = t2 * t;
                    return (2f * t3 - 3f * t2 + 1f) * k0.value
                         + (t3 - 2f * t2 + t) * k0.outTangent * dt
                         + (-2f * t3 + 3f * t2) * k1.value
                         + (t3 - t2) * k1.inTangent * dt;
                }
            }

            return _keys[count - 1].value;
        }

        private static float PingPong(float t, float length)
        {
            t = Mathf.Repeat(t, length * 2f);
            return length - MathF.Abs(t - length);
        }

        private void SortKeys() => _keys.Sort((a, b) => a.time.CompareTo(b.time));

        public bool Equals(AnimationCurve other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (_preWrapMode != other._preWrapMode || _postWrapMode != other._postWrapMode || _keys.Count != other._keys.Count)
                return false;
            for (int i = 0; i < _keys.Count; i++)
            {
                var a = _keys[i];
                var b = other._keys[i];
                if (a.time != b.time || a.value != b.value || a.inTangent != b.inTangent || a.outTangent != b.outTangent)
                    return false;
            }
            return true;
        }

        public override bool Equals(object o) => Equals(o as AnimationCurve);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(_preWrapMode);
            hc.Add(_postWrapMode);
            hc.Add(_keys.Count);
            return hc.ToHashCode();
        }
    }
}
