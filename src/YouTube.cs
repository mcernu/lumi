using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace Lumi;

/// <summary>Shared WebView2 profile: the player and the sign-in window use the same cookies.</summary>
internal static class WebHost
{
    public const string PlayerHost = "player.lumi.example";

    private static Task<CoreWebView2Environment>? _environment;

    /// <summary>Library + browser profile folder. LUMI_DATA overrides it (used for testing).</summary>
    public static string DataRoot =>
        Environment.GetEnvironmentVariable("LUMI_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumi");

    /// <summary>First start after the rename: bring the old Demus Windows library (and YouTube sign-in) along.</summary>
    public static void MigrateLegacyData()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("LUMI_DATA") is { Length: > 0 }) return;
            var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DemusWindows");
            if (Directory.Exists(DataRoot) || !Directory.Exists(legacy)) return;
            try
            {
                Directory.Move(legacy, DataRoot);
            }
            catch
            {
                // Old app still open (files locked): copy at least the library, the rest stays where it is.
                Directory.CreateDirectory(DataRoot);
                var library = Path.Combine(legacy, "library.json");
                if (File.Exists(library)) File.Copy(library, Path.Combine(DataRoot, "library.json"), overwrite: false);
            }
        }
        catch
        {
            // Never block startup over migration.
        }
    }

    public static Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        return _environment ??= CoreWebView2Environment.CreateAsync(
            null,
            Path.Combine(DataRoot, "WebView2"),
            new CoreWebView2EnvironmentOptions
            {
                // Only what a music player needs: no extensions, sync, translate, spare renderers or background updates.
                AdditionalBrowserArguments = string.Join(' ',
                    "--autoplay-policy=no-user-gesture-required",
                    "--disable-background-networking",
                    "--disable-component-update",
                    "--disable-sync",
                    "--disable-extensions",
                    "--disable-default-apps",
                    "--no-first-run",
                    "--renderer-process-limit=2",
                    "--disable-features=Translate,msSmartScreenProtection,OptimizationHints,MediaRouter,SpareRendererForSitePerProcess,AutofillServerCommunication,msEdgeShoppingAssistant,msWebOOUI")
            });
    }

    public static string EnsurePlayerFolder()
    {
        var folder = Path.Combine(DataRoot, "web");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "player.html"), PlayerHtml);
        return folder;
    }

    public static string PlayerUrl => $"https://{PlayerHost}/player.html";

    /// <summary>
    /// Volume booster, injected into the YouTube player frame (like a "volume booster" browser extension):
    /// video → gain → limiter → speakers. The slider looks the same but everything plays louder, without distortion.
    /// Reports "ok" / "silent" to the host page once, so the app can switch the booster off if a video cannot be routed.
    /// </summary>
    public const string BoostScript = """
(() => {
  if (window.__lumiBoost) return;
  if (!/(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname) || !location.pathname.startsWith('/embed')) return;
  window.__lumiBoost = true;
  let level = 1.8, ctx = null, gain = null, analyser = null, checked = false;
  const wired = new WeakSet();
  const report = status => { try { window.parent.postMessage({ lumiBoost: status }, '*'); } catch (e) { } };
  const check = video => {
    if (checked) return;
    checked = true;
    const data = new Float32Array(1024);
    let tries = 0;
    const timer = setInterval(() => {
      if (video.paused || video.muted || video.volume === 0 || video.currentTime < 1) { if (++tries > 40) clearInterval(timer); return; }
      analyser.getFloatTimeDomainData(data);
      let peak = 0;
      for (let i = 0; i < data.length; i++) peak = Math.max(peak, Math.abs(data[i]));
      if (peak > 0.0002) { clearInterval(timer); report('ok'); }
      else if (++tries > 16) { clearInterval(timer); report('silent'); }
    }, 400);
  };
  const wire = video => {
    if (wired.has(video)) return;
    try {
      ctx = ctx || new AudioContext({ latencyHint: 'playback' });
      if (!gain) {
        gain = ctx.createGain();
        gain.gain.value = level;
        const limiter = ctx.createDynamicsCompressor();
        limiter.threshold.value = -9; limiter.knee.value = 8; limiter.ratio.value = 10;
        limiter.attack.value = 0.003; limiter.release.value = 0.22;
        analyser = ctx.createAnalyser();
        gain.connect(limiter); limiter.connect(ctx.destination); limiter.connect(analyser);
      }
      ctx.createMediaElementSource(video).connect(gain);
      wired.add(video);
      check(video);
    } catch (e) { report('error'); }
  };
  document.addEventListener('play', event => {
    if (event.target && event.target.tagName === 'VIDEO') { wire(event.target); if (ctx && ctx.state !== 'running') ctx.resume(); }
  }, true);
  window.addEventListener('message', event => {
    if (event.data && typeof event.data.lumiGain === 'number') { level = event.data.lumiGain; if (gain) gain.gain.setTargetAtTime(level, ctx.currentTime, 0.05); }
  });
})();
""";

    // The player page ships inside the app (Assets/player.html).
    private static string PlayerHtml => new System.IO.StreamReader(System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/player.html")).Stream).ReadToEnd();
}

internal static partial class YouTube
{
    private static readonly HttpClient Http = CreateClient();

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{2,64}$")]
    private static partial Regex ListIdRegex();

    [GeneratedRegex(@"\s*[\(\[](official|video|audio|lyric|lyrics|visualizer|videoclip|hd|4k|hq|remastered)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseRegex();

    [GeneratedRegex(@"var ytInitialData\s*=\s*(\{.*?\});\s*</script>", RegexOptions.Singleline)]
    private static partial Regex InitialDataRegex();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Lumi/1.0");
        return client;
    }

    public sealed record SearchHit(string VideoId, string Title, string Channel, double DurationSeconds);

    /// <summary>
    /// Search YouTube like a browser would (public result pages, no window).
    /// SOCS=CAI is the "reject non-essential cookies" consent choice, so no consent page appears.
    /// </summary>
    public static async Task<List<SearchHit>> SearchAsync(string query, CancellationToken cancellation)
    {
        // Two public result pages: "videos, most relevant" and "videos, most viewed". Merged without duplicates.
        var relevant = SearchPageAsync(query, "EgIQAQ%253D%253D", cancellation);
        var popular = SearchPageAsync(query, "CAMSAhAB", cancellation);
        List<SearchHit>? first = null, second = null;
        try { first = await relevant; } catch when (!cancellation.IsCancellationRequested) { }
        try { second = await popular; } catch when (!cancellation.IsCancellationRequested) { }
        cancellation.ThrowIfCancellationRequested();
        if (first is null && second is null) throw new HttpRequestException("YouTube non raggiungibile");

        var seen = new HashSet<string>();
        var merged = new List<SearchHit>();
        foreach (var hit in (first ?? []).Concat(second ?? []))
            if (seen.Add(hit.VideoId)) merged.Add(hit);
        return merged;
    }

    /// <summary>Fast single-page search used for the live previews under the search bar.</summary>
    public static Task<List<SearchHit>> SearchQuickAsync(string query, CancellationToken cancellation) =>
        SearchPageAsync(query, "EgIQAQ%253D%253D", cancellation);

    /// <summary>Search suggestions (the public autocomplete YouTube's own search box uses).</summary>
    public static async Task<List<string>> SuggestAsync(string query, CancellationToken cancellation)
    {
        var url = $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&hl=it&q={Uri.EscapeDataString(query)}";
        using var response = await Http.GetAsync(url, cancellation);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        var list = new List<string>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 1)
            foreach (var item in doc.RootElement[1].EnumerateArray())
                if (item.GetString() is { Length: > 0 } text) list.Add(text);
        return list.Take(8).ToList();
    }

    private static async Task<List<SearchHit>> SearchPageAsync(string query, string filter, CancellationToken cancellation)
    {
        var json = await InitialDataAsync($"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}&sp={filter}&hl=it&gl=IT", cancellation);
        var hits = new List<SearchHit>();
        if (json is null) return hits;
        using var doc = JsonDocument.Parse(json);
        CollectVideos(doc.RootElement, hits, []);
        return hits;
    }

    /// <summary>
    /// Songs YouTube shows next to a song on its public page ("related"). Lightweight: one page request, no player.
    /// </summary>
    public static async Task<List<SearchHit>> RelatedAsync(string videoId, CancellationToken cancellation)
    {
        var json = await InitialDataAsync($"https://www.youtube.com/watch?v={videoId}&hl=it&gl=IT", cancellation);
        var hits = new List<SearchHit>();
        if (json is null) return hits;
        using var doc = JsonDocument.Parse(json);
        var seen = new HashSet<string> { videoId };
        CollectRelated(doc.RootElement, hits, seen);
        if (hits.Count == 0) CollectVideos(doc.RootElement, hits, seen);
        return hits;
    }

    private static async Task<string?> InitialDataAsync(string url, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Cookie", "SOCS=CAI");
        request.Headers.TryAddWithoutValidation("Accept-Language", "it-IT,it;q=0.9,en;q=0.6");
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        using var response = await Http.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(cancellation);
        var match = InitialDataRegex().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^\d{1,2}(:\d{2}){1,2}$")]
    private static partial Regex DurationRegex();

    private static void CollectRelated(JsonElement element, List<SearchHit> hits, HashSet<string> seen)
    {
        if (hits.Count >= 30) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("lockupViewModel") && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        var hit = ParseLockup(property.Value);
                        if (hit is not null && seen.Add(hit.VideoId)) hits.Add(hit);
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectRelated(property.Value, hits, seen);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CollectRelated(item, hits, seen);
                break;
        }
    }

    private static SearchHit? ParseLockup(JsonElement lockup)
    {
        if (!lockup.TryGetProperty("contentType", out var type) || type.GetString() != "LOCKUP_CONTENT_TYPE_VIDEO") return null;
        var id = lockup.TryGetProperty("contentId", out var c) ? c.GetString() : null;
        if (id is null || !IsVideoId(id)) return null;
        if (!lockup.TryGetProperty("metadata", out var metadata) || !metadata.TryGetProperty("lockupMetadataViewModel", out var meta)) return null;
        var title = meta.TryGetProperty("title", out var t) && t.TryGetProperty("content", out var tc) ? tc.GetString() ?? "" : "";
        var channel = FirstText(meta.TryGetProperty("metadata", out var rows) ? rows : default) ?? string.Empty;
        // Only real videos with a length (no lives, mixes or shorts).
        var length = lockup.TryGetProperty("contentImage", out var image) ? FindDuration(image) : null;
        if (length is null || string.IsNullOrWhiteSpace(title)) return null;
        return new SearchHit(id, title, channel, ParseDuration(length));
    }

    /// <summary>First "content" text inside the metadata rows: the channel name.</summary>
    private static string? FirstText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object &&
                    text.TryGetProperty("content", out var content) && content.GetString() is { Length: > 0 } value)
                    return value;
                foreach (var property in element.EnumerateObject())
                    if (FirstText(property.Value) is { } found) return found;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FirstText(item) is { } found) return found;
                break;
        }
        return null;
    }

    private static string? FindDuration(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("text") && property.Value.ValueKind == JsonValueKind.String &&
                        DurationRegex().IsMatch(property.Value.GetString() ?? "")) return property.Value.GetString();
                    if (FindDuration(property.Value) is { } found) return found;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindDuration(item) is { } found) return found;
                break;
        }
        return null;
    }

    private static void CollectVideos(JsonElement element, List<SearchHit> hits, HashSet<string> seen)
    {
        if (hits.Count >= 40) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("videoRenderer") && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        var hit = ParseVideo(property.Value);
                        if (hit is not null && seen.Add(hit.VideoId)) hits.Add(hit);
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectVideos(property.Value, hits, seen);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CollectVideos(item, hits, seen);
                break;
        }
    }

    private static SearchHit? ParseVideo(JsonElement video)
    {
        var id = video.TryGetProperty("videoId", out var v) ? v.GetString() : null;
        if (id is null || !IsVideoId(id)) return null;
        // Live streams have no length: skip them, they are not songs.
        if (!video.TryGetProperty("lengthText", out var length) || !length.TryGetProperty("simpleText", out var lengthText)) return null;
        var title = Runs(video, "title");
        var channel = Runs(video, "ownerText");
        if (string.IsNullOrWhiteSpace(channel)) channel = Runs(video, "longBylineText");
        return new SearchHit(id, title, channel, ParseDuration(lengthText.GetString()));
    }

    private static string Runs(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var node)) return string.Empty;
        if (node.TryGetProperty("simpleText", out var simple)) return simple.GetString() ?? string.Empty;
        if (!node.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return string.Empty;
        var text = new System.Text.StringBuilder();
        foreach (var run in runs.EnumerateArray())
            if (run.TryGetProperty("text", out var t)) text.Append(t.GetString());
        return text.ToString();
    }

    private static double ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        double total = 0;
        foreach (var part in text.Split(':'))
        {
            if (!int.TryParse(part, out var number)) return 0;
            total = total * 60 + number;
        }
        return total;
    }

    public static string WatchUrl(string videoId) => $"https://www.youtube.com/watch?v={videoId}";

    public static string ThumbnailUrl(string videoId) => $"https://i.ytimg.com/vi/{videoId}/mqdefault.jpg";

    public static bool IsVideoId(string value) => VideoIdRegex().IsMatch(value);

    private static Uri? ToUri(string input)
    {
        input = input.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http")) return uri;
        return Uri.TryCreate("https://" + input, UriKind.Absolute, out uri) ? uri : null;
    }

    private static bool IsYouTubeHost(string host)
    {
        host = host.ToLowerInvariant();
        return host == "youtube.com" || host.EndsWith(".youtube.com") || host == "youtu.be" ||
               host == "youtube-nocookie.com" || host.EndsWith(".youtube-nocookie.com");
    }

    public static string? ParseVideoId(string input)
    {
        input = input.Trim();
        if (IsVideoId(input)) return input;
        var uri = ToUri(input);
        if (uri is null || !IsYouTubeHost(uri.Host)) return null;

        string? candidate;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            candidate = uri.AbsolutePath.Trim('/').Split('/')[0];
        }
        else
        {
            candidate = HttpUtility.ParseQueryString(uri.Query)["v"];
            if (candidate is null)
            {
                var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2 && segments[0] is "shorts" or "embed" or "live" or "v") candidate = segments[1];
            }
        }
        return candidate is not null && IsVideoId(candidate) ? candidate : null;
    }

    public static string? ParsePlaylistId(string input)
    {
        var uri = ToUri(input);
        if (uri is null || !IsYouTubeHost(uri.Host)) return null;
        var list = HttpUtility.ParseQueryString(uri.Query)["list"];
        return list is not null && ListIdRegex().IsMatch(list) ? list : null;
    }

    /// <summary>Public oEmbed endpoint: title and channel of a video or playlist, no API key needed.</summary>
    public static async Task<(string Title, string Author)?> GetInfoAsync(string url)
    {
        try
        {
            var endpoint = $"https://www.youtube.com/oembed?format=json&url={Uri.EscapeDataString(url)}";
            using var response = await Http.GetAsync(endpoint);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var title = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            var author = doc.RootElement.TryGetProperty("author_name", out var a) ? a.GetString() ?? "" : "";
            return (title, author);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Turns a YouTube title + channel into a cleaner song title and artist.</summary>
    public static (string Title, string Artist) SplitMetadata(string title, string author)
    {
        title = NoiseRegex().Replace(title ?? string.Empty, string.Empty).Trim();
        author = (author ?? string.Empty).Trim();

        if (author.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            return (title, author[..^" - Topic".Length].Trim());

        var dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && dash < title.Length - 3)
            return (title[(dash + 3)..].Trim(), title[..dash].Trim());

        if (author.EndsWith("VEVO", StringComparison.Ordinal) && author.Length > 4)
            author = author[..^4].Trim();
        return (title, author);
    }
}
