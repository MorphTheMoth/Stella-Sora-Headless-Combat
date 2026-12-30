using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace StellaSoraHeadless.Host;

public sealed record HubCapabilities(bool Hosted, bool SupportsUnlisted, bool SupportsSimulated, long MaxUploadBytes);

public sealed class HubUploadOptions
{
    public string HubUrl { get; set; } = HubUploader.DefaultHubUrl;
    public string Title { get; set; } = "Simulated Run";
    public string Author { get; set; } = "StellaSoraHeadless";
    public string Notes { get; set; } = "";
    public bool Unlisted { get; set; } = true;
    public bool Simulated { get; set; } = true;
    public string TokensFilePath { get; set; } = Path.Combine("outputs", ".hub-delete-tokens.json");
}

public sealed record HubUploadResult(string Id, string Slug, string Url, bool IsUnlisted, bool IsSimulated, string DeleteToken);

/// <summary>
/// Uploads compacted sslog-v1 combat logs directly to MogHub (hub.morphina.moe or local instance)
/// using the same owner token format (.hub-delete-tokens.json) as Log Viewer.
/// </summary>
public static class HubUploader
{
    public const string DefaultHubUrl = "https://hub.morphina.moe";
    private const string OwnerTokenKey = "__hub_owner_token__";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static string NormalizeHubUrl(string hubUrl)
    {
        string url = string.IsNullOrWhiteSpace(hubUrl) ? DefaultHubUrl : hubUrl.Trim();
        return url.TrimEnd('/');
    }

    public static async Task<HubCapabilities> CheckHubCapabilitiesAsync(string hubUrl = DefaultHubUrl)
    {
        string baseUrl = NormalizeHubUrl(hubUrl);
        using var resp = await Http.GetAsync($"{baseUrl}/api/hub/info");
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync();
        var obj = JObject.Parse(body);
        return new HubCapabilities(
            Hosted: obj["hosted"]?.Value<bool>() ?? false,
            SupportsUnlisted: obj["supports_unlisted"]?.Value<bool>() ?? false,
            SupportsSimulated: obj["supports_simulated"]?.Value<bool>() ?? false,
            MaxUploadBytes: obj["max_upload_bytes"]?.Value<long>() ?? (10L * 1024 * 1024));
    }

    public static async Task<HubUploadResult> UploadAsync(string logTxtPath, HubUploadOptions opts)
    {
        if (opts == null) throw new ArgumentNullException(nameof(opts));
        string baseUrl = NormalizeHubUrl(opts.HubUrl);

        HubCapabilities caps;
        try
        {
            caps = await CheckHubCapabilitiesAsync(baseUrl);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not reach MogHub at {baseUrl}: {ex.Message}", ex);
        }

        if (opts.Unlisted && !caps.SupportsUnlisted)
        {
            throw new InvalidOperationException(
                "Target MogHub does not yet support unlisted uploads; deploy updated hub-server first or uncheck Hidden.");
        }

        byte[] gzBytes = SslogCompactor.CompactFileToGzipBytes(logTxtPath);
        if (gzBytes.Length > caps.MaxUploadBytes)
            throw new InvalidOperationException($"Compacted log ({gzBytes.Length / 1024} KB) exceeds hub limit ({caps.MaxUploadBytes / (1024 * 1024)} MB).");

        string ownerToken = GetOrCreateOwnerToken(opts.TokensFilePath);
        string title = string.IsNullOrWhiteSpace(opts.Title) ? "Simulated Run" : opts.Title.Trim();
        string author = string.IsNullOrWhiteSpace(opts.Author) ? "StellaSoraHeadless" : opts.Author.Trim();
        string fileName = Path.GetFileNameWithoutExtension(logTxtPath) + ".sslog.gz";

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(author), "author");
        if (!string.IsNullOrWhiteSpace(opts.Notes))
            form.Add(new StringContent(opts.Notes.Trim()), "notes");
        form.Add(new StringContent(opts.Unlisted ? "true" : "false"), "unlisted");
        form.Add(new StringContent(opts.Simulated ? "true" : "false"), "simulated");

        var fileContent = new ByteArrayContent(gzBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        form.Add(fileContent, "file", fileName);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/hub/logs") { Content = form };
        req.Headers.Add("X-Delete-Token", ownerToken);

        using var resp = await Http.SendAsync(req);
        string respText = await resp.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(respText) ? new JObject() : JObject.Parse(respText);
        if (!resp.IsSuccessStatusCode)
        {
            string err = (string)json["error"] ?? $"HTTP {(int)resp.StatusCode}";
            throw new InvalidOperationException($"MogHub upload failed: {err}");
        }

        string id = (string)json["id"] ?? throw new InvalidOperationException("MogHub upload response missing 'id'.");
        string relUrl = (string)json["url"] ?? $"/log/{id}";
        string slug = (string)json["log"]?["slug"] ?? id;
        bool isUnlisted = json["log"]?["is_unlisted"]?.Value<bool>() ?? opts.Unlisted;
        bool isSimulated = json["log"]?["is_simulated"]?.Value<bool>() ?? opts.Simulated;
        string deleteToken = (string)json["delete_token"] ?? ownerToken;
        if (!string.Equals(deleteToken, ownerToken, StringComparison.Ordinal))
            SaveToken(opts.TokensFilePath, id, deleteToken);

        string fullUrl = relUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? relUrl : $"{baseUrl}{relUrl}";
        return new HubUploadResult(id, slug, fullUrl, isUnlisted, isSimulated, deleteToken);
    }

    public static async Task<JObject> SetVisibilityAsync(string hubUrl, string logId, bool unlisted, string tokensFilePath = null)
    {
        string baseUrl = NormalizeHubUrl(hubUrl);
        tokensFilePath ??= Path.Combine("outputs", ".hub-delete-tokens.json");
        var tokens = LoadTokens(tokensFilePath);
        string token = (tokens.TryGetValue(logId, out var perLog) && !string.IsNullOrEmpty(perLog))
            ? perLog
            : tokens.GetValueOrDefault(OwnerTokenKey);
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException($"No owner token found for log '{logId}' in {tokensFilePath}.");

        using var req = new HttpRequestMessage(HttpMethod.Patch, $"{baseUrl}/api/hub/logs/{Uri.EscapeDataString(logId)}")
        {
            Content = new StringContent(new JObject { ["unlisted"] = unlisted }.ToString(Formatting.None), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Delete-Token", token);

        using var resp = await Http.SendAsync(req);
        string text = await resp.Content.ReadAsStringAsync();
        var obj = string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"MogHub visibility update failed: {(string)obj["error"] ?? $"HTTP {(int)resp.StatusCode}"}");
        return obj;
    }

    public static string GetOrCreateOwnerToken(string tokensFilePath)
    {
        var tokens = LoadTokens(tokensFilePath);
        if (tokens.TryGetValue(OwnerTokenKey, out var existing) && IsValidHex64(existing))
            return existing;

        string generated = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        tokens[OwnerTokenKey] = generated;
        WriteTokensAtomic(tokensFilePath, tokens);
        return generated;
    }

    private static void SaveToken(string tokensFilePath, string key, string token)
    {
        var tokens = LoadTokens(tokensFilePath);
        tokens[key] = token;
        WriteTokensAtomic(tokensFilePath, tokens);
    }

    private static bool IsValidHex64(string s)
    {
        if (s == null || s.Length != 64) return false;
        foreach (char c in s)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        return true;
    }

    private static Dictionary<string, string> LoadTokens(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return map;
        try
        {
            var obj = JObject.Parse(File.ReadAllText(path));
            foreach (var p in obj.Properties())
                if (p.Value.Type == JTokenType.String)
                    map[p.Name] = (string)p.Value;
        }
        catch { }
        return map;
    }

    private static void WriteTokensAtomic(string path, Dictionary<string, string> tokens)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = full + ".tmp";
        var obj = new JObject();
        foreach (var kv in tokens)
            obj[kv.Key] = kv.Value;
        File.WriteAllText(tmp, obj.ToString(Formatting.Indented), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { }
        }
        File.Move(tmp, full, overwrite: true);
    }
}
