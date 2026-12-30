using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Resolves NuGet packages (Google.Protobuf, Newtonsoft.Json, LitJson) by simple name,
/// serves Tier-3 DummyDll fallbacks patched in memory, and loads raw Hotfix.dec.dll.
/// </summary>
public sealed class HotfixLoadContext
{
    private static readonly object Sync = new();
    private static bool _resolverInstalled;
    private static string _activeDummyDir;
    private static readonly Dictionary<string, Assembly> LoadedFallbacks = new(StringComparer.OrdinalIgnoreCase);

    public Assembly HotfixAssembly { get; }

    private HotfixLoadContext(Assembly hotfixAssembly)
    {
        HotfixAssembly = hotfixAssembly;
    }

    public static HotfixLoadContext Load(HeadlessPaths paths, Func<byte[], byte[]> weaver = null)
    {
        paths.Validate();
        InstallResolver(paths.DummyDllDir);

        byte[] decBytes = CdphDecryptor.DecryptFile(paths.HotfixDllPath, paths.OpstablePath);
        decBytes = (weaver ?? HeadlessCompatibilityWeaver.Weave)(decBytes);

        using var ms = new MemoryStream(decBytes, writable: false);
        var asm = AssemblyLoadContext.Default.LoadFromStream(ms);

        // Register loaded Hotfix assembly with Game's HybridCLRManager shim.
        HybridCLRManager.RegisterHotfixAssembly(asm);

        return new HotfixLoadContext(asm);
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
