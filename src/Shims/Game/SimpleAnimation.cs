using System;
using System.Collections.Generic;
using UnityEngine;

public class SimpleAnimation : MonoBehaviour
{
    public interface State
    {
        bool enabled { get; set; }
        bool isValid { get; }
        float time { get; set; }
        float normalizedTime { get; set; }
        float speed { get; set; }
        string name { get; set; }
        float weight { get; set; }
        float length { get; }
        AnimationClip clip { get; }
        WrapMode wrapMode { get; set; }
        bool isLooping { get; set; }
    }

    [Serializable]
    public class EditorState
    {
        public AnimationClip clip;
        public string name;
        public bool defaultState;
    }

    private sealed class StateImpl : State
    {
        public bool enabled { get; set; }
        public bool isValid => clip != null;
        public float time { get; set; }
        public float normalizedTime
        {
            get => length > 0f ? time / length : 0f;
            set => time = value * length;
        }
        public float speed { get; set; } = 1f;
        public string name { get; set; }
        public float weight { get; set; } = 1f;
        public float length => clip != null ? clip.length : 0f;
        public AnimationClip clip { get; set; }
        public WrapMode wrapMode { get; set; }
        public bool isLooping { get; set; }
    }

    private readonly Dictionary<string, StateImpl> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Transform> _pathCache = new();
    private StateImpl _activeState;
    private Action _onDone;

    protected bool m_PlayAutomatically;
    protected bool m_DisableOnDone;
    protected bool m_AnimatePhysics;
    protected AnimatorCullingMode m_CullingMode;
    protected WrapMode m_WrapMode;
    protected AnimationClip m_Clip;
    private EditorState[] m_States;
    protected bool m_Initialized;
    protected bool m_IsPlaying;
    protected Animator m_Animator;

    public Animator animator => m_Animator ??= GetComponent<Animator>();
    public bool animatePhysics { get => m_AnimatePhysics; set => m_AnimatePhysics = value; }
    public AnimatorCullingMode cullingMode { get => m_CullingMode; set => m_CullingMode = value; }
    public bool isPlaying => m_IsPlaying;
    public bool playAutomatically { get => m_PlayAutomatically; set => m_PlayAutomatically = value; }
    public bool disableOnDone { get => m_DisableOnDone; set => m_DisableOnDone = value; }
    public AnimationClip clip { get => m_Clip; set => m_Clip = value; }
    public WrapMode wrapMode { get => m_WrapMode; set => m_WrapMode = value; }
    public Action onDone { get => _onDone; set => _onDone = value; }
    public bool isInitialized => m_Initialized;

    public State this[string name] => GetState(name);

    protected virtual void Awake()
    {
        // Cloned prefabs copy m_Initialized/m_IsPlaying; reset cleanly for each instance.
        m_Initialized = false;
        m_IsPlaying = false;
        _activeState = null;
        _states.Clear();
        _pathCache.Clear();
        Initialize();
        if (m_PlayAutomatically)
            Play();
    }

    protected virtual void OnEnable()
    {
        Initialize();
        if (m_PlayAutomatically && !m_IsPlaying)
            Play();
    }

    protected virtual void OnDisable()
    {
        Stop();
    }

    public void Initialize()
    {
        if (m_Initialized) return;
        m_Initialized = true;
        _states.Clear();
        if (m_States != null && m_States.Length > 0)
        {
            foreach (var es in m_States)
            {
                if (es == null || string.IsNullOrEmpty(es.name) || es.clip == null) continue;
                RegisterState(es.clip, es.name);
            }
        }
        if (!_states.ContainsKey("Default") && m_Clip != null)
            RegisterState(m_Clip, "Default");
    }

    private StateImpl RegisterState(AnimationClip c, string stateName)
    {
        var st = new StateImpl
        {
            clip = c,
            name = stateName,
            wrapMode = m_WrapMode,
            isLooping = c != null && (c.isLooping || m_WrapMode == WrapMode.Loop),
            speed = 1f,
            weight = 1f
        };
        _states[stateName] = st;
        return st;
    }

    public State GetState(string stateName)
    {
        Initialize();
        if (string.IsNullOrEmpty(stateName)) return null;
        return _states.TryGetValue(stateName, out var st) ? st : null;
    }

    public IEnumerable<State> GetStates()
    {
        Initialize();
        return _states.Values;
    }

    public void AddClip(AnimationClip c, string newName) => AddState(c, newName);

    public void AddState(AnimationClip c, string stateName)
    {
        Initialize();
        if (c == null || string.IsNullOrEmpty(stateName)) return;
        RegisterState(c, stateName);
    }

    public void RemoveState(string stateName)
    {
        if (string.IsNullOrEmpty(stateName)) return;
        if (_activeState != null && string.Equals(_activeState.name, stateName, StringComparison.Ordinal))
            Stop();
        _states.Remove(stateName);
    }

    public void RemoveClip(AnimationClip c)
    {
        if (c == null) return;
        var toRemove = new List<string>();
        foreach (var kv in _states)
            if (ReferenceEquals(kv.Value.clip, c))
                toRemove.Add(kv.Key);
        foreach (var k in toRemove)
            RemoveState(k);
    }

    public int GetClipCount()
    {
        Initialize();
        return _states.Count;
    }

    public void GetAnimationClips(List<AnimationClip> results)
    {
        if (results == null) return;
        Initialize();
        foreach (var st in _states.Values)
            if (st.clip != null)
                results.Add(st.clip);
    }

    public bool IsPlaying(string stateName)
        => m_IsPlaying && _activeState != null && string.Equals(_activeState.name, stateName, StringComparison.Ordinal);

    public bool Play() => Play("Default");

    public bool Play(string stateName)
    {
        Initialize();
        if (string.IsNullOrEmpty(stateName) || !_states.TryGetValue(stateName, out var st) || st.clip == null)
            return false;
        if (_activeState != null && !ReferenceEquals(_activeState, st))
            _activeState.enabled = false;
        st.time = 0f;
        st.enabled = true;
        _activeState = st;
        m_IsPlaying = true;
        Sample();
        return true;
    }

    public void CrossFade(string stateName, float fadeLength) => Play(stateName);

    public void Stop()
    {
        if (_activeState != null)
        {
            _activeState.enabled = false;
            _activeState = null;
        }
        m_IsPlaying = false;
    }

    public void Stop(string stateName)
    {
        if (_activeState != null && string.Equals(_activeState.name, stateName, StringComparison.Ordinal))
            Stop();
    }

    public void Rewind()
    {
        if (_activeState != null)
            _activeState.time = 0f;
    }

    public void Rewind(string stateName)
    {
        if (!string.IsNullOrEmpty(stateName) && _states.TryGetValue(stateName, out var st))
            st.time = 0f;
    }

    public void Sample()
    {
        if (_activeState?.clip == null) return;
        _activeState.clip.SampleTransforms(transform, _activeState.time, _pathCache);
    }

    protected virtual void Update()
    {
        if (!m_IsPlaying || _activeState?.clip == null)
            return;

        float len = _activeState.clip.length;
        _activeState.time += Time.deltaTime * _activeState.speed;

        bool loop = _activeState.isLooping || _activeState.clip.isLooping || m_WrapMode == WrapMode.Loop;
        if (len > 0f && _activeState.time >= len)
        {
            if (loop)
            {
                _activeState.time %= len;
                Sample();
            }
            else
            {
                _activeState.time = len;
                Sample();
                m_IsPlaying = false;
                _activeState.enabled = false;
                var done = _onDone;
                done?.Invoke();
                if (m_DisableOnDone && gameObject != null)
                    gameObject.SetActive(false);
            }
        }
        else
        {
            Sample();
        }
    }
}
