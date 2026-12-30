using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Resolves NuGet packages (Google.Protobuf, Newtonsoft.Json, LitJson) by simple name,
/// serves Tier-3 DummyDll fallbacks patched in memory, and loads raw Hotfix.dec.dll.
/// </summary>
public sealed class HotfixLoadContext
{
    private const string CacheFormatVersion = "v1";

    private static readonly object Sync = new();
    private static bool _resolverInstalled;
    private static string _activeDummyDir;
    private static readonly Dictionary<string, Assembly> LoadedFallbacks = new(StringComparer.OrdinalIgnoreCase);

    public Assembly HotfixAssembly { get; }
    public bool LoadedFromCache { get; }
    public string CachePath { get; }

    private HotfixLoadContext(Assembly hotfixAssembly, bool loadedFromCache, string cachePath)
    {
        HotfixAssembly = hotfixAssembly;
        LoadedFromCache = loadedFromCache;
        CachePath = cachePath;
    }

    public static HotfixLoadContext Load(HeadlessPaths paths, Func<byte[], byte[]> weaver = null, string cacheTag = null)
    {
        paths.Validate();
        InstallResolver(paths.DummyDllDir);

        string effectiveTag = weaver == null ? (cacheTag ?? "compat-only") : cacheTag;
        byte[] decBytes = null;
        bool loadedFromCache = false;
        string cacheDllPath = null;
        string cacheMetaPath = null;
        string inputKey = null;

        if (!string.IsNullOrEmpty(effectiveTag))
        {
            string repoRoot = HeadlessPaths.FindRepoRoot();
            if (repoRoot != null)
            {
                string cacheDir = Path.Combine(repoRoot, "outputs", "cache");
                cacheDllPath = Path.Combine(cacheDir, $"hotfix-{effectiveTag}.dll");
                cacheMetaPath = Path.Combine(cacheDir, $"hotfix-{effectiveTag}.sha256");
                inputKey = ComputeInputCacheKey(paths.HotfixDllPath, paths.OpstablePath, effectiveTag);
                decBytes = TryReadCache(cacheDllPath, cacheMetaPath, inputKey);
                loadedFromCache = decBytes != null;
            }
        }

        if (decBytes == null)
        {
            decBytes = CdphDecryptor.DecryptFile(paths.HotfixDllPath, paths.OpstablePath);
            decBytes = (weaver ?? HeadlessCompatibilityWeaver.Weave)(decBytes);

            if (cacheDllPath != null && inputKey != null)
                TryWriteCache(cacheDllPath, cacheMetaPath, inputKey, decBytes);
        }

        using var ms = new MemoryStream(decBytes, writable: false);
        var asm = AssemblyLoadContext.Default.LoadFromStream(ms);

        // Register loaded Hotfix assembly with Game's HybridCLRManager shim.
        HybridCLRManager.RegisterHotfixAssembly(asm);

        return new HotfixLoadContext(asm, loadedFromCache, cacheDllPath);
    }

    private static string ComputeInputCacheKey(string hotfixDllPath, string opstablePath, string cacheTag)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void AppendText(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            hasher.AppendData(bytes);
            hasher.AppendData([(byte)0]);
        }

        AppendText(CacheFormatVersion);
        AppendText(cacheTag);
        AppendText(typeof(HotfixLoadContext).Module.ModuleVersionId.ToString("N"));

        byte[] hotfixHash = SHA256.HashData(File.ReadAllBytes(hotfixDllPath));
        hasher.AppendData(hotfixHash);
        byte[] opstableHash = SHA256.HashData(File.ReadAllBytes(opstablePath));
        hasher.AppendData(opstableHash);

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static byte[] TryReadCache(string cacheDllPath, string cacheMetaPath, string expectedInputKey)
    {
        try
        {
            if (!File.Exists(cacheDllPath) || !File.Exists(cacheMetaPath))
                return null;

            string[] parts = File.ReadAllText(cacheMetaPath).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !string.Equals(parts[0], expectedInputKey, StringComparison.OrdinalIgnoreCase))
                return null;

            byte[] cached = File.ReadAllBytes(cacheDllPath);
            string actualOutputHash = Convert.ToHexString(SHA256.HashData(cached)).ToLowerInvariant();
            if (!string.Equals(actualOutputHash, parts[1], StringComparison.OrdinalIgnoreCase))
                return null;

            return cached;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWriteCache(string cacheDllPath, string cacheMetaPath, string inputKey, byte[] data)
    {
        try
        {
            string dir = Path.GetDirectoryName(cacheDllPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string outputHash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            string suffix = $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

            string tmpDll = cacheDllPath + suffix;
            File.WriteAllBytes(tmpDll, data);
            File.Move(tmpDll, cacheDllPath, overwrite: true);

            string tmpMeta = cacheMetaPath + suffix;
            File.WriteAllText(tmpMeta, $"{inputKey} {outputHash}\n");
            File.Move(tmpMeta, cacheMetaPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: continue with the in-memory assembly.
        }
    }

    private static void InstallResolver(string dummyDllDir)
    {
        lock (Sync)
        {
            _activeDummyDir = dummyDllDir;
            if (_resolverInstalled)
                return;
            _resolverInstalled = true;

            AssemblyLoadContext.Default.Resolving += OnResolving;
        }
    }

    private static Assembly OnResolving(AssemblyLoadContext alc, AssemblyName name)
    {
        string simple = name.Name;
        if (string.IsNullOrEmpty(simple))
            return null;

        // Match already-loaded assemblies by simple name (handles Google.Protobuf 0.0.0.0 -> 3.x NuGet).
        foreach (var loaded in alc.Assemblies)
        {
            if (string.Equals(loaded.GetName().Name, simple, StringComparison.OrdinalIgnoreCase))
                return loaded;
        }

        // Explicitly force-load NuGet assemblies that might not be JIT-loaded yet.
        if (simple.Equals("Google.Protobuf", StringComparison.OrdinalIgnoreCase))
            return typeof(Google.Protobuf.CodedInputStream).Assembly;
        if (simple.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
            return typeof(Newtonsoft.Json.JsonConvert).Assembly;
        if (simple.Equals("LitJson", StringComparison.OrdinalIgnoreCase))
            return typeof(LitJson.JsonData).Assembly;

        lock (Sync)
        {
            if (LoadedFallbacks.TryGetValue(simple, out var cached))
                return cached;

            if (_activeDummyDir == null)
                return null;

            string path = Path.Combine(_activeDummyDir, simple + ".dll");
            if (!File.Exists(path))
                return null;

            byte[] patched = DummyDllHygiene.PatchInMemory(File.ReadAllBytes(path), simple);
            using var ms = new MemoryStream(patched, writable: false);
            var asm = alc.LoadFromStream(ms);
            LoadedFallbacks[simple] = asm;
            return asm;
        }
    }
}
