using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StellaSoraHeadless.Host;

/// <summary>
/// Mirrors GameFramework.dll::DownloadStore.LoadAssetBundleFromFile bundle priority:
///   1. Patch_Store/AssetBundles/ (when present in Patch_Store/*.mani and validated by file_versions.dat)
///   2. Persistent_Store/AssetBundles/ (when validated by Persistent_Store/*.mani and file_versions.dat)
///   3. StellaSora_Data/StreamingAssets/InstallResource/ (when install_resource_manifest.mani matches main manifest)
/// Falls back cleanly to Persistent_Store -> InstallResource when manifests are absent.
/// </summary>
public sealed class BundleManifestResolver
{
    public readonly record struct ManifestEntry(string Hash, long Size);

    private readonly string _patchBundlesDir;
    private readonly string _patchedBundlesDir;
    private readonly string _installResourceDir;

    private readonly Dictionary<string, ManifestEntry> _patchManifest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ManifestEntry> _mainManifest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ManifestEntry> _builtinManifest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _hasVersionMetaData;

    public string PatchBundlesDir => _patchBundlesDir;
    public int PatchManifestCount => _patchManifest.Count;
    public int MainManifestCount => _mainManifest.Count;
    public int BuiltinManifestCount => _builtinManifest.Count;
    public int FileVersionsCount => _fileVersions.Count;

    public BundleManifestResolver(HeadlessPaths paths)
    {
        if (paths == null) throw new ArgumentNullException(nameof(paths));

        _patchedBundlesDir = paths.PatchedBundlesDir;
        _installResourceDir = paths.InstallResourceDir;

        string persistentStoreDir = !string.IsNullOrEmpty(_patchedBundlesDir)
            ? Path.GetDirectoryName(_patchedBundlesDir)
            : null;

        string gameDir = !string.IsNullOrEmpty(paths.GameDir)
            ? paths.GameDir
            : (!string.IsNullOrEmpty(persistentStoreDir) ? Path.GetDirectoryName(persistentStoreDir) : null);

        string patchStoreDir = !string.IsNullOrEmpty(gameDir)
            ? Path.Combine(gameDir, "Patch_Store")
            : null;

        _patchBundlesDir = !string.IsNullOrEmpty(patchStoreDir)
            ? Path.Combine(patchStoreDir, "AssetBundles")
            : null;

        LoadManifestDir(patchStoreDir, _patchManifest);
        LoadManifestDir(persistentStoreDir, _mainManifest);

        if (!string.IsNullOrEmpty(_installResourceDir))
        {
            string builtinManifestPath = Path.Combine(_installResourceDir, "install_resource_manifest.mani");
            LoadManifestFile(builtinManifestPath, _builtinManifest);
        }

        if (!string.IsNullOrEmpty(gameDir))
        {
            string versionsPath = Path.Combine(gameDir, "file_versions.dat");
            _hasVersionMetaData = LoadFileVersions(versionsPath, _fileVersions);
        }
    }

    public string Resolve(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return null;

        // 1. Patch_Store/AssetBundles (DownloadStore.StorageRegion.Patch)
        if (!string.IsNullOrEmpty(_patchBundlesDir) && _patchManifest.TryGetValue(fileName, out var patchEntry))
        {
            string patchPath = Path.Combine(_patchBundlesDir, fileName);
            if (IsStoredValid(patchPath, $"patch_store/assetbundles/{fileName}", patchEntry))
                return patchPath;
        }

        string persistentPath = !string.IsNullOrEmpty(_patchedBundlesDir)
            ? Path.Combine(_patchedBundlesDir, fileName)
            : null;
        string installPath = !string.IsNullOrEmpty(_installResourceDir)
            ? Path.Combine(_installResourceDir, fileName)
            : null;

        // 2. Main manifest (Persistent_Store/*.mani) -> Persistent_Store if version matches, else InstallResource if builtin matches.
        if (_mainManifest.TryGetValue(fileName, out var mainEntry))
        {
            if (persistentPath != null && IsStoredValid(persistentPath, $"persistent_store/assetbundles/{fileName}", mainEntry))
                return persistentPath;

            if (installPath != null
                && File.Exists(installPath)
                && _builtinManifest.TryGetValue(fileName, out var builtinEntry)
                && string.Equals(builtinEntry.Hash, mainEntry.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return installPath;
            }

            // Soft fallback if install_resource_manifest.mani or file_versions.dat is missing/partial:
            // prefer whichever existing file matches the expected manifest byte size.
            if (mainEntry.Size > 0)
            {
                if (installPath != null && FileMatchesSize(installPath, mainEntry.Size))
                    return installPath;
                if (persistentPath != null && FileMatchesSize(persistentPath, mainEntry.Size))
                    return persistentPath;
            }
        }

        // 3. Fallback when manifests are absent or do not list the file.
        if (persistentPath != null && File.Exists(persistentPath))
            return persistentPath;

        if (installPath != null && File.Exists(installPath))
            return installPath;

        return null;
    }

    private bool IsStoredValid(string fullPath, string versionKey, ManifestEntry expected)
    {
        if (!File.Exists(fullPath))
            return false;

        if (_hasVersionMetaData)
        {
            if (!_fileVersions.TryGetValue(versionKey, out var storedHash)
                || !string.Equals(storedHash, expected.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (expected.Size > 0 && !FileMatchesSize(fullPath, expected.Size))
            return false;

        return true;
    }

    private static bool FileMatchesSize(string path, long expectedSize)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length == expectedSize;
        }
        catch
        {
            return false;
        }
    }

    private static void LoadManifestDir(string dir, Dictionary<string, ManifestEntry> target)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return;

        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.mani");
        }
        catch
        {
            return;
        }

        if (files.Length == 0)
            return;

        // Prefer non-_dev manifests when present; load base manifests before *_add.mani so additions overlay cleanly.
        var ordered = files
            .Where(f => files.Length == 1 || !Path.GetFileNameWithoutExtension(f).EndsWith("_dev", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileNameWithoutExtension(f).EndsWith("_add", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var file in ordered)
            LoadManifestFile(file, target);
    }

    private static void LoadManifestFile(string path, Dictionary<string, ManifestEntry> target)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(rawLine) || rawLine[0] == '$')
                    continue;

                int firstSep = rawLine.IndexOf('|');
                if (firstSep <= 0)
                    continue;

                int secondSep = rawLine.IndexOf('|', firstSep + 1);
                string name = rawLine.Substring(0, firstSep).Trim();
                string hash;
                long size = 0;

                if (secondSep < 0)
                {
                    hash = rawLine.Substring(firstSep + 1).Trim();
                }
                else
                {
                    hash = rawLine.Substring(firstSep + 1, secondSep - firstSep - 1).Trim();
                    int thirdSep = rawLine.IndexOf('|', secondSep + 1);
                    string sizeText = thirdSep < 0
                        ? rawLine.Substring(secondSep + 1).Trim()
                        : rawLine.Substring(secondSep + 1, thirdSep - secondSep - 1).Trim();
                    long.TryParse(sizeText, out size);
                }

                if (name.Length > 0 && hash.Length > 0)
                    target[name] = new ManifestEntry(hash, size);
            }
        }
        catch
        {
            // Ignore unreadable manifest files and fall back gracefully.
        }
    }

    private static bool LoadFileVersions(string path, Dictionary<string, string> target)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;

        try
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(rawLine))
                    continue;

                int sep = rawLine.IndexOf('|');
                if (sep <= 0)
                    continue;

                string key = NormalizeVersionKey(rawLine.Substring(0, sep));
                string hash = rawLine.Substring(sep + 1).Trim();
                if (key.Length > 0 && hash.Length > 0)
                    target[key] = hash;
            }
            return target.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeVersionKey(string rawPath)
    {
        return rawPath.Trim().Replace('\\', '/').TrimStart('/');
    }
}
