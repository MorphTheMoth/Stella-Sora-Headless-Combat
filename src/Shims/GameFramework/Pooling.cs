using System;
using System.Collections.Generic;
using UnityEngine;

namespace PathologicalGames
{
    public class PrefabPool
    {
        public Transform prefab;
        public GameObject prefabGO;
        public bool dontReparent;
        internal SpawnPool spawnPool;
        public readonly List<Transform> spawned = new();
        public List<Transform> despawned { get; } = new();

        public PrefabPool() { }
        public PrefabPool(Transform prefab)
        {
            this.prefab = prefab;
            prefabGO = prefab != null ? prefab.gameObject : null;
        }

        public Transform SpawnFromDespawnedInstanceAt(int index, Vector3 pos, Quaternion rot, Transform parent = null)
        {
            if (index < 0 || index >= despawned.Count) return null;
            var tr = despawned[index];
            despawned.RemoveAt(index);
            if (tr == null) return null;
            spawned.Add(tr);
            spawnPool?._spawned.Add(tr);
            if (parent != null)
                tr.SetParent(parent, false);
            else if (spawnPool != null && !spawnPool.dontReparent)
                tr.SetParent(spawnPool.group, false);
            tr.position = pos;
            tr.rotation = rot;
            tr.gameObject.SetActive(true);
            return tr;
        }

        internal Transform SpawnNew(Vector3 pos, Quaternion rot, Transform parent)
        {
            if (prefabGO == null) return null;
            var go = UnityEngine.Object.Instantiate(prefabGO, pos, rot, parent ?? (spawnPool != null && !spawnPool.dontReparent ? spawnPool.group : null));
            go.SetActive(true);
            spawned.Add(go.transform);
            spawnPool?._spawned.Add(go.transform);
            return go.transform;
        }
    }

    public class SpawnPool : MonoBehaviour, IList<Transform>
    {
        public string poolName = string.Empty;
        public bool dontReparent;
        internal readonly List<PrefabPool> _prefabPools = new();
        internal readonly List<Transform> _spawned = new();

        public Transform group { get; private set; }

        private void Awake()
        {
            group = transform;
            if (!string.IsNullOrEmpty(poolName))
                PoolManager.Pools[poolName] = this;
        }

        public PrefabPool GetPrefabPool(GameObject prefab)
        {
            if (prefab == null) return null;
            for (int i = 0; i < _prefabPools.Count; i++)
                if (_prefabPools[i].prefabGO == prefab) return _prefabPools[i];
            return null;
        }

        public PrefabPool GetPrefabPool(Transform prefab) => GetPrefabPool(prefab?.gameObject);

        public GameObject GetPrefabGo(string prefabName)
        {
            for (int i = 0; i < _prefabPools.Count; i++)
                if (_prefabPools[i].prefabGO != null && _prefabPools[i].prefabGO.name == prefabName)
                    return _prefabPools[i].prefabGO;
            return null;
        }

        public Transform Spawn(Transform prefab, Vector3 pos, Quaternion rot, bool isAssemble = false)
            => Spawn(prefab, pos, rot, null, isAssemble);

        public Transform Spawn(Transform prefab, Vector3 pos, Quaternion rot, Transform parent, bool isAssemble = false)
        {
            if (prefab == null) return null;
            var pp = GetPrefabPool(prefab);
            if (pp == null)
            {
                pp = new PrefabPool(prefab) { spawnPool = this, dontReparent = dontReparent };
                _prefabPools.Add(pp);
            }
            if (pp.despawned.Count > 0)
                return pp.SpawnFromDespawnedInstanceAt(pp.despawned.Count - 1, pos, rot, parent);
            return pp.SpawnNew(pos, rot, parent);
        }

        public void Despawn(Transform instance) => Despawn(instance, group);

        public void Despawn(Transform instance, Transform parent)
        {
            if (instance == null) return;
            if (parent != null) instance.SetParent(parent, false);
            instance.gameObject.SetActive(false);
            _spawned.Remove(instance);
            foreach (var pp in _prefabPools)
            {
                if (pp.spawned.Remove(instance))
                {
                    pp.despawned.Add(instance);
                    break;
                }
            }
        }

        public void Clear()
        {
            foreach (var pp in _prefabPools)
            {
                foreach (var t in pp.spawned) if (t != null) UnityEngine.Object.Destroy(t.gameObject);
                foreach (var t in pp.despawned) if (t != null) UnityEngine.Object.Destroy(t.gameObject);
                pp.spawned.Clear();
                pp.despawned.Clear();
            }
            _spawned.Clear();
        }

        public Transform this[int index] { get => _spawned[index]; set => _spawned[index] = value; }
        public int Count => _spawned.Count;
        public bool IsReadOnly => false;
        public void Add(Transform item) => _spawned.Add(item);
        public bool Contains(Transform item) => _spawned.Contains(item);
        public void CopyTo(Transform[] array, int arrayIndex) => _spawned.CopyTo(array, arrayIndex);
        public IEnumerator<Transform> GetEnumerator() => _spawned.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _spawned.GetEnumerator();
        public int IndexOf(Transform item) => _spawned.IndexOf(item);
        public void Insert(int index, Transform item) => _spawned.Insert(index, item);
        public bool Remove(Transform item) => _spawned.Remove(item);
        public void RemoveAt(int index) => _spawned.RemoveAt(index);
    }

    public class SpawnPoolsDict : Dictionary<string, SpawnPool>
    {
        public SpawnPoolsDict() : base(StringComparer.OrdinalIgnoreCase) { }
    }

    public static class PoolManager
    {
        public static readonly SpawnPoolsDict Pools = new();
    }
}

public static class ObjectPoolUtils
{
    public static Transform GetPoolRootNode(string poolName)
        => PathologicalGames.PoolManager.Pools.TryGetValue(poolName, out var pool) ? pool.group : null;

    public static GameObject SpawnGameObjectFromPool(GameObject prefab, string poolName, bool autoDespawn = true, bool reparentOnDespawn = false)
    {
        if (prefab == null) return null;
        if (PathologicalGames.PoolManager.Pools.TryGetValue(poolName, out var pool))
            return pool.Spawn(prefab.transform, Vector3.zero, Quaternion.identity, false)?.gameObject;
        return UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
    }

    public static void DespawnToPool(Transform instance, string poolName, bool reparentToPool = false)
    {
        if (instance == null) return;
        if (PathologicalGames.PoolManager.Pools.TryGetValue(poolName, out var pool))
            pool.Despawn(instance, reparentToPool ? pool.group : null);
        else
            instance.gameObject.SetActive(false);
    }
}
