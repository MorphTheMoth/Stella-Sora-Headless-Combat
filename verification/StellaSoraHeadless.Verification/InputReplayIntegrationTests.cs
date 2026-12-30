using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace StellaSoraHeadless.Verification;

[Collection("HotfixRuntime")]
public sealed class InputReplayIntegrationTests
{
    private static (string RepoRoot, string CliDll) LocateCli()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        string framework = baseDir.Name;
        string config = baseDir.Parent!.Name;
        string repoRoot = baseDir.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        string cliDll = Path.Combine(repoRoot, "src", "Cli", "bin", config, framework, "StellaSoraHeadless.Cli.dll");
        Assert.True(File.Exists(cliDll), $"CLI DLL not found at '{cliDll}'.");
        return (repoRoot, cliDll);
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(params string[] args)
    {
        var (repoRoot, cliDll) = LocateCli();
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = repoRoot
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI subprocess.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask + "\n" + await stderrTask);
    }

    private static (int Executed, int Total) ParseReplayRatio(string output)
    {
        var m = Regex.Match(output, @"Replay \[(?:InputEvents|SkillCasts), move=\w+\]: executed=(\d+)/(\d+)");
        Assert.True(m.Success, $"Replay summary line missing in output:\n{output}");
        return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    private static long ParseTotalDamage(string output)
    {
        var m = Regex.Match(output, @"dmg=(\d+)");
        Assert.True(m.Success, $"dmg= missing in output:\n{output}");
        return long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    [Trait("Category", "GameIntegration")]
    public async Task InputRecorderAndRoundtripReplay()
    {
        var (repoRoot, _) = LocateCli();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string savedDir = Path.Combine(repoRoot, "outputs", "saved logs");
        Directory.CreateDirectory(savedDir);

        string autoPath = Path.Combine(Path.GetTempPath(), $"stella-auto-rec-{Guid.NewGuid():N}.txt");
        string strippedPath = Path.Combine(Path.GetTempPath(), $"stella-stripped-{Guid.NewGuid():N}.txt");
        string replayInputPath = Path.Combine(Path.GetTempPath(), $"stella-rep-in-{Guid.NewGuid():N}.txt");
        string replayCastPath = Path.Combine(Path.GetTempPath(), $"stella-rep-cast-{Guid.NewGuid():N}.txt");

        try
        {
            var autoRes = await RunCliAsync("--team", "139,127,160", "--time-limit", "45", "--out", autoPath);
            Assert.True(autoRes.ExitCode == 0, $"[auto] exit={autoRes.ExitCode}:\n{autoRes.Output}");
            Assert.Contains("Completed in ", autoRes.Output);

            var autoEvents = File.ReadLines(autoPath).Where(l => l.StartsWith("{")).Select(JObject.Parse).ToArray();
            var inputEvents = autoEvents.Where(e => (string)e["Type"] == "Input").ToArray();
            Assert.Contains(inputEvents, e => (string)e["Kind"] == "Button");
            Assert.Contains(inputEvents, e => (string)e["Kind"] == "Assist");

            // Strip all Input lines to force legacy SkillCasts fallback.
            File.WriteAllLines(strippedPath, File.ReadLines(autoPath).Where(l => !l.Contains("\"Type\":\"Input\"")));

            var repResults = await Task.WhenAll(
                RunCliAsync("--team", "139,127,160", "--time-limit", "45", "--replay-inputs", autoPath, "--out", replayInputPath),
                RunCliAsync("--team", "139,127,160", "--time-limit", "45", "--replay-inputs", strippedPath, "--out", replayCastPath));

            Assert.True(repResults[0].ExitCode == 0, $"[InputEvents] exit={repResults[0].ExitCode}:\n{repResults[0].Output}");
            Assert.True(repResults[1].ExitCode == 0, $"[SkillCasts] exit={repResults[1].ExitCode}:\n{repResults[1].Output}");
            Assert.Contains("Replay [InputEvents,", repResults[0].Output);
            Assert.Contains("Replay [SkillCasts,", repResults[1].Output);

            var (exIn, totIn) = ParseReplayRatio(repResults[0].Output);
            var (exCast, totCast) = ParseReplayRatio(repResults[1].Output);
            Assert.True(totIn > 0 && (double)exIn / totIn >= 0.90, $"InputEvents rate too low: {exIn}/{totIn}\n{repResults[0].Output}");
            Assert.True(totCast > 0 && (double)exCast / totCast >= 0.90, $"SkillCasts rate too low: {exCast}/{totCast}\n{repResults[1].Output}");

            long autoDmg = ParseTotalDamage(autoRes.Output);
            long inDmg = ParseTotalDamage(repResults[0].Output);
            long castDmg = ParseTotalDamage(repResults[1].Output);
            Assert.True(autoDmg > 0 && inDmg > 0 && castDmg > 0);

            // Verify main-character button inputs and skills actually fired (not only assists).
            foreach (var (label, logPath) in new[] { ("InputEvents", replayInputPath), ("SkillCasts", replayCastPath) })
            {
                var repEvs = File.ReadLines(logPath).Where(l => l.StartsWith("{")).Select(JObject.Parse).ToArray();
                int mainPress = repEvs.Count(e => (string)e["Type"] == "Input" && (string)e["Kind"] == "Button" && (string)e["State"] == "Press" && (string)e["Key"] == "B");
                int mainSkillCasts = repEvs.Count(e => (string)e["Type"] == "Skill Cast" && ((int?)e["SkillId"] is 13931000 or 13931001));
                Assert.True(mainPress >= 3, $"[{label}] expected main B presses >= 3, got {mainPress}");
                Assert.True(mainSkillCasts >= 3, $"[{label}] expected main skill casts (13931000/01) >= 3, got {mainSkillCasts}");
            }
        }
        finally
        {
            foreach (var p in new[] { autoPath, strippedPath, replayInputPath, replayCastPath })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    [Fact]
    [Trait("Category", "GameIntegration")]
    public async Task MovementModeAffectsMovementGatedKit()
    {
        string syntheticLog = Path.Combine(Path.GetTempPath(), $"stella-syn-move-{Guid.NewGuid():N}.txt");
        string stillPath = Path.Combine(Path.GetTempPath(), $"stella-move-still-{Guid.NewGuid():N}.txt");
        string strafePath = Path.Combine(Path.GetTempPath(), $"stella-move-strafe-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllLines(syntheticLog, new[]
            {
                """{"Type":"Reset","Time":"00:00.000"}""",
                """{"Type":"Record","Time":"00:00.000","team":[119,127,160]}""",
                """{"Type":"Timer Start","Time":"00:00.000","TimeLeft":25}""",
                """{"Type":"Input","Time":"00:03.000","Kind":"Button","Key":"B","State":"Press"}""",
                """{"Type":"Input","Time":"00:03.100","Kind":"Button","Key":"B","State":"Cancel"}""",
                """{"Type":"Input","Time":"00:04.000","Kind":"Assist","Actor":"p:127","Key":"B"}"""
            });

            var results = await Task.WhenAll(
                RunCliAsync("--team", "119,127,160", "--time-limit", "25", "--replay-inputs", syntheticLog, "--replay-move", "still", "--out", stillPath),
                RunCliAsync("--team", "119,127,160", "--time-limit", "25", "--replay-inputs", syntheticLog, "--replay-move", "strafe", "--out", strafePath));

            Assert.True(results[0].ExitCode == 0, $"[still] exit={results[0].ExitCode}:\n{results[0].Output}");
            Assert.True(results[1].ExitCode == 0, $"[strafe] exit={results[1].ExitCode}:\n{results[1].Output}");

            var stillEvents = File.ReadLines(stillPath).Where(l => l.StartsWith("{")).Select(JObject.Parse).ToArray();
            var strafeEvents = File.ReadLines(strafePath).Where(l => l.StartsWith("{")).Select(JObject.Parse).ToArray();

            static int CountBuffAdds(JObject[] evs, int configId) =>
                evs.Count(e => (string)e["Type"] == "Buff" && (string)e["Action"] == "Add" && (int?)e["ConfigId"] == configId);
            static int CountMoveInputs(JObject[] evs, bool moving) =>
                evs.Count(e => (string)e["Type"] == "Input" && (string)e["Kind"] == "Move" && (bool?)e["Moving"] == moving);

            int stillMoveTrue = CountMoveInputs(stillEvents, true);
            int strafeMoveTrue = CountMoveInputs(strafeEvents, true);
            int stillFate2 = CountBuffAdds(stillEvents, 11980211);
            int strafeFate2 = CountBuffAdds(strafeEvents, 11980211);

            Assert.True(strafeMoveTrue >= stillMoveTrue && strafeMoveTrue > 0,
                $"Expected strafe to record moving inputs (still={stillMoveTrue}, strafe={strafeMoveTrue}).");
            Assert.True(strafeFate2 > stillFate2 || strafeEvents.Any(e => (string)e["Type"] == "Hit" &&
                    e["AttackerBuffs"]?["buffs"]?.Any(b => (int?)b["configId"] == 11980211) == true),
                $"Expected Nanoha movement buff 11980211 under strafe (stillAdds={stillFate2}, strafeAdds={strafeFate2}).");
        }
        finally
        {
            foreach (var p in new[] { syntheticLog, stillPath, strafePath })
                if (File.Exists(p)) File.Delete(p);
        }
    }
}
