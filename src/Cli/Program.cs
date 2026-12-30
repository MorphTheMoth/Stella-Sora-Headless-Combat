using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using StellaSoraHeadless.Host;

namespace StellaSoraHeadless.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        string buildJsonPath = GetArg(args, "--build");
        string nebulaPath = GetArg(args, "--nebula");
        string fromLogPath = GetArg(args, "--from-log");
        string teamArg = GetArg(args, "--team");
        string discsArg = GetArg(args, "--discs");
        string discArg = GetArg(args, "--disc");
        string stageArg = GetArg(args, "--stage");
        string potsArg = GetArg(args, "--potentials");
        string notesArg = GetArg(args, "--notes");
        string emblemArg = GetArg(args, "--emblem");
        string levelArg = GetArg(args, "--level");
        string advanceArg = GetArg(args, "--advance");
        string skillsArg = GetArg(args, "--skills");
        string talentArg = GetArg(args, "--talent");
        string affinityArg = GetArg(args, "--affinity");
        string explicitOut = GetArg(args, "--out");
        string outPath = explicitOut ?? "outputs/ss_jsonlog.txt";
        string gameDir = GetArg(args, "--game-dir");
        string loggerDir = GetArg(args, "--logger-dir");
        string toughnessArg = GetArg(args, "--toughness");
        string timeLimitArg = GetArg(args, "--time-limit");
        string seedArg = GetArg(args, "--seed");
        string ultTimelineArg = GetArg(args, "--ult-timeline");
        string replayInputsArg = GetArg(args, "--replay-inputs") ?? GetArg(args, "--replay-casts");
        bool followLog = args.Contains("--follow-log", StringComparer.OrdinalIgnoreCase);
        string replayMoveArg = GetArg(args, "--replay-move");
        string wraithModeArg = GetArg(args, "--wraith-mode");
        int? maxFrames = int.TryParse(GetArg(args, "--max-frames"), out int mf) ? mf : null;
        bool traceStubs = args.Contains("--trace-stubs", StringComparer.OrdinalIgnoreCase);
        bool dumpCatalog = args.Contains("--dump-catalog", StringComparer.OrdinalIgnoreCase);
        bool uiMode = args.Contains("--ui", StringComparer.OrdinalIgnoreCase);
        bool noOpen = args.Contains("--no-open", StringComparer.OrdinalIgnoreCase);
        int uiPort = int.TryParse(GetArg(args, "--port"), out int parsedPort) && parsedPort > 0 ? parsedPort : 38500;
        string replayPath = GetArg(args, "--replay");
        bool uploadToHub = args.Contains("--upload", StringComparer.OrdinalIgnoreCase);
        bool uploadPublic = args.Contains("--public", StringComparer.OrdinalIgnoreCase);
        string hubUrlArg = GetArg(args, "--hub-url");
        string titleArg = GetArg(args, "--title");
        string authorArg = GetArg(args, "--author");

        var paths = HeadlessPaths.FromDefaults(gameDir, loggerDir);
        if (uiMode)
            return UiServer.Run(paths, uiPort, openBrowser: !noOpen, gameDir: gameDir, loggerDir: loggerDir);
        if (dumpCatalog)
        {
            if (!GameDataController.Instance.loaded)
                GameDataController.Instance.OpenArchive(paths.DataArcxPath);
            var ctx = HotfixLoadContext.Load(paths);
            string json = BuildImporter.DumpCatalogJson(ctx.HotfixAssembly);
            if (!string.IsNullOrEmpty(explicitOut))
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(explicitOut));
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(explicitOut, json);
            }
            else
            {
                Console.WriteLine(json);
            }
            return 0;
        }

        BuildConfig build;

        if (!string.IsNullOrEmpty(buildJsonPath))
        {
            build = BuildImporter.LoadJson(buildJsonPath);
        }
        else if (!string.IsNullOrEmpty(nebulaPath))
        {
            build = BuildImporter.ParseNebulaCommands(File.ReadAllText(nebulaPath));
        }
        else if (!string.IsNullOrEmpty(fromLogPath))
        {
            build = BuildImporter.FromCombatLog(fromLogPath);
        }
        else if (!string.IsNullOrEmpty(teamArg))
        {
            var chars = teamArg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            var discs = string.IsNullOrEmpty(discsArg)
                ? null
                : discsArg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            build = BuildImporter.FromQuickTeam(chars, discs);
        }
        else
        {
            Console.Error.WriteLine("Error: specify --build <file.json>, --nebula <file.txt>, --from-log <file.sslog.gz|.txt>, or --team <c1,c2,c3>.");
            return 1;
        }

        try
        {
            foreach (var kv in ParsePairs(potsArg)) build.Potentials[kv.Key] = kv.Value;
            foreach (var kv in ParsePairs(notesArg)) build.Notes[kv.Key] = kv.Value;
            bool globalTalent = int.TryParse(talentArg, out int globalTalentVal);
            var perCharTalent = globalTalent
                ? new Dictionary<int, int>()
                : ParsePairs(talentArg).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var cb in build.Team)
            {
                if (int.TryParse(levelArg, out int lv)) cb.Level = lv;
                if (int.TryParse(advanceArg, out int adv)) cb.Advance = adv;
                if (int.TryParse(skillsArg, out int sk)) cb.Skills = new[] { sk, sk, sk, sk };
                if (globalTalent) cb.Talent = globalTalentVal;
                else if (perCharTalent.TryGetValue(cb.Id, out int tl)) cb.Talent = tl;
                if (int.TryParse(affinityArg, out int af)) cb.Affinity = af;
            }
            // --emblem "charId:slot:a1,a2,a3,a4;charId:slot:..."
            foreach (var spec in (emblemArg ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = spec.Split(':');
                if (parts.Length != 3) throw new FormatException(spec);
                int cid = int.Parse(parts[0]), slot = int.Parse(parts[1]);
                if (slot <= 0) throw new FormatException(spec);
                var cb = build.Team.FirstOrDefault(c => c.Id == cid) ?? throw new FormatException($"emblem char {cid} not in team");
                while (cb.Emblems.Count < slot) cb.Emblems.Add(Array.Empty<int>());
                cb.Emblems[slot - 1] = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            }
            // --disc "id:lv[:phase[:star]],id:lv..."
            foreach (var spec in (discArg ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = spec.Split(':');
                if (parts.Length < 2 || parts.Length > 4) throw new FormatException(spec);
                int did = int.Parse(parts[0]), lv = int.Parse(parts[1]);
                if (did <= 0 || lv <= 0) throw new FormatException(spec);
                int? phase = parts.Length >= 3 ? int.Parse(parts[2]) : null;
                int? star = parts.Length >= 4 ? int.Parse(parts[3]) : null;
                if ((phase.HasValue && phase.Value < 0) || (star.HasValue && star.Value < 0)) throw new FormatException(spec);
                var db = build.Discs.FirstOrDefault(d => d.Id == did);
                if (db == null)
                {
                    db = new DiscBuild { Id = did };
                    build.Discs.Add(db);
                }
                db.Level = lv;
                db.ImportedAttrs = null;
                if (phase.HasValue) db.Phase = phase.Value;
                if (star.HasValue) db.Star = star.Value;
            }
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"Error: bad --potentials/--notes/--emblem/--disc value ({ex.Message}).");
            return 1;
        }

        if (stageArg != null)
        {
            var sp = stageArg.Split(':', 2);
            if (sp.Length != 2 || !sp[0].Equals("scoreboss", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(sp[1], out int lid) || lid <= 0)
            {
                Console.Error.WriteLine("Error: --stage must be scoreboss:<positive level id>.");
                return 1;
            }
            build.Stage.Mode = "ScoreBoss";
            build.Stage.LevelId = lid;
        }
        if (toughnessArg != null)
        {
            if (!int.TryParse(toughnessArg, out int toughness)) { Console.Error.WriteLine("Error: invalid --toughness."); return 1; }
            build.Stage.ToughnessPct = toughness;
        }
        if (timeLimitArg != null)
        {
            if (!int.TryParse(timeLimitArg, out int timeLimit) || timeLimit <= 0) { Console.Error.WriteLine("Error: --time-limit must be positive."); return 1; }
            build.Stage.TimeLimit = timeLimit;
        }
        if (seedArg != null)
        {
            if (!int.TryParse(seedArg, out int seed)) { Console.Error.WriteLine("Error: invalid --seed."); return 1; }
            build.Seed = seed;
        }
        if (ultTimelineArg != null)
        {
            if (!BuildImporter.TryParseUltTimeline(ultTimelineArg, out _))
            {
                Console.Error.WriteLine("Error: invalid --ult-timeline (expected none|full|once|three, or notl|tl|everyTime|dayOnce|dayThree).");
                return 1;
            }
            build.UltTimeline = ultTimelineArg;
            build.UltTimelineExplicit = true;
        }
        if (!string.IsNullOrWhiteSpace(replayInputsArg))
            build.ReplayLogPath = replayInputsArg;
        else if (followLog)
        {
            if (string.IsNullOrWhiteSpace(fromLogPath))
            {
                Console.Error.WriteLine("Error: --follow-log requires --from-log <file>.");
                return 1;
            }
            build.ReplayLogPath = fromLogPath;
        }
        if (replayMoveArg != null)
        {
            if (!LogInputReplayParser.TryParseReplayMoveMode(replayMoveArg, out _))
            {
                Console.Error.WriteLine("Error: invalid --replay-move (expected auto|still|strafe).");
                return 1;
            }
            build.ReplayMoveMode = replayMoveArg;
        }
        if (wraithModeArg != null)
        {
            if (!BuildImporter.TryParseWraithMode(wraithModeArg, out _))
            {
                Console.Error.WriteLine("Error: invalid --wraith-mode (expected auto|melee|ranged).");
                return 1;
            }
            build.WraithMode = wraithModeArg;
        }

        var res = SimulationRunner.Run(build, paths, outPath, maxFrames: maxFrames, traceStubs: traceStubs, replayOutputPath: replayPath);
        string status = res.Failed ? "Failed" : res.PlayerDefeated ? "Player defeated" : res.Completed ? "Completed" : "Stopped before time limit";
        Console.WriteLine($"{status} in {res.Elapsed.TotalMilliseconds:F0} ms | frames={res.FramesSimulated} sim={res.SimulatedSeconds:F2}s hits={res.HitCount} dmg={res.TotalDamage} out={res.OutputLogPath}");
        if (!string.IsNullOrEmpty(res.ReplayOutputPath))
            Console.WriteLine($"  - Schematic replay written: {res.ReplayFrames} frames -> {res.ReplayOutputPath}");
        foreach (var d in res.Diagnostics)
            Console.WriteLine($"  - {d}");
        if (uploadToHub && !res.Failed)
        {
            try
            {
                var up = HubUploader.UploadAsync(res.OutputLogPath, new HubUploadOptions
                {
                    HubUrl = hubUrlArg ?? HubUploader.DefaultHubUrl,
                    Title = titleArg ?? $"Sim {string.Join("-", build.Team.Select(c => c.Id))} ({build.Stage.TimeLimit}s)",
                    Author = authorArg ?? "StellaSoraHeadless",
                    Unlisted = !uploadPublic,
                    Simulated = true
                }).GetAwaiter().GetResult();
                Console.WriteLine($"  - Uploaded to MogHub ({(up.IsUnlisted ? "unlisted" : "public")}, simulated): {up.Url}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: MogHub upload failed: {ex.Message}");
                return 1;
            }
        }
        return res.Failed ? 1 : 0;
    }

    private static IEnumerable<KeyValuePair<int, int>> ParsePairs(string arg)
    {
        foreach (var tok in (arg ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = tok.Split(':');
            if (kv.Length != 2) throw new FormatException(tok);
            yield return new(int.Parse(kv[0]), int.Parse(kv[1]));
        }
    }

    private static string GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            StellaSoraHeadless — live Hotfix.dll headless combat simulator
            Usage:
              --build <file.json>     Canonical BuildConfig JSON
              --nebula <file.txt>     Nebula-Record-Builder command block
              --from-log <file>       Import build from .sslog.gz or NDJSON .txt log Record
              --team <c1,c2,c3>       Quick team preset (optional --discs <d1,...>)
              --disc <id:lv[:p[:s]],> Override/add disc level, optional phase and star
              --potentials <id:lv,..> Potentials (applied to any input mode; ids belong to team chars)
              --notes <id:cnt,..>     Sub-note counts (e.g. 90016:20)
              --emblem <c:slot:a1,a2,a3,a4;..>  Emblem affixes per char slot (1-3)
              --level/--advance/--skills/--affinity <int>  Override all team chars
              --talent <int|c:t,..>   Override all chars or per-char (e.g. 107:5,160:0,113:5)
              --stage <scoreboss:1>   Stage selector (default: scoreboss:1)
              --toughness <int>       Dummy 1 toughness % (default: 0 = OFF)
              --time-limit <int>      Fight duration seconds (default: 180)
              --seed <int>            TSRandom seed (default: 42)
              --ult-timeline <mode>   Ult animation variant: none (NoTL, default), full (TL), once (dayOnce), three (dayThree)
              --replay-inputs <file>  Replay recorded Input events or legacy Skill Casts from .sslog.gz/.txt
              --replay-casts <file>   Alias for --replay-inputs
              --follow-log            Shorthand to replay inputs/casts from the --from-log file
              --replay-move <mode>    Movement mode during replay: auto (default), still, strafe
              --wraith-mode <mode>    Wraith (143) range positioning: auto (default), melee, ranged
              --max-frames <int>      Stop LockStep loop after N frames
              --trace-stubs           Record and report called ShimCompleter stubs
              --dump-catalog          Dump live game catalog JSON (chars, discs, notes, potentials)
              --out <path>            Output ss_jsonlog.txt path (default: outputs/ss_jsonlog.txt)
              --replay <path.json>    Write optional 10 Hz schematic replay JSON
              --upload                Compact & upload log to MogHub (unlisted by default)
              --public                When used with --upload, list publicly on MogHub
              --hub-url <url>         Override MogHub URL (default: https://hub.morphina.moe)
              --title <text>          Title for MogHub upload
              --author <text>         Author name for MogHub upload
              --ui                    Launch local Web UI (optional --port 38500 --no-open)
              --game-dir <path>       Override live Stella Sora install path
              --logger-dir <path>     Override Stella-Sora-Combat-Logger path
            """);
    }
}
