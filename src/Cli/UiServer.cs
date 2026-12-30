using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StellaSoraHeadless.Host;

namespace StellaSoraHeadless.Cli;

/// <summary>
/// Lightweight loopback HTTP server providing a local web UI matching the Nebula Record Builder
/// and Log Viewer dark charcoal theme, with optional 2D schematic playback and MogHub upload.
/// </summary>
internal static class UiServer
{
    private static readonly Dictionary<int, string> ElementNames = new()
    {
        [1] = "Aqua", [2] = "Ignis", [3] = "Terra", [4] = "Ventus", [5] = "Lux", [6] = "Umbra"
    };

    private static readonly SemaphoreSlim RunLock = new(1, 1);
    private static volatile bool _running;

    public static int Run(HeadlessPaths paths, int port = 38500, bool openBrowser = true, string gameDir = null, string loggerDir = null)
    {
        string repoRoot = ResolveRepoRoot();
        string uiDir = Path.Combine(repoRoot, "src", "Ui");
        string savedDir = Path.Combine(repoRoot, "outputs", "saved logs");
        string tokensPath = Path.Combine(repoRoot, "outputs", ".hub-delete-tokens.json");
        Directory.CreateDirectory(savedDir);

        var meta = BuildMeta(repoRoot, paths);

        string prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        Console.WriteLine($"StellaSoraHeadless UI ready at {prefix}");
        Console.WriteLine($"Saved logs: {savedDir}");
        Console.WriteLine("Press Ctrl+C to stop.");

        if (openBrowser)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = OperatingSystem.IsLinux() ? "xdg-open" : prefix,
                    Arguments = OperatingSystem.IsLinux() ? prefix : "",
                    UseShellExecute = !OperatingSystem.IsLinux()
                });
            }
            catch { }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            try { listener.Stop(); } catch { }
        };

        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext http;
            try
            {
                http = listener.GetContext();
            }
            catch (HttpListenerException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(http, gameDir, loggerDir, uiDir, savedDir, tokensPath, meta));
        }

        return 0;
    }

    private static async Task HandleRequestAsync(
        HttpListenerContext http,
        string gameDir,
        string loggerDir,
        string uiDir,
        string savedDir,
        string tokensPath,
        JObject meta)
    {
        var req = http.Request;
        var resp = http.Response;
        string path = req.Url?.AbsolutePath ?? "/";

        try
        {
            if (req.HttpMethod == "GET" && path == "/api/status")
            {
                string hubUrl = HubUploader.NormalizeHubUrl(req.QueryString["hubUrl"]);
                JObject capsJson = null;
                try
                {
                    var caps = await HubUploader.CheckHubCapabilitiesAsync(hubUrl);
                    capsJson = new JObject
                    {
                        ["reachable"] = true,
                        ["supportsUnlisted"] = caps.SupportsUnlisted,
                        ["supportsSimulated"] = caps.SupportsSimulated,
                        ["maxUploadBytes"] = caps.MaxUploadBytes
                    };
                }
                catch (Exception ex)
                {
                    capsJson = new JObject
                    {
                        ["reachable"] = false,
                        ["supportsUnlisted"] = false,
                        ["supportsSimulated"] = false,
                        ["error"] = ex.Message
                    };
                }
                await WriteJsonAsync(resp, 200, new JObject
                {
                    ["ready"] = true,
                    ["running"] = _running,
                    ["defaultHubUrl"] = HubUploader.DefaultHubUrl,
                    ["hubCapabilities"] = capsJson,
                    ["savedDir"] = savedDir
                });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/meta")
            {
                await WriteJsonAsync(resp, 200, meta);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/parse")
            {
                var body = await ReadJsonBodyAsync(req);
                string nebula = (string)body["nebula"] ?? "";
                try
                {
                    var cfg = BuildImporter.ParseNebulaCommands(nebula);
                    var team = new JArray(cfg.Team.Select(c => new JObject
                    {
                        ["id"] = c.Id,
                        ["level"] = c.Level,
                        ["advance"] = c.Advance,
                        ["skills"] = new JArray(c.Skills),
                        ["talent"] = c.Talent,
                        ["affinity"] = c.Affinity,
                        ["emblemSlots"] = c.Emblems.Count(e => e != null && e.Length > 0)
                    }));
                    var discs = new JArray(cfg.Discs.Select(d => new JObject
                    {
                        ["id"] = d.Id,
                        ["level"] = d.Level,
                        ["phase"] = d.Phase,
                        ["star"] = d.Star
                    }));
                    await WriteJsonAsync(resp, 200, new JObject
                    {
                        ["ok"] = cfg.Team.Count > 0,
                        ["team"] = team,
                        ["discs"] = discs,
                        ["potentialCount"] = cfg.Potentials.Count,
                        ["noteCount"] = cfg.Notes.Count,
                        ["emblemCount"] = cfg.Team.Sum(c => c.Emblems.Count(e => e != null && e.Length > 0)),
                        ["error"] = cfg.Team.Count == 0 ? "No team characters parsed from command." : null
                    });
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(resp, 200, new JObject
                    {
                        ["ok"] = false,
                        ["error"] = ex.Message
                    });
                }
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/run")
            {
                var body = await ReadJsonBodyAsync(req);
                string nebula = (string)body["nebula"] ?? "";
                int timeLimit = Math.Clamp(body["timeLimit"]?.Value<int>() ?? 180, 5, 600);
                int toughnessPct = Math.Clamp(body["toughnessPct"]?.Value<int>() ?? 0, 0, 500);
                int seed = body["seed"]?.Value<int>() ?? 42;
                string ultTimeline = ((string)body["ultTimeline"] ?? "none").Trim();
                string wraithMode = ((string)body["wraithMode"] ?? "auto").Trim();
                bool recordSchematic = body["recordSchematic"]?.Value<bool>() ?? true;
                bool uploadToHub = body["uploadToHub"]?.Value<bool>() ?? false;
                bool unlisted = body["unlisted"]?.Value<bool>() ?? true;
                string hubUrl = HubUploader.NormalizeHubUrl((string)body["hubUrl"]);
                string title = ((string)body["title"] ?? "").Trim();
                string author = ((string)body["author"] ?? "StellaSoraHeadless").Trim();

                BuildConfig build;
                try
                {
                    build = BuildImporter.ParseNebulaCommands(nebula);
                    if (build.Team.Count == 0)
                        throw new InvalidOperationException("No team characters parsed from command.");
                    if (build.Discs.Count < 3)
                        throw new InvalidOperationException("At least 3 main discs are required.");
                    build.Stage.Mode = "ScoreBoss";
                    build.Stage.LevelId = 1;
                    build.Stage.TimeLimit = timeLimit;
                    build.Stage.ToughnessPct = toughnessPct;
                    build.Seed = seed;
                    if (!BuildImporter.TryParseUltTimeline(ultTimeline, out _))
                        throw new InvalidOperationException($"Invalid ultTimeline '{ultTimeline}'. Expected none, full, once, or three.");
                    build.UltTimeline = ultTimeline;
                    build.UltTimelineExplicit = true;
                    if (!BuildImporter.TryParseWraithMode(wraithMode, out _))
                        throw new InvalidOperationException($"Invalid wraithMode '{wraithMode}'. Expected auto, melee, or ranged.");
                    build.WraithMode = wraithMode;
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["ok"] = false, ["error"] = ex.Message });
                    return;
                }

                if (!await RunLock.WaitAsync(0))
                {
                    await WriteJsonAsync(resp, 409, new JObject { ["ok"] = false, ["error"] = "Another simulation is already running." });
                    return;
                }

                string slugTeam = string.Join("-", build.Team.Select(c => c.Id));
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string stem = $"{stamp}-ui-{slugTeam}";
                string logFile = stem + ".txt";
                string logPath = Path.Combine(savedDir, logFile);
                string replayFile = recordSchematic ? stem + ".replay.json" : null;
                string replayPath = replayFile != null ? Path.Combine(savedDir, replayFile) : null;

                string tmpNebula = Path.Combine(Path.GetTempPath(), $"stella-ui-{Guid.NewGuid():N}.nebula.txt");
                bool failed = true;
                bool completed = false;
                bool playerDefeated = false;
                int elapsedMs = 0;
                int frames = 0;
                double simSeconds = 0;
                int hitCount = 0;
                long totalDamage = 0;
                int replayFrames = 0;
                var diagnostics = new List<string>();
                var warnings = new List<string>();
                try
                {
                    _running = true;
                    await File.WriteAllTextAsync(tmpNebula, nebula, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                    var psi = new ProcessStartInfo("dotnet")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        WorkingDirectory = ResolveRepoRoot()
                    };
                    string cliDll = typeof(Program).Assembly.Location;
                    psi.ArgumentList.Add(cliDll);
                    psi.ArgumentList.Add("--nebula");
                    psi.ArgumentList.Add(tmpNebula);
                    psi.ArgumentList.Add("--out");
                    psi.ArgumentList.Add(logPath);
                    psi.ArgumentList.Add("--time-limit");
                    psi.ArgumentList.Add(timeLimit.ToString());
                    psi.ArgumentList.Add("--toughness");
                    psi.ArgumentList.Add(toughnessPct.ToString());
                    psi.ArgumentList.Add("--seed");
                    psi.ArgumentList.Add(seed.ToString());
                    psi.ArgumentList.Add("--ult-timeline");
                    psi.ArgumentList.Add(ultTimeline);
                    if (replayPath != null)
                    {
                        psi.ArgumentList.Add("--replay");
                        psi.ArgumentList.Add(replayPath);
                    }
                    if (!string.IsNullOrEmpty(gameDir))
                    {
                        psi.ArgumentList.Add("--game-dir");
                        psi.ArgumentList.Add(gameDir);
                    }
                    if (!string.IsNullOrEmpty(loggerDir))
                    {
                        psi.ArgumentList.Add("--logger-dir");
                        psi.ArgumentList.Add(loggerDir);
                    }

                    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start headless simulation subprocess.");
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    await proc.WaitForExitAsync();
                    string stdout = await stdoutTask;
                    string stderr = await stderrTask;

                    string statusText = "Failed";
                    var summaryRx = new Regex(@"^(Completed|Failed|Player defeated|Stopped before time limit) in (\d+) ms \| frames=(\d+) sim=([\d.]+)s hits=(\d+) dmg=(\d+)");
                    var replayRx = new Regex(@"Schematic replay.*?(\d+) frames");
                    foreach (var rawLine in (stdout + "\n" + stderr).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = rawLine.Trim();
                        var sm = summaryRx.Match(trimmed);
                        if (sm.Success)
                        {
                            statusText = sm.Groups[1].Value;
                            elapsedMs = int.Parse(sm.Groups[2].Value);
                            frames = int.Parse(sm.Groups[3].Value);
                            simSeconds = double.Parse(sm.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
                            hitCount = int.Parse(sm.Groups[5].Value);
                            totalDamage = long.Parse(sm.Groups[6].Value);
                            continue;
                        }
                        string diagLine = rawLine.StartsWith("  - ") ? rawLine.Substring(4) : trimmed;
                        if (!string.IsNullOrWhiteSpace(diagLine))
                            diagnostics.Add(diagLine);

                        var rm = replayRx.Match(diagLine);
                        if (rm.Success)
                            replayFrames = int.Parse(rm.Groups[1].Value);

                        bool isWarn = (diagLine.Contains("[Hydrator WARN]")
                            || diagLine.Contains("[Handoff WARN]")
                            || diagLine.Contains("[GameData WARN]")
                            || diagLine.Contains("[Unity ERROR]")
                            || (diagLine.Contains("[Hydrator]") && !diagLine.Contains("[Hydrator] Preload stale path miss")))
                            && !diagLine.Contains("Schematic replay");
                        if (isWarn)
                            warnings.Add(diagLine);
                    }

                    failed = proc.ExitCode != 0 || statusText == "Failed";
                    completed = !failed && statusText == "Completed";
                    playerDefeated = statusText == "Player defeated";
                }
                finally
                {
                    _running = false;
                    RunLock.Release();
                    try { if (File.Exists(tmpNebula)) File.Delete(tmpNebula); } catch { }
                }

                var summary = SummarizeLog(logPath, meta["chars"] as JObject);
                if (string.IsNullOrWhiteSpace(title))
                {
                    string lead = summary["teamNames"] is JArray tn && tn.Count > 0 ? string.Join(" / ", tn.Select(x => (string)x)) : slugTeam;
                    title = $"Sim {lead} ({timeLimit}s)";
                }

                JObject uploadObj = null;
                string uploadError = null;
                if (uploadToHub && !failed)
                {
                    try
                    {
                        var up = await HubUploader.UploadAsync(logPath, new HubUploadOptions
                        {
                            HubUrl = hubUrl,
                            Title = title,
                            Author = author,
                            Unlisted = unlisted,
                            Simulated = true,
                            TokensFilePath = tokensPath
                        });
                        uploadObj = new JObject
                        {
                            ["id"] = up.Id,
                            ["slug"] = up.Slug,
                            ["url"] = up.Url,
                            ["openUrl"] = BuildOpenUrl(up),
                            ["hubUrl"] = hubUrl,
                            ["isUnlisted"] = up.IsUnlisted,
                            ["isSimulated"] = up.IsSimulated
                        };
                    }
                    catch (Exception ex)
                    {
                        uploadError = ex.Message;
                    }
                }

                await WriteJsonAsync(resp, 200, new JObject
                {
                    ["ok"] = !failed,
                    ["failed"] = failed,
                    ["completed"] = completed,
                    ["playerDefeated"] = playerDefeated,
                    ["elapsedMs"] = elapsedMs,
                    ["frames"] = frames,
                    ["simSeconds"] = Math.Round(simSeconds, 2),
                    ["hitCount"] = hitCount,
                    ["totalDamage"] = totalDamage,
                    ["logFile"] = logFile,
                    ["replayFile"] = replayFile != null && File.Exists(replayPath) ? replayFile : null,
                    ["replayFrames"] = replayFrames,
                    ["summary"] = summary,
                    ["warnings"] = new JArray(warnings),
                    ["diagnostics"] = new JArray(diagnostics),
                    ["upload"] = uploadObj,
                    ["uploadError"] = uploadError
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/upload")
            {
                var body = await ReadJsonBodyAsync(req);
                string file = (string)body["file"] ?? "";
                if (!IsSafeSavedFile(file, ".txt"))
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["ok"] = false, ["error"] = "Invalid log file name." });
                    return;
                }
                string logPath = Path.Combine(savedDir, file);
                if (!File.Exists(logPath))
                {
                    await WriteJsonAsync(resp, 404, new JObject { ["ok"] = false, ["error"] = "Log file not found." });
                    return;
                }
                string hubUrl = HubUploader.NormalizeHubUrl((string)body["hubUrl"]);
                string title = ((string)body["title"] ?? Path.GetFileNameWithoutExtension(file)).Trim();
                string author = ((string)body["author"] ?? "StellaSoraHeadless").Trim();
                bool unlisted = body["unlisted"]?.Value<bool>() ?? true;
                try
                {
                    var up = await HubUploader.UploadAsync(logPath, new HubUploadOptions
                    {
                        HubUrl = hubUrl,
                        Title = title,
                        Author = author,
                        Unlisted = unlisted,
                        Simulated = true,
                        TokensFilePath = tokensPath
                    });
                    await WriteJsonAsync(resp, 200, new JObject
                    {
                        ["ok"] = true,
                        ["id"] = up.Id,
                        ["slug"] = up.Slug,
                        ["url"] = up.Url,
                        ["openUrl"] = BuildOpenUrl(up),
                        ["hubUrl"] = hubUrl,
                        ["isUnlisted"] = up.IsUnlisted,
                        ["isSimulated"] = up.IsSimulated
                    });
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["ok"] = false, ["error"] = ex.Message });
                }
                return;
            }

            if (req.HttpMethod == "PATCH" && path == "/api/hub-visibility")
            {
                var body = await ReadJsonBodyAsync(req);
                string hubUrl = HubUploader.NormalizeHubUrl((string)body["hubUrl"]);
                string id = ((string)body["id"] ?? "").Trim();
                bool unlisted = body["unlisted"]?.Value<bool>() ?? true;
                if (string.IsNullOrEmpty(id))
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["ok"] = false, ["error"] = "Missing log id." });
                    return;
                }
                try
                {
                    var res = await HubUploader.SetVisibilityAsync(hubUrl, id, unlisted, tokensPath);
                    await WriteJsonAsync(resp, 200, new JObject
                    {
                        ["ok"] = true,
                        ["id"] = id,
                        ["isUnlisted"] = res["is_unlisted"]?.Value<bool>() ?? unlisted,
                        ["url"] = res["url"] != null ? $"{hubUrl}{(string)res["url"]}" : null
                    });
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["ok"] = false, ["error"] = ex.Message });
                }
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/runs")
            {
                var files = new DirectoryInfo(savedDir)
                    .EnumerateFiles("*.txt")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(50)
                    .Select(f =>
                    {
                        string replayName = Path.GetFileNameWithoutExtension(f.Name) + ".replay.json";
                        bool hasReplay = File.Exists(Path.Combine(savedDir, replayName));
                        return new JObject
                        {
                            ["file"] = f.Name,
                            ["sizeBytes"] = f.Length,
                            ["mtimeUtc"] = f.LastWriteTimeUtc.ToString("o"),
                            ["hasReplay"] = hasReplay,
                            ["replayFile"] = hasReplay ? replayName : null
                        };
                    });
                await WriteJsonAsync(resp, 200, new JObject { ["runs"] = new JArray(files) });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/replay")
            {
                string file = req.QueryString["file"] ?? "";
                if (!IsSafeSavedFile(file, ".replay.json"))
                {
                    await WriteJsonAsync(resp, 400, new JObject { ["error"] = "Invalid replay file name." });
                    return;
                }
                string full = Path.Combine(savedDir, file);
                if (!File.Exists(full))
                {
                    await WriteJsonAsync(resp, 404, new JObject { ["error"] = "Replay file not found." });
                    return;
                }
                byte[] bytes = await File.ReadAllBytesAsync(full);
                resp.StatusCode = 200;
                resp.ContentType = "application/json; charset=utf-8";
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes);
                resp.Close();
                return;
            }

            if (req.HttpMethod == "GET")
            {
                string rel = path == "/" ? "index.html" : path.TrimStart('/');
                if (rel.Contains("..") || rel.Contains('\\'))
                {
                    resp.StatusCode = 400;
                    resp.Close();
                    return;
                }
                string full = Path.GetFullPath(Path.Combine(uiDir, rel));
                string rootFull = Path.GetFullPath(uiDir);
                if (!full.StartsWith(rootFull, StringComparison.Ordinal) || !File.Exists(full))
                {
                    resp.StatusCode = 404;
                    resp.Close();
                    return;
                }
                byte[] bytes = await File.ReadAllBytesAsync(full);
                resp.StatusCode = 200;
                resp.ContentType = ContentTypeFor(full);
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes);
                resp.Close();
                return;
            }

            resp.StatusCode = 405;
            resp.Close();
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(resp, 500, new JObject { ["ok"] = false, ["error"] = ex.Message });
            }
            catch { }
        }
    }

    private static string BuildOpenUrl(HubUploadResult up)
    {
        // Hand off ONLY the per-log token so Log Viewer merges it silently without clobbering any existing owner key.
        var tokenMap = new JObject { [up.Id] = up.DeleteToken };
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(tokenMap.ToString(Formatting.None)))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return $"{up.Url}#tokens={b64}";
    }

    private static bool IsSafeSavedFile(string name, string requiredSuffix)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (Path.GetFileName(name) != name) return false;
        if (name.Contains("..") || name.Contains('/') || name.Contains('\\')) return false;
        return name.EndsWith(requiredSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static JObject SummarizeLog(string logPath, JObject charsMeta)
    {
        var dmgByAtt = new Dictionary<string, long>(StringComparer.Ordinal);
        long totalDmg = 0;
        int hits = 0;
        int casts = 0;
        double minT = double.MaxValue, maxT = 0;
        var teamIds = new List<int>();

        if (File.Exists(logPath))
        {
            foreach (string line in File.ReadLines(logPath))
            {
                if (line.Length == 0 || line[0] != '{') continue;
                JObject ev;
                try { ev = JObject.Parse(line); }
                catch { continue; }
                string type = (string)ev["Type"];
                if (type == "Record" && ev["team"] is JArray tm)
                {
                    teamIds = tm.Select(x => x.Value<int>()).ToList();
                }
                else if (type == "Skill Cast")
                {
                    casts++;
                }
                else if (type == "Hit")
                {
                    long d = ev["DamageParams"]?["finalDamage"]?.Value<long>() ?? 0L;
                    string att = (string)ev["Attacker"] ?? "?";
                    // Roll summons into owner character ID via HitConfig.hitDamageId prefix when possible.
                    if (att.StartsWith("e:", StringComparison.Ordinal) && ev["HitConfig"]?["hitDamageId"] is JToken hdid)
                    {
                        int cid = hdid.Value<int>() / 1_000_000;
                        if (cid >= 100 && cid < 1000) att = $"p:{cid}";
                    }
                    dmgByAtt[att] = dmgByAtt.GetValueOrDefault(att) + d;
                    totalDmg += d;
                    hits++;
                    double t = ParseLogTime((string)ev["Time"]);
                    if (t < minT) minT = t;
                    if (t > maxT) maxT = t;
                }
            }
        }

        double span = maxT > minT && minT < double.MaxValue ? maxT - minT : 0;
        var attackers = new JArray(dmgByAtt
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new JObject
            {
                ["id"] = kv.Key,
                ["damage"] = kv.Value,
                ["sharePct"] = totalDmg > 0 ? Math.Round(kv.Value * 100.0 / totalDmg, 1) : 0.0
            }));

        var teamNames = new JArray(teamIds.Select(id =>
            (string)charsMeta?[id.ToString()]?["name"] ?? id.ToString()));

        return new JObject
        {
            ["hits"] = hits,
            ["casts"] = casts,
            ["totalDamage"] = totalDmg,
            ["spanSeconds"] = Math.Round(span, 2),
            ["dps"] = span > 0 ? Math.Round(totalDmg / span, 0) : totalDmg,
            ["teamIds"] = new JArray(teamIds),
            ["teamNames"] = teamNames,
            ["attackers"] = attackers
        };
    }

    private static double ParseLogTime(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var m = Regex.Match(s, @"^(?:(\d+):)?(\d+(?:\.\d+)?)$");
        if (!m.Success) return 0;
        double mins = m.Groups[1].Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        double secs = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        return mins * 60.0 + secs;
    }

    private static Dictionary<int, string> LoadCharacterColors(string repoRoot)
    {
        var colors = new Dictionary<int, string>();
        string[] candidates =
        {
            Path.GetFullPath(Path.Combine(repoRoot, "..", "dll", "Stella-Sora-Combat-Logger", "Log Viewer", "mogsData", "ss-lua", "Lua", "Game", "UI", "Avg", "_en", "Preset", "AvgCharacter.lua")),
            Path.GetFullPath(Path.Combine(repoRoot, "..", "StellaSoraData Makostar", "Lua", "Game", "UI", "Avg", "_en", "Preset", "AvgCharacter.lua"))
        };
        string path = candidates.FirstOrDefault(File.Exists);
        if (path == null) return colors;

        var idPattern = new Regex(@"^\s*id\s*=\s*""avg1_([0-9]+)""");
        var colorPattern = new Regex(@"^\s*name_bg_color\s*=\s*""(#[0-9a-fA-F]{6})""");
        string currentId = null;
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                string trimmed = line.TrimStart(' ', '\t', '\r');
                if (trimmed.StartsWith('{') || trimmed.StartsWith('}'))
                {
                    currentId = null;
                    continue;
                }
                var idMatch = idPattern.Match(line);
                if (idMatch.Success)
                {
                    currentId = idMatch.Groups[1].Value;
                    continue;
                }
                if (currentId != null)
                {
                    var colorMatch = colorPattern.Match(line);
                    if (colorMatch.Success && int.TryParse(currentId, out int cid))
                        colors[cid] = colorMatch.Groups[1].Value;
                }
            }
        }
        catch { }
        return colors;
    }

    private static string ReadLangJson(HeadlessPaths paths, string fileName)
    {
        if (paths != null && !string.IsNullOrWhiteSpace(paths.DataArcxPath) && File.Exists(paths.DataArcxPath))
        {
            try
            {
                using var arcx = new DataArcxLoader(paths.DataArcxPath);
                string text = arcx.ReadTextDecrypted($"language/en_US/{fileName}");
                if (!string.IsNullOrEmpty(text))
                    return text;
            }
            catch { }
        }
        if (paths != null && !string.IsNullOrWhiteSpace(paths.EnLangDir))
        {
            string fallback = Path.Combine(paths.EnLangDir, fileName);
            if (File.Exists(fallback))
                return File.ReadAllText(fallback);
        }
        return null;
    }

    private static JObject BuildMeta(string repoRoot, HeadlessPaths paths)
    {
        var chars = new JObject();
        var langNames = new Dictionary<int, string>();
        var charColors = LoadCharacterColors(repoRoot);
        string charJson = ReadLangJson(paths, "Character.json");
        if (!string.IsNullOrEmpty(charJson))
        {
            try
            {
                var lang = JObject.Parse(charJson);
                foreach (var p in lang.Properties())
                {
                    var parts = p.Name.Split('.');
                    if (parts.Length == 3 && parts[0] == "Character" && parts[2] == "1" && int.TryParse(parts[1], out int cid))
                        langNames[cid] = (string)p.Value;
                }
            }
            catch { }
        }

        string catalogPath = Path.Combine(repoRoot, "outputs", "catalog.json");
        if (File.Exists(catalogPath))
        {
            try
            {
                var cat = JObject.Parse(File.ReadAllText(catalogPath));
                if (cat["characters"] is JArray arr)
                {
                    foreach (var c in arr.OfType<JObject>())
                    {
                        int id = c["id"]?.Value<int>() ?? 0;
                        if (id <= 0) continue;
                        int eet = c["eet"]?.Value<int>() ?? 0;
                        var obj = new JObject
                        {
                            ["name"] = langNames.GetValueOrDefault(id, id.ToString()),
                            ["element"] = ElementNames.GetValueOrDefault(eet, "Other")
                        };
                        if (charColors.TryGetValue(id, out string color))
                            obj["color"] = color;
                        chars[id.ToString()] = obj;
                    }
                }
            }
            catch { }
        }
        else
        {
            foreach (var kv in langNames)
            {
                var obj = new JObject { ["name"] = kv.Value, ["element"] = "Other" };
                if (charColors.TryGetValue(kv.Key, out string color))
                    obj["color"] = color;
                chars[kv.Key.ToString()] = obj;
            }
        }

        var discs = new JObject();
        string discJson = ReadLangJson(paths, "Disc.json");
        if (!string.IsNullOrEmpty(discJson))
        {
            try
            {
                var lang = JObject.Parse(discJson);
                foreach (var p in lang.Properties())
                {
                    var parts = p.Name.Split('.');
                    if (parts.Length == 3 && parts[0] == "Disc" && parts[2] == "1" && int.TryParse(parts[1], out int did))
                        discs[did.ToString()] = (string)p.Value;
                }
            }
            catch { }
        }

        string samplePath = Path.Combine(repoRoot, "outputs", "builds", "team127-125-107.nebula.txt");
        string sample = File.Exists(samplePath) ? File.ReadAllText(samplePath).Trim() : "";

        return new JObject
        {
            ["chars"] = chars,
            ["discs"] = discs,
            ["sampleNebula"] = sample
        };
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Ui")))
                return dir.FullName;
            dir = dir.Parent;
        }
        dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Ui")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static async Task<JObject> ReadJsonBodyAsync(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
        string text = await sr.ReadToEndAsync();
        return string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, JObject payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
        resp.StatusCode = status;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        _ => "application/octet-stream"
    };
}
