using System;
using System.IO;
using dnlib.DotNet;
using Newtonsoft.Json;
using StellaSoraHeadless.Host;

namespace ShimAuditor;

internal static class Program
{
    private static int Main(string[] args)
    {
        string hotfixPath = null;
        string gameDir = null;
        string dummyDir = null;
        string opstablePath = null;
        string shimDir = null;
        string allowlistPath = null;
        string mdPath = null;
        string jsonPath = null;
        string diffOldPath = null;
        string baselinePath = null;
        string bundleScope = "combat";
        string failOn = null;
        bool skipBundles = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--hotfix" when i + 1 < args.Length: hotfixPath = args[++i]; break;
                case "--game-dir" when i + 1 < args.Length: gameDir = args[++i]; break;
                case "--dummy-dir" when i + 1 < args.Length: dummyDir = args[++i]; break;
                case "--opstable" when i + 1 < args.Length: opstablePath = args[++i]; break;
                case "--shim-dir" when i + 1 < args.Length: shimDir = args[++i]; break;
                case "--allowlist" when i + 1 < args.Length: allowlistPath = args[++i]; break;
                case "--md" when i + 1 < args.Length: mdPath = args[++i]; break;
                case "--json" when i + 1 < args.Length: jsonPath = args[++i]; break;
                case "--diff" when i + 1 < args.Length: diffOldPath = args[++i]; break;
                case "--baseline" when i + 1 < args.Length: baselinePath = args[++i]; break;
                case "--bundle-scope" when i + 1 < args.Length: bundleScope = args[++i]; break;
                case "--fail-on" when i + 1 < args.Length: failOn = args[++i]; break;
                case "--skip-bundles": skipBundles = true; break;
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintHelp();
                    return 1;
            }
        }

        try
        {
            string repoRoot = FindRepoRoot();
            var paths = HeadlessPaths.FromDefaults(gameDir, null, opstablePath, dummyDir);
            hotfixPath ??= paths.HotfixDllPath;
            shimDir ??= DetectShimDir(repoRoot);
            allowlistPath ??= DetectAllowlistPath(repoRoot);

            if (!File.Exists(hotfixPath))
                throw new FileNotFoundException($"Hotfix binary not found: {hotfixPath}", hotfixPath);
            if (!Directory.Exists(paths.DummyDllDir))
                throw new DirectoryNotFoundException($"DummyDll directory not found: {paths.DummyDllDir}");

            var allowlist = Allowlist.Load(allowlistPath);
            var bundleNames = skipBundles ? new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : AssetBundleAuditor.CollectBundleFileNames(paths);

            using var inspector = new ShimInspector(shimDir, paths.DummyDllDir);
            var currentReport = RunSingleAudit(hotfixPath, paths, shimDir, allowlist, bundleNames, inspector, skipBundles, bundleScope, checkDataArcx: true);

            if (!string.IsNullOrEmpty(diffOldPath))
            {
                if (!File.Exists(diffOldPath))
                    throw new FileNotFoundException($"--diff old Hotfix binary not found: {diffOldPath}", diffOldPath);
                var oldReport = RunSingleAudit(diffOldPath, paths, shimDir, allowlist, bundleNames, inspector, skipBundles: true, bundleScope, checkDataArcx: false);
                currentReport.Diff = DiffEngine.ComputeHotfixDiff(oldReport, currentReport);
            }

            if (!string.IsNullOrEmpty(baselinePath))
            {
                if (!File.Exists(baselinePath))
                    throw new FileNotFoundException($"--baseline JSON not found: {baselinePath}", baselinePath);
                var baseline = JsonConvert.DeserializeObject<AuditReport>(File.ReadAllText(baselinePath))
                    ?? throw new InvalidDataException($"Could not deserialize baseline JSON: {baselinePath}");
                currentReport.Baseline = DiffEngine.ComputeBaselineDelta(baseline, currentReport, Path.GetFullPath(baselinePath));
            }

            if (!string.IsNullOrEmpty(jsonPath))
                ReportWriter.WriteJson(currentReport, jsonPath);
            if (!string.IsNullOrEmpty(mdPath))
                ReportWriter.WriteMarkdown(currentReport, mdPath);

            ReportWriter.PrintConsoleSummary(currentReport, mdPath, jsonPath);

            if (!string.IsNullOrEmpty(failOn))
            {
                var sc = currentReport.Scorecard;
                bool criticalFail = sc.CriticalCount > 0 || sc.ContractFailures > 0 || sc.WeaverFailCount > 0 || sc.DataTableMissingOrBad > 0;
                if (failOn.Equals("critical", StringComparison.OrdinalIgnoreCase) && criticalFail)
                    return 2;
                if (failOn.Equals("blocking", StringComparison.OrdinalIgnoreCase) && (criticalFail || sc.HighCount > 0 || sc.MediumCount > 0))
                    return 2;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ShimAuditor] ERROR: {ex.Message}");
            return 1;
        }
    }

    private static AuditReport RunSingleAudit(
        string hotfixPath,
        HeadlessPaths paths,
        string shimDir,
        Allowlist allowlist,
        System.Collections.Generic.HashSet<string> bundleNames,
        ShimInspector inspector,
        bool skipBundles,
        string bundleScope,
        bool checkDataArcx)
    {
        byte[] normalizedBytes = CdphDecryptor.DecryptFile(hotfixPath, paths.OpstablePath);
        using var hotfixMod = ModuleDefMD.Load(normalizedBytes);
        hotfixMod.EnableTypeDefFindCache = true;

        var report = new AuditReport
        {
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            ShimDir = Path.GetFullPath(shimDir),
            DummyDllDir = Path.GetFullPath(paths.DummyDllDir),
            AllowlistPath = allowlist.SourcePath
        };

        CallGraphAuditor.Run(hotfixMod, Path.GetFullPath(hotfixPath), normalizedBytes, inspector, allowlist, bundleNames, report);
        AssetBundleAuditor.Run(hotfixMod, inspector, skipBundles ? null : paths, skipBundles, bundleScope, report);
        DataAndContractAuditor.Run(hotfixMod, normalizedBytes, checkDataArcx ? paths : null, report);

        return report;
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return Environment.CurrentDirectory;
    }

    private static string DetectShimDir(string repoRoot)
    {
        string rel = Path.Combine(repoRoot, "src", "Cli", "bin", "Release", "net10.0");
        if (File.Exists(Path.Combine(rel, "Game.dll")))
            return rel;
        string dbg = Path.Combine(repoRoot, "src", "Cli", "bin", "Debug", "net10.0");
        if (File.Exists(Path.Combine(dbg, "Game.dll")))
            return dbg;
        return rel;
    }

    private static string DetectAllowlistPath(string repoRoot)
    {
        string nextToExe = Path.Combine(AppContext.BaseDirectory, "allowlist.json");
        if (File.Exists(nextToExe))
            return nextToExe;
        return Path.Combine(repoRoot, "tools", "ShimAuditor", "allowlist.json");
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Usage: ShimAuditor [options]

            Options:
              --hotfix <path>         Path to raw CDPH Hotfix.dll or decrypted Hotfix.dec.dll
              --game-dir <dir>        Game install directory (defaults to HeadlessPaths)
              --dummy-dir <dir>       Il2CppDumper DummyDll directory
              --opstable <path>       Path to opstable.json
              --shim-dir <dir>        Built ShimCompleted output dir (default: src/Cli/bin/Release/net10.0)
              --allowlist <path>      Path to allowlist.json
              --md <path>             Write full Markdown catalog/map report
              --json <path>           Write machine-readable JSON audit report
              --diff <oldHotfix>      Compare against an older Hotfix.dll / Hotfix.dec.dll
              --baseline <audit.json> Compare scorecard & member statuses against a saved JSON report
              --skip-bundles          Skip live .unity3d AssetBundle scanning (still runs static schema scan)
              --bundle-scope <scope>  combat (default) or all
              --fail-on <level>       Exit with code 2 on 'critical' or 'blocking' (critical+high+medium)
              --help                  Show this help
            """);
    }
}
