using System;
using System.Collections.Generic;
using System.Reflection;

namespace UnityEngine
{
    public class Object
    {
        private static int _nextInstanceId = 1;
        internal static readonly List<Object> AllLiveObjects = new();

        private readonly int _instanceId;
        internal bool _destroyed;
        private string _name = string.Empty;

        public Object()
        {
            _instanceId = _nextInstanceId++;
            AllLiveObjects.Add(this);
        }

        public string name
        {
            get => this is Component component && component.gameObject != null ? component.gameObject.name : _name;
            set
            {
                if (this is Component component && component.gameObject != null)
                    component.gameObject.name = value;
                else
                    _name = value ?? string.Empty;
            }
        }

        public int GetInstanceID() => _instanceId;

        public override string ToString() => name;

        public override bool Equals(object other)
        {
            if (ReferenceEquals(other, null))
                return _destroyed;
            if (other is Object o)
                return CompareObjects(this, o);
            return false;
        }

        public override int GetHashCode() => _instanceId;

        private static bool CompareObjects(Object x, Object y)
        {
            bool xNull = ReferenceEquals(x, null) || x._destroyed;
            bool yNull = ReferenceEquals(y, null) || y._destroyed;
            if (xNull && yNull) return true;
            if (xNull || yNull) return false;
            return ReferenceEquals(x, y);
        }

        public static implicit operator bool(Object exists) => !ReferenceEquals(exists, null) && !exists._destroyed;

        public static bool operator ==(Object x, Object y) => CompareObjects(x, y);
        public static bool operator !=(Object x, Object y) => !CompareObjects(x, y);

        private static readonly List<(Object Obj, float Remaining)> PendingDestroys = new();

        public static void Destroy(Object obj)
        {
            if (ReferenceEquals(obj, null) || obj._destroyed) return;
            DestroyImmediate(obj);
        }

        public static void Destroy(Object obj, float t)
        {
            if (ReferenceEquals(obj, null) || obj._destroyed) return;
            if (t <= 0f)
            {
                DestroyImmediate(obj);
                return;
            }
            PendingDestroys.Add((obj, t));
        }

        public static void StepPendingDestroys(float dt)
        {
            if (PendingDestroys.Count == 0) return;
            for (int i = PendingDestroys.Count - 1; i >= 0; i--)
            {
                var (obj, rem) = PendingDestroys[i];
                if (ReferenceEquals(obj, null) || obj._destroyed)
                {
                    PendingDestroys.RemoveAt(i);
                    continue;
                }
                rem -= dt;
                if (rem <= 0f)
                {
                    PendingDestroys.RemoveAt(i);
                    DestroyImmediate(obj);
                }
                else
                {
                    PendingDestroys[i] = (obj, rem);
                }
            }
        }

        public static void DestroyImmediate(Object obj, bool allowDestroyingAssets)
            => DestroyImmediate(obj);

        public static void DestroyImmediate(Object obj)
        {
            if (ReferenceEquals(obj, null) || obj._destroyed) return;
            if (obj is GameObject go)
            {
                go.DestroyInternal();
            }
            else if (obj is Component c)
            {
                if (c is Behaviour b) b.EnsureDisable();
                c.InvokeLifecycle("OnDestroy");
                c._destroyed = true;
                c.gameObject?.RemoveComponentInternal(c);
                AllLiveObjects.Remove(c);
            }
            else
            {
                obj._destroyed = true;
                AllLiveObjects.Remove(obj);
            }
        }

        public static void DontDestroyOnLoad(Object target) { }

        public static void ClearAllObjectsForReset()
        {
            PendingDestroys.Clear();
            Playables.PlayableDirectorBridge.ClearForReset();
            AllLiveObjects.Clear();
        }

        public static T FindObjectOfType<T>() where T : Object
        {
            foreach (var obj in AllLiveObjects)
            {
                if (!obj._destroyed && obj is T t)
                {
                    if (t is Component c && (c.gameObject == null || !c.gameObject.activeInHierarchy))
                        continue;
                    if (t is GameObject g && !g.activeInHierarchy)
                        continue;
                    return t;
                }
            }
            return null;
        }

        public static T[] FindObjectsOfType<T>() where T : Object
            => FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);

        public static T[] FindObjectsOfType<T>(bool includeInactive) where T : Object
            => FindObjectsByType<T>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);

        public static T[] FindObjectsByType<T>(FindObjectsSortMode sortMode) where T : Object
            => FindObjectsByType<T>(FindObjectsInactive.Exclude, sortMode);

        public static T[] FindObjectsByType<T>(FindObjectsInactive findObjectsInactive, FindObjectsSortMode sortMode) where T : Object
        {
            var list = new List<T>();
            bool includeInactive = findObjectsInactive == FindObjectsInactive.Include;
            for (int i = 0; i < AllLiveObjects.Count; i++)
            {
                var obj = AllLiveObjects[i];
                if (obj._destroyed || obj is not T t) continue;
                if (!includeInactive)
                {
                    if (t is Component c && (c.gameObject == null || !c.gameObject.activeInHierarchy))
                        continue;
                    if (t is GameObject g && !g.activeInHierarchy)
                        continue;
                }
                list.Add(t);
            }
            return list.ToArray();
        }

        public static Object Instantiate(Object original)
            => InstantiatePreservingTransform(original, null, worldPositionStays: true);

        public static Object Instantiate(Object original, Transform parent)
            => InstantiatePreservingTransform(original, parent, worldPositionStays: false);

        public static Object Instantiate(Object original, Transform parent, bool instantiateInWorldSpace)
            => InstantiatePreservingTransform(original, parent, instantiateInWorldSpace);

        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation)
            => Instantiate(original, position, rotation, null);

        public static T Instantiate<T>(T original) where T : Object
            => InstantiatePreservingTransform(original, null, worldPositionStays: true) as T;

        public static T Instantiate<T>(T original, Transform parent) where T : Object
            => InstantiatePreservingTransform(original, parent, worldPositionStays: false) as T;

        public static T Instantiate<T>(T original, Transform parent, bool instantiateInWorldSpace) where T : Object
            => InstantiatePreservingTransform(original, parent, instantiateInWorldSpace) as T;

        private static Object InstantiatePreservingTransform(Object original, Transform parent, bool worldPositionStays)
        {
            var source = original is GameObject go ? go.transform : (original as Component)?.transform;
            if (source == null)
                return Instantiate(original, Vector3.zero, Quaternion.identity, parent);
            if (parent == null) worldPositionStays = true;
            var position = worldPositionStays ? source.position : source.localPosition;
            var rotation = worldPositionStays ? source.rotation : source.localRotation;
            if (!worldPositionStays && parent != null)
            {
                position = parent.TransformPoint(position);
                rotation = parent.rotation * rotation;
            }
            return Instantiate(original, position, rotation, parent);
        }

        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation) where T : Object
            => Instantiate(original, position, rotation, null) as T;

        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation, Transform parent) where T : Object
            => Instantiate((Object)original, position, rotation, parent) as T;

        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation, Transform parent)
        {
            if (original == null) return null;
            if (original is GameObject srcGo)
            {
                var map = new Dictionary<object, object>();
                var cloneGo = CloneGameObjectTree(srcGo, map);
                cloneGo.transform.SetParent(parent, false);
                cloneGo.transform.position = position;
                cloneGo.transform.rotation = rotation;
                RemapClonedReferences(map);
                if (cloneGo.activeInHierarchy)
                    cloneGo.AwakeAndEnableTree();
                return cloneGo;
            }
            if (original is Component srcComp && srcComp.gameObject != null)
            {
                var clonedGo = (GameObject)Instantiate(srcComp.gameObject, position, rotation, parent);
                return clonedGo.GetComponent(srcComp.GetType());
            }
            // ScriptableObject / plain UnityEngine.Object clone
            var clone = (Object)Activator.CreateInstance(original.GetType(), nonPublic: true);
            CopySerializableFields(original, clone, null);
            clone.name = original.name + "(Clone)";
            return clone;
        }

        private static GameObject CloneGameObjectTree(GameObject src, Dictionary<object, object> map, bool isRoot = true)
        {
            var dst = new GameObject(isRoot ? src.name + "(Clone)" : src.name)
            {
                layer = src.layer,
                tag = src.tag
            };
            dst.SetActiveInternal(src.activeSelf, fireLifecycle: false);
            map[src] = dst;
            map[src.transform] = dst.transform;

            dst.transform.localPosition = src.transform.localPosition;
            dst.transform.localRotation = src.transform.localRotation;
            dst.transform.localScale = src.transform.localScale;

            foreach (var srcComp in src.GetAllComponentsInternal())
            {
                if (srcComp is Transform) continue;
                var dstComp = dst.AddComponentInternal(srcComp.GetType(), fireLifecycle: false);
                CopySerializableFields(srcComp, dstComp, map);
                map[srcComp] = dstComp;
            }

            for (int i = 0; i < src.transform.childCount; i++)
            {
                var childGo = src.transform.GetChild(i).gameObject;
                var clonedChild = CloneGameObjectTree(childGo, map, isRoot: false);
                clonedChild.transform.SetParent(dst.transform, false);
            }

            return dst;
        }

        private static readonly HashSet<string> SkipCloneFields = new(StringComparer.Ordinal)
        {
            "_instanceId", "_destroyed", "_gameObject", "_transform", "_parent", "_children", "_components"
        };

        private static void CopySerializableFields(object src, object dst, Dictionary<object, object> map)
        {
            if (src == null || dst == null) return;
            try
            {
                for (var t = src.GetType(); t != null && t != typeof(Object) && t != typeof(object); )
                {
                    try
                    {
                        var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        foreach (var f in fields)
                        {
                            try
                            {
                                // Unity does not serialize readonly fields. Keep the fresh
                                // instance's constructor-created runtime state instead of
                                // sharing dictionaries and other objects with the prefab.
                                if (f.IsStatic || f.IsLiteral || f.IsInitOnly || SkipCloneFields.Contains(f.Name))
                                    continue;
                                if ((f.DeclaringType == typeof(Behaviour) && (f.Name == "_awakeCalled" || f.Name == "_isEnabled")) ||
                                    (f.DeclaringType == typeof(MonoBehaviour) && f.Name == "_startCalled"))
                                    continue;
                                var val = f.GetValue(src);
                                if (val != null && map != null && map.TryGetValue(val, out var mapped))
                                    val = mapped;
                                f.SetValue(dst, val);
                            }
                            catch { }
                        }
                    }
                    catch { }
                    try { t = t.BaseType; } catch { break; }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CopySerializableFields] {src.GetType().FullName}: {ex.Message}");
            }
        }

        private static void RemapClonedReferences(Dictionary<object, object> map)
        {
            foreach (var dst in map.Values)
            {
                if (dst is not Component comp) continue;
                for (var t = comp.GetType(); t != null && t != typeof(Component) && t != typeof(object); )
                {
                    try
                    {
                        var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        foreach (var f in fields)
                        {
                            try
                            {
                                if (f.IsStatic || f.IsLiteral || f.IsInitOnly || f.FieldType.IsValueType || f.FieldType == typeof(string)) continue;
                                var val = f.GetValue(comp);
                                if (val == null) continue;
                                if (map.TryGetValue(val, out var mapped))
                                {
                                    f.SetValue(comp, mapped);
                                }
                                else if (val is Array arr && arr.Rank == 1)
                                {
                                    var newArr = (Array)arr.Clone();
                                    for (int i = 0; i < arr.Length; i++)
                                    {
                                        var item = arr.GetValue(i);
                                        if (item != null && map.TryGetValue(item, out var mappedItem))
                                            newArr.SetValue(mappedItem, i);
                                    }
                                    f.SetValue(comp, newArr);
                                }
                                else if (val is System.Collections.IList list && val.GetType().IsGenericType && val.GetType().GetGenericTypeDefinition() == typeof(List<>))
                                {
                                    var newList = (System.Collections.IList)Activator.CreateInstance(val.GetType(), list.Count);
                                    for (int i = 0; i < list.Count; i++)
                                    {
                                        var item = list[i];
                                        newList.Add(item != null && map.TryGetValue(item, out var mappedItem) ? mappedItem : item);
                                    }
                                    f.SetValue(comp, newList);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    try { t = t.BaseType; } catch { break; }
                }
            }
        }
    }

    public class ScriptableObject : Object
    {
        public ScriptableObject() { }

        public static ScriptableObject CreateInstance(Type type) => (ScriptableObject)Activator.CreateInstance(type, true);
        public static T CreateInstance<T>() where T : ScriptableObject => (T)CreateInstance(typeof(T));
    }

    public class TextAsset : Object
    {
        public string text { get; set; } = string.Empty;
        public byte[] bytes { get; set; } = Array.Empty<byte>();

        public TextAsset() { }
        public TextAsset(string text) { this.text = text ?? string.Empty; bytes = System.Text.Encoding.UTF8.GetBytes(this.text); }
        public TextAsset(string text, byte[] bytes) { this.text = text ?? string.Empty; this.bytes = bytes ?? Array.Empty<byte>(); }
        public override string ToString() => text;
    }
}
