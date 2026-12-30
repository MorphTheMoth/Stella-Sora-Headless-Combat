using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;
using Xunit;

namespace StellaSoraHeadless.Verification;

[Collection("HotfixRuntime")]
public sealed class CombatIntegrationTests
{
    [Fact]
    [Trait("Category", "GameIntegration")]
    public void RangedNormalAttacksReachTheDummyAndResumeAfterUltimate()
    {
        string path = Path.Combine(Path.GetTempPath(), $"stella-ranged-{Guid.NewGuid():N}.jsonl");
        try
        {
            var build = BuildImporter.FromQuickTeam(new[] { 103, 107, 108 });
            build.Stage.TimeLimit = 65;
            var result = SimulationRunner.Run(build, HeadlessPaths.FromDefaults(), path);
            Assert.False(result.Failed, string.Join("\n", result.Diagnostics));
            Assert.True(result.Completed, string.Join("\n", result.Diagnostics));
            var events = File.ReadLines(path).Where(line => line.StartsWith("{"))
                .Select(JObject.Parse).ToArray();
            static TimeSpan Time(JObject row) => TimeSpan.ParseExact((string)row["Time"], @"mm\:ss\.fff", CultureInfo.InvariantCulture);
            var ultimate = events.First(row => (string)row["Type"] == "Skill Cast"
                && (int?)row["SkillId"] == 10340000 && Time(row) > TimeSpan.Zero);
            Assert.Contains(events, hit => (string)hit["Type"] == "Hit"
                && (int?)hit["HitConfig"]?["skillId"] == 10310000
                && (long?)hit["DamageParams"]?["finalDamage"] > 0
                && Time(hit) > Time(ultimate) + TimeSpan.FromSeconds(5));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null, true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("", true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("none", true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("NoTL", true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("short", true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("off", true, UIGameSystemSetup.TimeLinePlayType.none)]
    [InlineData("full", true, UIGameSystemSetup.TimeLinePlayType.everyTime)]
    [InlineData("TL", true, UIGameSystemSetup.TimeLinePlayType.everyTime)]
    [InlineData("on", true, UIGameSystemSetup.TimeLinePlayType.everyTime)]
    [InlineData("every", true, UIGameSystemSetup.TimeLinePlayType.everyTime)]
    [InlineData("everyTime", true, UIGameSystemSetup.TimeLinePlayType.everyTime)]
    [InlineData("once", true, UIGameSystemSetup.TimeLinePlayType.dayOnce)]
    [InlineData("dayOnce", true, UIGameSystemSetup.TimeLinePlayType.dayOnce)]
    [InlineData("three", true, UIGameSystemSetup.TimeLinePlayType.dayThree)]
    [InlineData("dayThree", true, UIGameSystemSetup.TimeLinePlayType.dayThree)]
    [InlineData("bogus", false, UIGameSystemSetup.TimeLinePlayType.none)]
    public void ParseUltTimelineAcceptsCanonicalNamesAndAliases(string input, bool expectedOk, UIGameSystemSetup.TimeLinePlayType expected)
    {
        bool ok = BuildImporter.TryParseUltTimeline(input, out var actual);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expected, actual);
    }

    private static double[] GetTeresaUltDelays(string logPath)
    {
        static TimeSpan Time(JObject row) => TimeSpan.ParseExact((string)row["Time"], @"mm\:ss\.fff", CultureInfo.InvariantCulture);
        var events = File.ReadLines(logPath).Where(line => line.StartsWith("{"))
            .Select(JObject.Parse).ToArray();
        var casts = events.Where(row => (string)row["Type"] == "Skill Cast"
                && (int?)row["SkillId"] == 12740000
                && Time(row) > TimeSpan.Zero)
            .Select(Time)
            .ToArray();
        var hits = events.Where(row => (string)row["Type"] == "Hit"
                && (int?)row["HitConfig"]?["hitDamageId"] == 127400001)
            .Select(Time)
            .ToArray();
        return casts.Select(cast =>
        {
            var nextHit = hits.First(h => h >= cast);
            return (nextHit - cast).TotalSeconds;
        }).ToArray();
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(string mode, int timeLimit, string outPath)
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        // AppContext.BaseDirectory: .../verification/StellaSoraHeadless.Verification/bin/<Config>/net10.0/
        string framework = baseDir.Name;
        string config = baseDir.Parent!.Name;
        string repoRoot = baseDir.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        string cliDll = Path.Combine(repoRoot, "src", "Cli", "bin", config, framework, "StellaSoraHeadless.Cli.dll");
        Assert.True(File.Exists(cliDll), $"CLI DLL not found at '{cliDll}'.");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repoRoot
        };
        psi.ArgumentList.Add(cliDll);
        psi.ArgumentList.Add("--team");
        psi.ArgumentList.Add("139,127,160");
        psi.ArgumentList.Add("--time-limit");
        psi.ArgumentList.Add(timeLimit.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--ult-timeline");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add("--out");
        psi.ArgumentList.Add(outPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI subprocess.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask + "\n" + await stderrTask);
    }

    [Fact]
    [Trait("Category", "GameIntegration")]
    public async Task UltTimelineModesControlTlVsNoTlAndDayOnceSwitching()
    {
        string noTlPath = Path.Combine(Path.GetTempPath(), $"stella-notl-{Guid.NewGuid():N}.jsonl");
        string tlPath = Path.Combine(Path.GetTempPath(), $"stella-tl-{Guid.NewGuid():N}.jsonl");
        string oncePath = Path.Combine(Path.GetTempPath(), $"stella-once-{Guid.NewGuid():N}.jsonl");
        try
        {
            var results = await Task.WhenAll(
                RunCliAsync("none", 85, noTlPath),
                RunCliAsync("full", 85, tlPath),
                RunCliAsync("once", 150, oncePath));

            foreach (var (label, res) in new[] { ("none", results[0]), ("full", results[1]), ("once", results[2]) })
            {
                Assert.True(res.ExitCode == 0, $"[{label}] exit={res.ExitCode}:\n{res.Output}");
                Assert.True(res.Output.Contains("Completed in ", StringComparison.Ordinal), $"[{label}] did not complete:\n{res.Output}");
                Assert.False(res.Output.Contains("[PlayerLoop]", StringComparison.Ordinal), $"[{label}] had PlayerLoop errors:\n{res.Output}");
                Assert.False(res.Output.Contains("[Unity ERROR]", StringComparison.Ordinal), $"[{label}] had Unity ERRORs:\n{res.Output}");
            }

            var noTlDelays = GetTeresaUltDelays(noTlPath);
            var tlDelays = GetTeresaUltDelays(tlPath);
            var onceDelays = GetTeresaUltDelays(oncePath);

            Assert.NotEmpty(noTlDelays);
            Assert.NotEmpty(tlDelays);
            Assert.True(noTlDelays[0] > 1.8, $"Expected NoTL delay > 1.8s, got {noTlDelays[0]:F3}s");
            Assert.True(tlDelays[0] < 1.3, $"Expected TL delay < 1.3s, got {tlDelays[0]:F3}s");
            Assert.True(onceDelays.Length >= 2, $"Expected at least 2 Teresa ult casts in 150s, got {onceDelays.Length}");
            Assert.True(onceDelays[0] < 1.3, $"Expected 1st dayOnce ult delay < 1.3s (TL), got {onceDelays[0]:F3}s");
            Assert.True(onceDelays[1] > 1.8, $"Expected 2nd dayOnce ult delay > 1.8s (NoTL), got {onceDelays[1]:F3}s");
        }
        finally
        {
            if (File.Exists(noTlPath)) File.Delete(noTlPath);
            if (File.Exists(tlPath)) File.Delete(tlPath);
            if (File.Exists(oncePath)) File.Delete(oncePath);
        }
    }
}
