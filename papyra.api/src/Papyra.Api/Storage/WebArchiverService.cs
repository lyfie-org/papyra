using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Papyra.Api.Storage;

// Read-it-later web archiver. When a note is saved with a URL in its body, this
// background-fetches the page, extracts the readable article (SmartReader), saves it
// as a Markdown sub-note in the user's media dir, and appends a "Saved" card to the
// note.
//
// Once per URL, ever: a per-user ledger (`.papyra/archived-urls.txt`) records every
// URL archived, and the card links its archive file (`/api/media/archived-….md`),
// so the file counts as referenced and orphan pruning keeps it. Before, the card
// didn't reference the file: pruning trashed it after a week, the next save of
// the note archived the page again, and the note grew a second "Saved article"
// card. Deleting a card is final — the URL is in the ledger.
//
// The card is appended through NoteBodyWriter: under the note's lock, snapshotted,
// merged into a live room instead of written over it, and shown in open editors.
//
// SSRF-guarded: only http/https, every resolved IP must be publicly routable (no
// loopback/private/link-local/ULA/CGNAT/metadata), redirects are followed manually
// and re-validated each hop, and the response is size-capped.
public sealed partial class WebArchiverService : BackgroundService
{
    private const int MaxBytes = 5 * 1024 * 1024;   // 5 MiB response cap
    private const int MaxRedirects = 3;

    private static readonly HttpClient Http = CreateClient();

    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    private readonly IConfiguration _config;
    private readonly IHostEnvironment _env;
    private readonly NoteBodyWriter _writer;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<WebArchiverService> _logger;
    private readonly Lock _ledgerGate = new();
    private readonly ClipLedger? _clips;

    /// <summary>The page fetch; tests replace it (no network).</summary>
    internal Func<string, CancellationToken, Task<string?>>? Fetcher { get; set; }

    public WebArchiverService(
        IConfiguration config,
        IHostEnvironment env,
        NoteBodyWriter writer,
        ILoggerFactory loggerFactory,
        ClipLedger? clips = null)
    {
        _clips = clips;
        _config = config;
        _env = env;
        _writer = writer;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<WebArchiverService>();
    }

    internal readonly record struct Job(string UserId, string NoteId, string Body);

    // Called from the note-write path; scans the body for URLs to archive.
    public void Enqueue(string userId, string noteId, string? body)
    {
        if (string.IsNullOrEmpty(body) || !body.Contains("http", StringComparison.OrdinalIgnoreCase)) return;
        _queue.Writer.TryWrite(new Job(userId, noteId, body));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(ct))
        {
            try { await ProcessJobAsync(job, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Web archive job failed for note {NoteId}", job.NoteId); }
        }
    }

    internal async Task ProcessJobAsync(Job job, CancellationToken ct)
    {
        var mediaDir = PapyraPaths.UserMediaDir(_config, _env.ContentRootPath, job.UserId);
        var guard = _loggerFactory.CreateLogger("PathGuard");

        var clipped = _clips?.LinksOf(job.UserId, job.NoteId);
        foreach (var url in ExtractUrls(job.Body).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (clipped?.Contains(url) == true) continue;
            var fileName = ArchiveFileName(url);
            var archivePath = PathGuard.ResolveAndVerify(mediaDir, fileName, guard);
            // Archived before (even if its card or file has since gone): never again.
            if (File.Exists(archivePath) || job.Body.Contains(fileName, StringComparison.OrdinalIgnoreCase)
                || InLedger(job.UserId, fileName)) continue;

            var dedupeKey = $"{job.UserId}:{url}";
            if (!_inFlight.TryAdd(dedupeKey, 0)) continue;
            try
            {
                var html = await (Fetcher ?? FetchAsync)(url, ct);
                if (html is null) continue;

                var article = new SmartReader.Reader(url, html).GetArticle();
                if (article is null || !article.IsReadable)
                {
                    _logger.LogInformation("Archived {Url}: no readable article extracted, skipping.", url);
                    continue;
                }

                Directory.CreateDirectory(mediaDir);
                await WriteAtomicAsync(archivePath, BuildArchiveMarkdown(url, article), ct);
                AddToLedger(job.UserId, fileName);
                await AppendSavedCardAsync(job.UserId, job.NoteId, BuildSavedCard(url, article, fileName), ct);
                _logger.LogInformation("Archived {Url} → {File}", url, fileName);
            }
            finally
            {
                _inFlight.TryRemove(dedupeKey, out _);
            }
        }
    }

    // SSRF-safe fetch: http(s) only, every resolved IP must be public, redirects
    // followed manually and re-validated, response size-capped, HTML only.
    private Task<string?> FetchAsync(string url, CancellationToken ct) => FetchHtmlAsync(url, _logger, ct);

    /// <summary>The SSRF-guarded HTML fetch, shared with link previews.</summary>
    internal static async Task<string?> FetchHtmlAsync(string url, ILogger logger, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (!await HostIsPublicAsync(uri, ct))
            {
                logger.LogWarning("Refusing to fetch {Host}: resolves to a non-public address.", uri.Host);
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                current = new Uri(uri, loc).ToString(); // re-validated on the next loop
                continue;
            }
            if (!resp.IsSuccessStatusCode) return null;

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            return await ReadCappedAsync(stream, resp.Content.Headers.ContentType?.CharSet, sniffMeta: true, ct);
        }
        return null; // too many redirects
    }

    internal static async Task<byte[]?> FetchBytesAsync(string url, int maxBytes, ILogger logger, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (!await HostIsPublicAsync(uri, ct))
            {
                logger.LogWarning("Refusing to fetch {Host}: resolves to a non-public address.", uri.Host);
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                current = new Uri(uri, loc).ToString();
                continue;
            }
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > maxBytes) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + read > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        return null;
    }

    /// <summary>What a page answered: where it ended up, and the headers that decide framing.</summary>
    internal sealed record PageProbe(Uri FinalUri, string? FrameOptions, string? ContentSecurityPolicy, string? MediaType, string? Html);

    /// <summary>
    /// The SSRF-guarded fetch of a page for the embed resolver: follows up to
    /// five redirects (short links chain), each re-validated, and returns where
    /// it landed with its framing headers and — for HTML — the capped head of
    /// the page. Null when it can't be reached safely.
    /// </summary>
    internal static async Task<PageProbe?> ProbeAsync(string url, ILogger logger, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; hop <= 5; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (!await HostIsPublicAsync(uri, ct))
            {
                logger.LogWarning("Refusing to probe {Host}: resolves to a non-public address.", uri.Host);
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                current = new Uri(uri, loc).ToString(); // re-validated on the next loop
                continue;
            }

            var frameOptions = resp.Headers.TryGetValues("X-Frame-Options", out var xfo) ? string.Join(",", xfo) : null;
            var csp = resp.Headers.TryGetValues("Content-Security-Policy", out var policies) ? string.Join(";", policies) : null;
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            string? html = null;
            if (resp.IsSuccessStatusCode && (mediaType is null || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                html = await ReadCappedAsync(stream, resp.Content.Headers.ContentType?.CharSet, sniffMeta: true, ct);
            }
            return new PageProbe(uri, frameOptions, csp, mediaType, html);
        }
        return null; // too many redirects
    }

    /// <summary>The SSRF-guarded fetch of a small JSON document (an oEmbed answer).</summary>
    internal static async Task<string?> FetchJsonAsync(string url, ILogger logger, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!await HostIsPublicAsync(uri, ct))
        {
            logger.LogWarning("Refusing to fetch {Host}: resolves to a non-public address.", uri.Host);
            return null;
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await ReadCappedAsync(stream, resp.Content.Headers.ContentType?.CharSet, sniffMeta: false, ct);
    }

    private static async Task<bool> HostIsPublicAsync(Uri uri, CancellationToken ct)
    {
        IPAddress[] ips;
        try { ips = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct); }
        catch { return false; }
        return ips.Length > 0 && ips.All(IsPubliclyRoutable);
    }

    private static async Task<string?> ReadCappedAsync(Stream stream, string? headerCharset, bool sniffMeta, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxBytes) break; // stop at the cap
            ms.Write(buffer, 0, read);
        }
        return ms.Length == 0 ? null : Decode(ms.ToArray(), headerCharset, sniffMeta);
    }

    // Pages aren't all UTF-8: jalan.net answers `charset=Windows-31J` (Shift_JIS),
    // and decoding that as UTF-8 archived a card of U+FFFD. Pick the encoding the
    // way a browser does — BOM, then the Content-Type charset, then a <meta>
    // charset in the head — falling back to UTF-8.
    static WebArchiverService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static string Decode(byte[] bytes, string? headerCharset, bool sniffMeta)
    {
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var encoding = EncodingFor(headerCharset)
            ?? (sniffMeta ? EncodingFor(MetaCharset(bytes)) : null)
            ?? new UTF8Encoding(false);
        return encoding.GetString(bytes);
    }

    // A <meta charset="…"> or <meta http-equiv content="…; charset=…"> in the first
    // 4 KiB, read as Latin-1 so the ASCII markup survives any encoding.
    private static string? MetaCharset(byte[] bytes)
    {
        var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var m = MetaCharsetRegex().Match(head);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static Encoding? EncodingFor(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return null;
        var name = charset.Trim().Trim('"', '\'').ToLowerInvariant() switch
        {
            // WHATWG labels .NET doesn't know by name.
            "windows-31j" or "x-sjis" or "ms_kanji" or "csshiftjis" or "ms932" => "shift_jis",
            "iso-8859-1" or "latin1" or "us-ascii" or "ascii" => "windows-1252", // browsers decode these as 1252
            var n => n,
        };
        try { return Encoding.GetEncoding(name); }
        catch (ArgumentException) { return null; }
    }

    [GeneratedRegex(@"<meta[^>]+charset\s*=\s*[""']?\s*([A-Za-z0-9_.:-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharsetRegex();

    // Append a "Saved" card to the note this job came from.
    private async Task AppendSavedCardAsync(string userId, string noteId, string card, CancellationToken ct)
    {
        await _writer.ChangeAsync(userId, noteId, note =>
            note.Trashed ? NoteEdit.Keep : new NoteEdit(note.Body.TrimEnd() + "\n\n" + card + "\n"),
            LiveRoomPolicy.Merge, ct);
    }

    // ── The per-user ledger of archived URLs (by archive file name) ──────────

    private string LedgerPath(string userId) =>
        Path.Combine(PapyraPaths.UserDotPapyra(_config, _env.ContentRootPath, userId), "archived-urls.txt");

    private bool InLedger(string userId, string fileName)
    {
        lock (_ledgerGate)
        {
            var path = LedgerPath(userId);
            return File.Exists(path) && File.ReadLines(path).Any(l => string.Equals(l.Trim(), fileName, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void AddToLedger(string userId, string fileName)
    {
        lock (_ledgerGate)
        {
            var path = LedgerPath(userId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, fileName + "\n");
        }
    }

    private static async Task WriteAtomicAsync(string destPath, string content, CancellationToken ct)
    {
        var tmp = destPath + $".{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tmp, content, ct);
        File.Move(tmp, destPath, overwrite: true);
    }

    private static HttpClient CreateClient()
    {
        // Manual redirects only, so each hop is SSRF-revalidated in FetchAsync.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AutomaticDecompression = DecompressionMethods.All,
            // The address is checked again at the moment of connecting, and the
            // socket goes to that checked address — so a name that resolved to a
            // public IP for HostIsPublicAsync can't be re-pointed at the LAN by
            // the time the connection is made (DNS rebinding).
            ConnectCallback = ConnectToPublicAddressAsync,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PapyraWebArchiver/1.0");
        return client;
    }

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        var allowed = addresses.Where(IsPubliclyRoutable).ToArray();
        if (allowed.Length == 0 || allowed.Length != addresses.Length)
            throw new HttpRequestException($"Refusing to connect to {endpoint.Host}: it resolves to a non-public address.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
             or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
             or HttpStatusCode.PermanentRedirect;

    // ── Pure, unit-testable helpers ─────────────────────────────────────────────

    [GeneratedRegex(@"https?://[^\s<>()\[\]""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    internal static IEnumerable<string> ExtractUrls(string body)
    {
        foreach (Match m in UrlRegex().Matches(body ?? string.Empty))
            yield return m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '"', '\'');
    }

    // A stable per-URL filename so re-saving a note never re-archives the same page.
    internal static string ArchiveFileName(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant();
        return $"archived-{hash}.md";
    }

    // Reject anything that isn't a public unicast address (SSRF defense). The rules live in
    // OutboundPolicy, shared with the chat channels; the archiver fetches addresses strangers can
    // influence, so unlike them it never honours the admin's allowed-hosts list.
    internal static bool IsPubliclyRoutable(IPAddress ip) => OutboundPolicy.IsPubliclyRoutable(ip);

    internal static string BuildArchiveMarkdown(string url, SmartReader.Article article)
    {
        var author = string.IsNullOrWhiteSpace(article.Author) ? "" : $" · {article.Author.Trim()}";
        var date = article.PublicationDate is { } d ? $" · {d:yyyy-MM-dd}" : "";
        var title = string.IsNullOrWhiteSpace(article.Title) ? url : article.Title.Trim();
        return $"# {title}\n\n> Source: {url}{author}{date}\n\n{(article.TextContent ?? string.Empty).Trim()}\n";
    }

    internal static string BuildSavedCard(string url, SmartReader.Article article, string archiveFile)
    {
        var title = string.IsNullOrWhiteSpace(article.Title) ? url : article.Title.Trim();
        var sb = new StringBuilder();
        sb.Append("> 📄 **Saved article** · [").Append(title).Append("](").Append(url).Append(")\n");
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(article.Author)) meta.Add(article.Author.Trim());
        if (article.PublicationDate is { } d) meta.Add(d.ToString("yyyy-MM-dd"));
        if (meta.Count > 0) sb.Append("> ").Append(string.Join(" · ", meta)).Append('\n');
        if (!string.IsNullOrWhiteSpace(article.Excerpt)) sb.Append("> ").Append(article.Excerpt.Trim()).Append('\n');
        // The saved copy, linked: also what keeps the file from being pruned as unused.
        sb.Append("> [Saved copy](/api/media/").Append(archiveFile).Append(")\n");
        return sb.ToString().TrimEnd();
    }
}
