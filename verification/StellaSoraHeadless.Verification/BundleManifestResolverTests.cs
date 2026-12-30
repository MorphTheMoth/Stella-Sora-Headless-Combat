using System;
using System.IO;
using StellaSoraHeadless.Host;
using Xunit;

namespace StellaSoraHeadless.Verification;

public sealed class BundleManifestResolverTests : IDisposable
{
    private readonly string _root;
    private readonly string _patchBundlesDir;
    private readonly string _persistentBundlesDir;
    private readonly string _installResourceDir;
    private readonly HeadlessPaths _paths;

    public BundleManifestResolverTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ss-bundle-resolver-" + Guid.NewGuid().ToString("N"));
        _patchBundlesDir = Path.Combine(_root, "Patch_Store", "AssetBundles");
        _persistentBundlesDir = Path.Combine(_root, "Persistent_Store", "AssetBundles");
        _installResourceDir = Path.Combine(_root, "StellaSora_Data", "StreamingAssets", "InstallResource");

        Directory.CreateDirectory(_patchBundlesDir);
        Directory.CreateDirectory(_persistentBundlesDir);
        Directory.CreateDirectory(_installResourceDir);

        _paths = new HeadlessPaths
        {
            GameDir = _root,
            PatchedBundlesDir = _persistentBundlesDir,
            InstallResourceDir = _installResourceDir,
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void StalePersistentBundleDoesNotShadowValidInstallResourceBundle()
    {
        // Reproduces the upgraded non-Steam install case:
        // Persistent_Store has a stale 6 KB copy with an old hash, while InstallResource has the
        // 14 KB copy matching both ss_win.mani and install_resource_manifest.mani.
        const string name = "char_12301_weapons.unity3d";
        const string currentHash = "bac18b66341d1dfba5f83de59b0a78ea";
        const string staleHash = "11111111111111111111111111111111";

        string stalePath = Path.Combine(_persistentBundlesDir, name);
        string builtinPath = Path.Combine(_installResourceDir, name);
        File.WriteAllBytes(stalePath, new byte[6000]);
        File.WriteAllBytes(builtinPath, new byte[14318]);

        File.WriteAllText(
            Path.Combine(_root, "Persistent_Store", "ss_win.mani"),
            $"$RES_VER:2612241449\n{name}|{currentHash}|14318|1242635179|\n");

        File.WriteAllText(
            Path.Combine(_installResourceDir, "install_resource_manifest.mani"),
            $"$RES_VER:0\n{name}|{currentHash}|14318|1242635179|\n");

        File.WriteAllText(
            Path.Combine(_root, "file_versions.dat"),
            $"\\Persistent_Store\\AssetBundles\\{name}|{staleHash}\n");

        var resolver = new BundleManifestResolver(_paths);
        Assert.Equal(builtinPath, resolver.Resolve(name));
    }

    [Fact]
    public void ValidPersistentBundleShadowsOlderInstallResourceBundle()
    {
        const string name = "adventure_fatecard.unity3d";
        const string patchedHash = "f2a827cdc98f15bca55318070a5d1dc3";
        const string oldBuiltinHash = "c4610ad1e02d3833fe6ef1ade2e3eebe";

        string patchedPath = Path.Combine(_persistentBundlesDir, name);
        string builtinPath = Path.Combine(_installResourceDir, name);
        File.WriteAllBytes(patchedPath, new byte[2048]);
        File.WriteAllBytes(builtinPath, new byte[1024]);

        File.WriteAllText(
            Path.Combine(_root, "Persistent_Store", "ss_win.mani"),
            $"{name}|{patchedHash}|2048|12345|\n");

        File.WriteAllText(
            Path.Combine(_installResourceDir, "install_resource_manifest.mani"),
            $"{name}|{oldBuiltinHash}|1024|12345|\n");

        File.WriteAllText(
            Path.Combine(_root, "file_versions.dat"),
            $"\\Persistent_Store\\AssetBundles\\{name}|{patchedHash}\n");

        var resolver = new BundleManifestResolver(_paths);
        Assert.Equal(patchedPath, resolver.Resolve(name));
    }

    [Fact]
    public void ValidPatchStoreBundleTakesHighestPriority()
    {
        const string name = "char_12301_weapons.unity3d";
        const string patchHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string mainHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        string patchPath = Path.Combine(_patchBundlesDir, name);
        string persistentPath = Path.Combine(_persistentBundlesDir, name);
        string builtinPath = Path.Combine(_installResourceDir, name);
        File.WriteAllBytes(patchPath, new byte[512]);
        File.WriteAllBytes(persistentPath, new byte[1024]);
        File.WriteAllBytes(builtinPath, new byte[2048]);

        File.WriteAllText(
            Path.Combine(_root, "Patch_Store", "ss_win_patch.mani"),
            $"{name}|{patchHash}|512|1|\n");

        File.WriteAllText(
            Path.Combine(_root, "Persistent_Store", "ss_win.mani"),
            $"{name}|{mainHash}|1024|1|\n");

        File.WriteAllText(
            Path.Combine(_root, "file_versions.dat"),
            $"\\Patch_Store\\AssetBundles\\{name}|{patchHash}\n" +
            $"\\Persistent_Store\\AssetBundles\\{name}|{mainHash}\n");

        var resolver = new BundleManifestResolver(_paths);
        Assert.Equal(patchPath, resolver.Resolve(name));
    }

    [Fact]
    public void WithoutManifestsFallsBackToPersistentOverInstallResource()
    {
        const string name = "custom.unity3d";
        string persistentPath = Path.Combine(_persistentBundlesDir, name);
        string builtinPath = Path.Combine(_installResourceDir, name);
        File.WriteAllBytes(persistentPath, new byte[100]);
        File.WriteAllBytes(builtinPath, new byte[200]);

        var resolver = new BundleManifestResolver(_paths);
        Assert.Equal(persistentPath, resolver.Resolve(name));
    }
}
