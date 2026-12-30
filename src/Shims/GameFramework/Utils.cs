using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class MathMisc
{
    public static Vector2 Rotate(Vector2 v, float degrees)
    {
        float rad = degrees * Mathf.Deg2Rad;
        float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
        return new Vector2(v.x * cos - v.y * sin, v.x * sin + v.y * cos);
    }
}

public static class BezierCurve3D
{
    public static Vector3 CalcPoint(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        t = Mathf.Clamp01(t);
        float u = 1f - t;
        return u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
    }

    public static Vector3 CalcFirstDerivative(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        t = Mathf.Clamp01(t);
        float u = 1f - t;
        return 3f * u * u * (p1 - p0) + 6f * u * t * (p2 - p1) + 3f * t * t * (p3 - p2);
    }
}

public class BundleGroup
{
    public string groupName;
    public BundleGroup(string name = "") { groupName = name; }
}

public static class BundleHandler
{
    public const int SceneLoadedProgress = 100;
    public const int SceneActivedProgress = 200;
    public const int SceneUnloadedProgress = 300;

    public delegate void LoadAssetAsyncCallback(UnityEngine.Object asset);
    public delegate void LoadAssetsAsyncCallback(List<UnityEngine.Object> assets);
    public delegate bool LoadSceneAsyncCallback(string sceneName, int progress);

    public static Scene GetSceneByName(string sceneName)
        => SceneManager.GetSceneByName(Path.GetFileNameWithoutExtension(sceneName ?? string.Empty));
}

public static class TransformExtensions
{
    public static Transform FindInChildren(this Transform root, string name)
    {
        if (root == null) return null;
        for (int i = 0; i < root.childCount; i++)
        {
            var c = root.GetChild(i);
            if (c.name == name) return c;
            var deep = FindInChildren(c, name);
            if (deep != null) return deep;
        }
        return null;
    }

    public static string GetHierarchyPath(this Transform tr)
    {
        if (tr == null) return string.Empty;
        string path = tr.name;
        while (tr.parent != null) { tr = tr.parent; path = tr.name + "/" + path; }
        return path;
    }

    public static void SetLayerRecursively(this Transform root, int layer)
    {
        if (root == null) return;
        root.gameObject.layer = layer;
        for (int i = 0; i < root.childCount; i++)
            SetLayerRecursively(root.GetChild(i), layer);
    }
}

public static class FrameworkMiscUtils
{
    public static void ShuffleList<T>(List<T> list)
    {
        if (list == null || list.Count <= 1) return;
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = UnityEngine.Random.Range(0, i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}

public static class GZipUtils
{
    public static byte[] CompressBytes(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    public static byte[] CompressString(string s, CompressionLevel level)
    {
        byte[] data = Encoding.UTF8.GetBytes(s ?? string.Empty);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, level, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    public static byte[] DecompressBytes(byte[] data)
    {
        using var src = new MemoryStream(data);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    public static string DecompressString(byte[] data) => Encoding.UTF8.GetString(DecompressBytes(data));
}

public class LogManager : MonoSingleton<LogManager>
{
    public class Logger
    {
        public string Name;
        public Logger(string name) { Name = name; }
        public void LogInfo(string msg) => Debug.Log($"[{Name}] {msg}");
        public void LogWarning(string msg) => Debug.LogWarning($"[{Name}] {msg}");
        public void LogError(string msg) => Debug.LogError($"[{Name}] {msg}");
    }

    private readonly Dictionary<string, Logger> _loggers = new();
    public Logger this[string name] => _loggers.TryGetValue(name, out var l) ? l : (_loggers[name] = new Logger(name));
    public void SendLogsToFeishu(string msg, Action onOk, Action<string> onErr) => onOk?.Invoke();
}

public static class NovaLogger
{
    public static void Trace(string msg) => Debug.Log(msg);
    public static void Error(string msg) => Debug.LogError(msg);
}

public static class DownloadStore
{
    public enum StorageRegion { Persistent = 0, Temporary = 1, Patch = 2 }
    public static string PersistentRoot = string.Empty;

    public static string GetStorageDirectoryPath(StorageRegion region, string subDir)
        => Path.Combine(PersistentRoot, subDir ?? string.Empty);
}
