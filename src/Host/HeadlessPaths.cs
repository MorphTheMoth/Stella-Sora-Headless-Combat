using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace StellaSoraHeadless.Host;

public sealed class HeadlessPaths
{
    public const string ConfigFileName = "config.json";

    public string GameDir { get; set; }
    public string LoggerDir { get; set; }
    public string HotfixDllPath { get; set; }
    public string OpstablePath { get; set; }
    public string DataArcxPath { get; set; }
    public string DummyDllDir { get; set; }
    public string PatchedBundlesDir { get; set; }
    public string InstallResourceDir { get; set; }
    public string EnLangDir { get; set; }

    public static HeadlessPaths FromDefaults(
        string gameDir = null,
        string loggerDir = null,
        string opstablePath = null,
        string dummyDllDir = null)
    {
        var (cfg, repoRoot) = LoadOrCreateConfigAndRoot();

        gameDir = FirstNonEmpty(gameDir, cfg.GameDir);
        loggerDir = FirstNonEmpty(loggerDir, cfg.LoggerDir);

        if (string.IsNullOrWhiteSpace(gameDir))
        {
            string cfgPath = repoRoot != null ? Path.Combine(repoRoot, ConfigFileName) : ConfigFileName;
            throw new InvalidOperationException(
                $"gameDir is not configured. Set \"gameDir\" in {cfgPath}, or pass --game-dir.");
        }

        string bundledOpstable = repoRoot != null ? Path.Combine(repoRoot, "data", "opstable.json") : null;
        string bundledDummyDir = repoRoot != null ? Path.Combine(repoRoot, "data", "DummyDll") : null;

        string resolvedOpstable = FirstNonEmpty(opstablePath, cfg.OpstablePath)
            ?? (bundledOpstable != null && File.Exists(bundledOpstable) ? bundledOpstable : null)
            ?? (!string.IsNullOrWhiteSpace(loggerDir)
                ? Path.Combine(loggerDir, "decompilation", "hotfix", "scripts", "opstable.json")
                : null);

        string resolvedDummy = FirstNonEmpty(dummyDllDir, cfg.DummyDllDir)
            ?? (bundledDummyDir != null && Directory.Exists(bundledDummyDir) ? bundledDummyDir : null)
            ?? (!string.IsNullOrWhiteSpace(loggerDir)
                ? Path.Combine(loggerDir, "decompilation", "current", "dumper", "DummyDll")
                : null);

        return new HeadlessPaths
        {
            GameDir = gameDir,
            LoggerDir = loggerDir,
            HotfixDllPath = Path.Combine(gameDir, "Persistent_Store", "Scripts", "Hotfix.dll"),
            DataArcxPath = Path.Combine(gameDir, "Persistent_Store", "Tables", "data.arcx"),
            PatchedBundlesDir = Path.Combine(gameDir, "Persistent_Store", "AssetBundles"),
            InstallResourceDir = Path.Combine(gameDir, "StellaSora_Data", "StreamingAssets", "InstallResource"),
            OpstablePath = resolvedOpstable,
            DummyDllDir = resolvedDummy,
            EnLangDir = FirstNonEmpty(cfg.EnLangDir),
        };
    }

    public void Validate()
    {
        RequireFile(HotfixDllPath, "Hotfix.dll");
        RequireFile(OpstablePath, "opstable.json");
        RequireFile(DataArcxPath, "data.arcx");
        RequireDir(DummyDllDir, "DummyDll directory");
    }

    public static string FindConfigFile()
    {
        foreach (string root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(root);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, ConfigFileName);
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }
        return null;
    }

    internal static string FindRepoRoot()
    {
        foreach (string root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(root);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "data")) || File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static ((string GameDir, string LoggerDir, string OpstablePath, string DummyDllDir, string EnLangDir) Cfg, string RepoRoot) LoadOrCreateConfigAndRoot()
    {
        string path = FindConfigFile();
        string repoRoot = path != null ? Path.GetDirectoryName(path) : FindRepoRoot();

        if (path == null && repoRoot != null)
        {
            string target = Path.Combine(repoRoot, ConfigFileName);
            const string template = "{\n  \"gameDir\": \"\",\n  \"logViewerExe\": \"\"\n}\n";
            try { File.WriteAllText(target, template); } catch { }
            return ((null, null, null, null, null), repoRoot);
        }

        if (path == null)
            return ((null, null, null, null, null), null);

        var obj = JObject.Parse(File.ReadAllText(path));
        return ((
            obj["gameDir"]?.Value<string>(),
            obj["loggerDir"]?.Value<string>(),
            obj["opstablePath"]?.Value<string>(),
            obj["dummyDllDir"]?.Value<string>(),
            obj["enLangDir"]?.Value<string>()
        ), repoRoot);
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return null;
    }

    private static void RequireFile(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"Missing {label} at: {path ?? "(not configured)"}", path);
    }

    private static void RequireDir(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException($"Missing {label} at: {path ?? "(not configured)"}");
    }
}
