using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine.SceneManagement;

namespace UnityEngine
{
    public class GameObject : Object
    {
        private readonly List<Component> _components = new();
        private readonly Transform _transform;
        private bool _activeSelf = true;
        private int _layer;
        private string _tag = "Untagged";
        internal Scene _scene;

        public GameObject() : this(string.Empty) { }

        public GameObject(string name)
        {
            this.name = name ?? string.Empty;
            _transform = new Transform();
            _transform.Attach(this, _transform);
            _components.Add(_transform);
            _scene = SceneManager.ActiveSceneInternal;
            _scene.RegisterRootInternal(this);
        }

        public GameObject(string name, params Type[] components) : this(name)
        {
            if (components != null)
            {
                foreach (var c in components)
                    AddComponent(c);
            }
        }

        public Transform transform => _transform;

        // Asset templates are usable by Instantiate, but are not scene objects.
        public void ExcludeFromScene()
        {
            _scene.UnregisterRootInternal(this);
            AllLiveObjects.Remove(this);
            foreach (var component in _components)
                AllLiveObjects.Remove(component);
        }
        public GameObject gameObject => this;
        public Scene scene => _scene;
        public bool activeSelf => _activeSelf;

        public bool activeInHierarchy
        {
            get
            {
                if (!_activeSelf || _destroyed) return false;
                var p = _transform.parent;
                while (p != null)
                {
                    if (!p.gameObject._activeSelf || p.gameObject._destroyed) return false;
                    p = p.parent;
                }
                return true;
            }
        }

        public int layer
        {
            get => _layer;
            set => _layer = value;
        }

        public string tag
        {
            get => _tag;
            set => _tag = value ?? "Untagged";
        }

        public bool CompareTag(string t) => string.Equals(_tag, t, StringComparison.Ordinal);

        public void SetActive(bool value) => SetActiveInternal(value, fireLifecycle: true);

        public void SetActiveInternal(bool value, bool fireLifecycle)
        {
            if (_activeSelf == value) return;
            bool wasInHierarchy = activeInHierarchy;
            _activeSelf = value;
            bool nowInHierarchy = activeInHierarchy;
            if (!fireLifecycle || wasInHierarchy == nowInHierarchy) return;

            if (nowInHierarchy)
                AwakeAndEnableTree();
            else
                DisableTree();
        }

        public void AwakeAndEnableTree()
        {
            var snapshot = _components.ToArray();
            foreach (var c in snapshot)
            {
                if (c is Behaviour b && !b._destroyed)
                {
                    b.EnsureAwake();
                    if (b.enabled) b.EnsureEnable();
                }
            }
            for (int i = 0; i < _transform.childCount; i++)
            {
                var child = _transform.GetChild(i).gameObject;
                if (child.activeSelf)
                    child.AwakeAndEnableTree();
            }
        }

        private void DisableTree()
        {
            var snapshot = _components.ToArray();
            foreach (var c in snapshot)
            {
                if (c is Behaviour b && !b._destroyed)
                    b.EnsureDisable();
            }
            for (int i = 0; i < _transform.childCount; i++)
            {
                _transform.GetChild(i).gameObject.DisableTree();
            }
        }

        public T AddComponent<T>() where T : Component => (T)AddComponent(typeof(T));

        public Component AddComponent(Type componentType) => AddComponentInternal(componentType, fireLifecycle: true);

        internal Component AddComponentInternal(Type componentType, bool fireLifecycle)
        {
            if (componentType == null) return null;
            var comp = (Component)Activator.CreateInstance(componentType, nonPublic: true);
            comp.Attach(this, _transform);
            _components.Add(comp);

            if (fireLifecycle && comp is Behaviour b && activeInHierarchy)
            {
                b.EnsureAwake();
                if (b.enabled) b.EnsureEnable();
            }
            return comp;
        }

        internal void RemoveComponentInternal(Component c) => _components.Remove(c);
        internal List<Component> GetAllComponentsInternal() => _components;

        public void AddComponentInstance(Component comp)
        {
            if (comp == null) return;
            comp.Attach(this, _transform);
            if (!_components.Contains(comp))
                _components.Add(comp);
        }

        public T GetComponent<T>() => (T)(object)GetComponent(typeof(T));

        public Component GetComponent(Type type)
        {
            if (type == null) return null;
            for (int i = 0; i < _components.Count; i++)
            {
                var c = _components[i];
                if (!c._destroyed && type.IsInstanceOfType(c))
                    return c;
            }
            return null;
        }

        public Component GetComponent(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            for (int i = 0; i < _components.Count; i++)
            {
                var c = _components[i];
                if (!c._destroyed && (c.GetType().Name == typeName || c.GetType().FullName == typeName))
                    return c;
            }
            return null;
        }

        public bool TryGetComponent<T>(out T component)
        {
            object found = GetComponent(typeof(T));
            if (found is T t)
            {
                component = t;
                return true;
            }
            component = default;
            return false;
        }

        public T[] GetComponents<T>()
        {
            var res = new List<T>();
            foreach (var c in _components)
                if (!c._destroyed && c is T t) res.Add(t);
            return res.ToArray();
        }

        public T GetComponentInChildren<T>() => GetComponentInChildren<T>(false);

        public T GetComponentInChildren<T>(bool includeInactive)
        {
            var self = GetComponent<T>();
            if (self != null) return self;
            for (int i = 0; i < _transform.childCount; i++)
            {
                var childGo = _transform.GetChild(i).gameObject;
                if (!includeInactive && !childGo.activeSelf) continue;
                var found = childGo.GetComponentInChildren<T>(includeInactive);
                if (found != null) return found;
            }
            return default;
        }

        public T[] GetComponentsInChildren<T>() => GetComponentsInChildren<T>(false);

        public T[] GetComponentsInChildren<T>(bool includeInactive)
        {
            var res = new List<T>();
            CollectComponentsInChildren(this, includeInactive, res);
            return res.ToArray();
        }

        private static void CollectComponentsInChildren<T>(GameObject go, bool includeInactive, List<T> res)
        {
            if (!includeInactive && !go.activeSelf) return;
            foreach (var c in go._components)
                if (!c._destroyed && c is T t) res.Add(t);
            for (int i = 0; i < go._transform.childCount; i++)
                CollectComponentsInChildren(go._transform.GetChild(i).gameObject, includeInactive, res);
        }

        public T GetComponentInParent<T>() => GetComponentInParent<T>(false);

        public T GetComponentInParent<T>(bool includeInactive)
        {
            var cur = this;
            while (cur != null)
            {
                if (includeInactive || cur.activeSelf)
                {
                    var found = cur.GetComponent<T>();
                    if (found != null) return found;
                }
                cur = cur._transform.parent?.gameObject;
            }
            return default;
        }

        internal void DestroyInternal()
        {
            for (int i = _transform.childCount - 1; i >= 0; i--)
                _transform.GetChild(i).gameObject.DestroyInternal();

            if (_transform.parent != null)
                _transform.SetParent(null, worldPositionStays: false);

            var snapshot = _components.ToArray();
            foreach (var c in snapshot)
            {
                if (c is Behaviour b) b.EnsureDisable();
                c.InvokeLifecycle("OnDestroy");
                c._destroyed = true;
                AllLiveObjects.Remove(c);
            }
            _components.Clear();
            _destroyed = true;
            _scene.UnregisterRootInternal(this);
            AllLiveObjects.Remove(this);
        }

        public static GameObject Find(string name)
        {
            foreach (var o in AllLiveObjects)
                if (!o._destroyed && o is GameObject g && g.activeInHierarchy && g.name == name)
                    return g;
            return null;
        }

        public static GameObject[] FindGameObjectsWithTag(string tag)
        {
            var list = new List<GameObject>();
            foreach (var o in AllLiveObjects)
                if (!o._destroyed && o is GameObject g && g.activeInHierarchy && g.CompareTag(tag))
                    list.Add(g);
            return list.ToArray();
        }

        public static GameObject CreatePrimitive(PrimitiveType type) => new GameObject(type.ToString());
    }

    public class Component : Object
    {
        private GameObject _gameObject;
        private Transform _transform;

        internal void Attach(GameObject go, Transform tr)
        {
            _gameObject = go;
            _transform = tr;
        }

        public GameObject gameObject => _gameObject;
        public Transform transform => _transform;
        public string tag => _gameObject?.tag ?? "Untagged";

        public T GetComponent<T>() => _gameObject != null ? _gameObject.GetComponent<T>() : default;
        public Component GetComponent(Type type) => _gameObject?.GetComponent(type);
        public Component GetComponent(string typeName) => _gameObject?.GetComponent(typeName);

        public bool TryGetComponent<T>(out T component)
        {
            if (_gameObject != null) return _gameObject.TryGetComponent(out component);
            component = default;
            return false;
        }

        public T[] GetComponents<T>() => _gameObject != null ? _gameObject.GetComponents<T>() : Array.Empty<T>();
        public T GetComponentInChildren<T>() => _gameObject != null ? _gameObject.GetComponentInChildren<T>() : default;
        public T GetComponentInChildren<T>(bool includeInactive) => _gameObject != null ? _gameObject.GetComponentInChildren<T>(includeInactive) : default;
        public T[] GetComponentsInChildren<T>() => _gameObject != null ? _gameObject.GetComponentsInChildren<T>() : Array.Empty<T>();
        public T[] GetComponentsInChildren<T>(bool includeInactive) => _gameObject != null ? _gameObject.GetComponentsInChildren<T>(includeInactive) : Array.Empty<T>();
        public T GetComponentInParent<T>() => _gameObject != null ? _gameObject.GetComponentInParent<T>() : default;
        public T GetComponentInParent<T>(bool includeInactive) => _gameObject != null ? _gameObject.GetComponentInParent<T>(includeInactive) : default;

        internal void InvokeLifecycle(string methodName)
        {
            MethodInfo m = null;
            for (var t = GetType(); t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour) && t != typeof(Component) && t != typeof(Object) && t != typeof(object); t = t.BaseType)
            {
                try
                {
                    m = t.GetMethod(methodName,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                        null, Type.EmptyTypes, null);
                }
                catch { continue; }
                if (m != null) break;
            }
            if (m == null) return;
            try
            {
                m.Invoke(this, null);
            }
            catch (TargetInvocationException tie)
            {
                Debug.LogError($"[{GetType().Name}.{methodName}] {tie.InnerException ?? tie}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{GetType().Name}.{methodName}] {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public class Behaviour : Component
    {
        private bool _enabled = true;
        private bool _awakeCalled;
        private bool _isEnabled;

        public bool enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                if (gameObject != null && gameObject.activeInHierarchy)
                {
                    if (_enabled)
                    {
                        EnsureAwake();
                        if (_enabled) EnsureEnable();
                    }
                    else EnsureDisable();
                }
            }
        }

        public bool isActiveAndEnabled => _enabled && gameObject != null && gameObject.activeInHierarchy;

        internal void EnsureAwake()
        {
            if (_awakeCalled || _destroyed) return;
            _awakeCalled = true;
            InvokeLifecycle("Awake");
        }

        internal void EnsureEnable()
        {
            if (_isEnabled || _destroyed) return;
            _isEnabled = true;
            InvokeLifecycle("OnEnable");
        }

        internal void EnsureDisable()
        {
            if (!_isEnabled) return;
            _isEnabled = false;
            InvokeLifecycle("OnDisable");
        }
    }

    public class Coroutine : YieldInstruction
    {
        internal IEnumerator Routine;
        internal readonly Stack<IEnumerator> Routines = new();
        internal Coroutine WaitingFor;
        internal MonoBehaviour Owner;
        internal float WaitTime = -1f;
        internal bool UseUnscaled;
        internal bool WaitOneFrame;
        internal bool WaitUntilNextFrame;
        internal int YieldedFrame;
        internal bool Stopped;
    }

    public class YieldInstruction { }

    public sealed class WaitForEndOfFrame : YieldInstruction { }

    public sealed class WaitForSeconds : YieldInstruction
    {
        public readonly float seconds;
        public WaitForSeconds(float seconds) { this.seconds = seconds; }
    }

    public sealed class WaitForSecondsRealtime : YieldInstruction
    {
        public readonly float waitTime;
        public WaitForSecondsRealtime(float time) { waitTime = time; }
    }

    public class MonoBehaviour : Behaviour
    {
        private static readonly List<Coroutine> ActiveCoroutines = new();

        public static void ClearCoroutinesForReset() => ActiveCoroutines.Clear();

        // ---- Headless Unity player loop (Start / Update / LateUpdate) ----
        internal bool _startCalled;
        private static readonly Dictionary<Type, MethodInfo[]> MessageCache = new();
        private static readonly string[] MessageNames = { "Start", "Update", "LateUpdate" };
        private static readonly List<MonoBehaviour> LoopSnapshot = new();

        /// <summary>(TypeName.Message) -> exception count, for diagnostics.</summary>
        public static readonly Dictionary<string, int> PlayerLoopErrors = new();
        /// <summary>(TypeName.Message) -> invocation count, for diagnostics.</summary>
        public static readonly Dictionary<string, int> PlayerLoopCalls = new();
        public static bool TrackPlayerLoopCalls;

        public static void ClearPlayerLoopDiagnostics()
        {
            PlayerLoopErrors.Clear();
            PlayerLoopCalls.Clear();
        }

        private static MethodInfo[] GetMessages(Type type)
        {
            if (MessageCache.TryGetValue(type, out var cached)) return cached;
            var res = new MethodInfo[MessageNames.Length];
            for (int i = 0; i < MessageNames.Length; i++)
            {
                for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour) && t != typeof(Component) && t != typeof(Object) && t != typeof(object); t = t.BaseType)
                {
                    MethodInfo m = null;
                    try
                    {
                        m = t.GetMethod(MessageNames[i], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    }
                    catch { }
                    if (m != null && m.ReturnType == typeof(void)) { res[i] = m; break; }
                    if (m != null && m.Name == "Start" && typeof(IEnumerator).IsAssignableFrom(m.ReturnType)) { res[i] = m; break; }
                }
            }
            MessageCache[type] = res;
            return res;
        }

        private static void InvokeMessage(MonoBehaviour mb, MethodInfo m)
        {
            string key = null;
            if (TrackPlayerLoopCalls)
            {
                key = mb.GetType().Name + "." + m.Name;
                PlayerLoopCalls.TryGetValue(key, out int n);
                PlayerLoopCalls[key] = n + 1;
            }
            try
            {
                var ret = m.Invoke(mb, null);
                if (ret is IEnumerator routine)
                    mb.StartCoroutine(routine);
            }
            catch (Exception ex)
            {
                var inner = (ex as TargetInvocationException)?.InnerException ?? ex;
                key ??= mb.GetType().Name + "." + m.Name;
                PlayerLoopErrors.TryGetValue(key, out int n);
                PlayerLoopErrors[key] = n + 1;
                if (n == 0)
                    Debug.LogError($"[{key}] {inner}");
            }
        }

        private static void SnapshotActiveBehaviours()
        {
            LoopSnapshot.Clear();
            var all = AllLiveObjects;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] is MonoBehaviour mb && !mb._destroyed && mb.isActiveAndEnabled)
                    LoopSnapshot.Add(mb);
            }
        }

        /// <summary>Unity order: Start (first frame only) then Update for every active and enabled MonoBehaviour.</summary>
        public static void RunUpdatePhase()
        {
            SnapshotActiveBehaviours();
            for (int i = 0; i < LoopSnapshot.Count; i++)
            {
                var mb = LoopSnapshot[i];
                if (mb._startCalled || mb._destroyed || !mb.isActiveAndEnabled) continue;
                mb._startCalled = true;
                var start = GetMessages(mb.GetType())[0];
                if (start != null) InvokeMessage(mb, start);
            }
            for (int i = 0; i < LoopSnapshot.Count; i++)
            {
                var mb = LoopSnapshot[i];
                if (mb._destroyed || !mb.isActiveAndEnabled) continue;
                var upd = GetMessages(mb.GetType())[1];
                if (upd != null) InvokeMessage(mb, upd);
            }
            Playables.PlayableDirectorBridge.StepActive(Time.deltaTime, Time.unscaledDeltaTime);
        }

        public static void RunLateUpdatePhase()
        {
            SnapshotActiveBehaviours();
            for (int i = 0; i < LoopSnapshot.Count; i++)
            {
                var mb = LoopSnapshot[i];
                if (mb._destroyed || !mb.isActiveAndEnabled) continue;
                var late = GetMessages(mb.GetType())[2];
                if (late != null) InvokeMessage(mb, late);
            }
        }

        public static void StepAllCoroutines(float deltaTime, float unscaledDeltaTime)
        {
            Object.StepPendingDestroys(deltaTime);
            for (int i = 0; i < ActiveCoroutines.Count; i++)
            {
                var c = ActiveCoroutines[i];
                if (c.Stopped || c.Owner == null || c.Owner._destroyed)
                {
                    ActiveCoroutines.RemoveAt(i--);
                    continue;
                }
                if (c.WaitingFor != null)
                {
                    if (!c.WaitingFor.Stopped) continue;
                    c.WaitingFor = null;
                }
                if (c.WaitUntilNextFrame)
                {
                    if (c.YieldedFrame == Time.frameCount) continue;
                    c.WaitUntilNextFrame = false;
                }
                if (c.WaitOneFrame)
                {
                    c.WaitOneFrame = false;
                }
                else if (c.WaitTime > 0f)
                {
                    c.WaitTime -= c.UseUnscaled ? unscaledDeltaTime : deltaTime;
                    if (c.WaitTime > 0f) continue;
                    c.WaitTime = -1f;
                }
                if (!AdvanceCoroutine(c))
                {
                    c.Stopped = true;
                    ActiveCoroutines.RemoveAt(i--);
                }
            }
        }

        private static bool AdvanceCoroutine(Coroutine c)
        {
            object cur;
            while (true)
            {
                if (c.Routines.Count == 0) return false;
                var routine = c.Routines.Peek();
                if (!routine.MoveNext())
                {
                    (routine as IDisposable)?.Dispose();
                    c.Routines.Pop();
                    continue;
                }
                cur = routine.Current;
                if (cur is IEnumerator nested)
                {
                    c.Routines.Push(nested);
                    continue;
                }
                break;
            }
            if (cur == null || cur is WaitForEndOfFrame)
                c.WaitOneFrame = true;
            else if (cur is Coroutine child)
                c.WaitingFor = child;
            else if (cur is WaitForSeconds wfs)
            {
                c.WaitTime = wfs.seconds;
                c.UseUnscaled = false;
            }
            else if (cur is WaitForSecondsRealtime wfsr)
            {
                c.WaitTime = wfsr.waitTime;
                c.UseUnscaled = true;
            }
            if (cur == null || cur is WaitForSeconds || cur is WaitForSecondsRealtime)
            {
                c.WaitUntilNextFrame = true;
                c.YieldedFrame = Time.frameCount;
            }
            return true;
        }

        public Coroutine StartCoroutine(IEnumerator routine)
        {
            if (routine == null) return null;
            var c = new Coroutine { Routine = routine, Owner = this };
            c.Routines.Push(routine);
            if (AdvanceCoroutine(c))
                ActiveCoroutines.Add(c);
            else
                c.Stopped = true;
            return c;
        }

        public Coroutine StartCoroutine(string methodName)
        {
            var m = GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (m != null && m.Invoke(this, null) is IEnumerator en)
                return StartCoroutine(en);
            return null;
        }

        public void StopCoroutine(Coroutine routine)
        {
            if (routine != null) routine.Stopped = true;
        }

        public void StopCoroutine(IEnumerator routine)
        {
            if (routine == null) return;
            foreach (var c in ActiveCoroutines)
                if (ReferenceEquals(c.Routine, routine)) c.Stopped = true;
        }

        public void StopCoroutine(string methodName) { }

        public void StopAllCoroutines()
        {
            foreach (var c in ActiveCoroutines)
                if (ReferenceEquals(c.Owner, this)) c.Stopped = true;
        }

        public void Invoke(string methodName, float time)
        {
            StartCoroutine(InvokeRoutine(methodName, time));
        }

        private IEnumerator InvokeRoutine(string methodName, float time)
        {
            if (time > 0f) yield return new WaitForSeconds(time);
            InvokeLifecycle(methodName);
        }
    }
}
