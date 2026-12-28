using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Papyra.Api.Storage.Speech;

public static class SpeechStates
{
    public const string Off = "off";
    public const string Checking = "checking";
    public const string Downloading = "downloading";
    public const string Ready = "ready";
    public const string Error = "error";
}

public static class SpeechErrors
{
    public const string Network = "network";
    public const string Refused = "refused";
    public const string Checksum = "checksum";
    public const string DiskSpace = "disk_space";
    public const string LoadFailed = "load_failed";
    public const string MissingFile = "missing_file";
}

public sealed record SpeechStatus(
    string State, string? Model, string? Active, long Done, long Total, string? Error, bool ManagedByConfig);

public enum SpeechStart { Started, Busy, Managed, Unknown }

public sealed class SpeechModelService : BackgroundService
{
    private const long SpareBytes = 100L * 1024 * 1024;
    private const int MaxRedirects = 5;
    private const int Attempts = 4;

    private sealed record Saved(string? Active, string? Pending);

    private sealed class DownloadFailed(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    private readonly OutboundPolicy _outbound;
    private readonly ISpeechProbe _probe;
    private readonly ILogger<SpeechModelService> _logger;
    private readonly string _dir;
    private readonly string? _configured;
    private readonly Uri _source;
    private readonly bool _mirrored;
    private readonly Lazy<HttpClient> _client;
    private readonly Channel<SpeechModel> _requests = Channel.CreateUnbounded<SpeechModel>();
    private readonly Lock _gate = new();

    private string? _active;
    private string? _readyPath;
    private SpeechModel? _wanted;
    private CancellationTokenSource? _download;
    private TaskCompletionSource? _finished;
    private long _done;
    private string? _error;
    private bool _checking;

    public SpeechModelService(
        IConfiguration config, IHostEnvironment env, OutboundPolicy outbound, ISpeechProbe probe, ILogger<SpeechModelService> logger)
    {
        _outbound = outbound;
        _probe = probe;
        _logger = logger;
        _dir = Path.Combine(PapyraPaths.DotPapyra(config, env.ContentRootPath), "models");
        _configured = config["Whisper:ModelPath"] is { } path && !string.IsNullOrWhiteSpace(path) ? path : null;
        var mirror = config["Whisper:ModelUrl"];
        _mirrored = !string.IsNullOrWhiteSpace(mirror)
            && Uri.TryCreate(mirror.TrimEnd('/') + "/", UriKind.Absolute, out var parsed)
            && parsed.Scheme is "http" or "https";
        _source = new Uri(_mirrored ? mirror!.TrimEnd('/') + "/" : SpeechModels.DefaultBaseUrl);
        if (_mirrored) outbound.Trust(_source.Host);
        _client = new Lazy<HttpClient>(() => outbound.CreateClient(Timeout.InfiniteTimeSpan));
        Catalog = SpeechModels.All;

        var saved = Load();
        _active = saved.Active;
        Resume = saved.Pending;
        _checking = _configured is not null || _active is not null;
    }

    internal IReadOnlyList<SpeechModel> Catalog { get; set; }
    internal TimeSpan Backoff { get; set; } = TimeSpan.FromSeconds(2);
    internal TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(60);
    internal Func<string, long> FreeBytes { get; set; } = dir => new DriveInfo(dir).AvailableFreeSpace;
    private string? Resume { get; }

    public IReadOnlyList<SpeechModel> Models => Catalog;

    public string? ModelPath
    {
        get { lock (_gate) return _readyPath; }
    }

    public event Action<bool>? Ready;
    public event Action? Changed;

    public SpeechStatus Status
    {
        get
        {
            lock (_gate)
            {
                var managed = _configured is not null;
                var active = managed ? null : _readyPath is null ? null : _active;
                if (_wanted is not null)
                    return new(SpeechStates.Downloading, _wanted.Id, active, _done, _wanted.Bytes, null, managed);
                var state = _checking ? SpeechStates.Checking
                    : _error is not null ? SpeechStates.Error
                    : _readyPath is not null ? SpeechStates.Ready
                    : SpeechStates.Off;
                return new(state, managed ? null : _active, active, 0, 0, _error, managed);
            }
        }
    }

    public SpeechStart Start(string? modelId)
    {
        if (_configured is not null) return SpeechStart.Managed;
        var model = Catalog.FirstOrDefault(m => m.Id == modelId);
        if (model is null) return SpeechStart.Unknown;
        lock (_gate)
        {
            if (_wanted is not null || _checking) return SpeechStart.Busy;
            _wanted = model;
            _done = Size(PartPath(model));
            _error = null;
            _download = new CancellationTokenSource();
            _finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Save(new Saved(_active, model.Id));
        }
        _requests.Writer.TryWrite(model);
        return SpeechStart.Started;
    }

    public async Task<bool> CancelAsync()
    {
        Task finished;
        lock (_gate)
        {
            if (_wanted is null || _download is null || _finished is null) return false;
            Save(new Saved(_active, null));
            _download.Cancel();
            finished = _finished.Task;
        }
        await finished;
        return true;
    }

    public async Task<bool> RemoveAsync()
    {
        if (_configured is not null) return false;
        await CancelAsync();
        lock (_gate)
        {
            _active = null;
            _readyPath = null;
            _error = null;
            DeleteModels(keep: null);
            Save(new Saved(null, null));
        }
        Changed?.Invoke();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();
        try
        {
            await CheckAtStartAsync(stop);
            if (Resume is not null) Start(Resume);
            await foreach (var model in _requests.Reader.ReadAllAsync(stop))
                await RunDownloadAsync(model, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task CheckAtStartAsync(CancellationToken stop)
    {
        string? path = null, error = null;
        if (_configured is not null)
        {
            if (File.Exists(_configured)) path = _configured;
            else error = SpeechErrors.MissingFile;
        }
        else if (Catalog.FirstOrDefault(m => m.Id == _active) is { } model)
        {
            if (Size(FinalPath(model)) == model.Bytes) path = FinalPath(model);
            else error = SpeechErrors.MissingFile;
        }

        if (path is not null && !await _probe.WorksAsync(path, stop))
        {
            path = null;
            error = SpeechErrors.LoadFailed;
        }
        lock (_gate)
        {
            _checking = false;
            _readyPath = path;
            _error = error;
        }
        if (path is not null)
        {
            _logger.LogInformation("Voice transcription is on.");
            Ready?.Invoke(true);
        }
        else if (error is not null) _logger.LogWarning("Voice transcription is off: {Error}.", error);
    }

    private async Task RunDownloadAsync(SpeechModel model, CancellationToken stop)
    {
        CancellationTokenSource download;
        TaskCompletionSource finished;
        lock (_gate)
        {
            download = _download!;
            finished = _finished!;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, download.Token);
        string? error = null;
        var installed = false;
        try
        {
            await InstallAsync(model, linked.Token);
            installed = true;
        }
        catch (DownloadFailed ex) { error = ex.Code; }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            TryDelete(PartPath(model));
        }
        catch (OperationCanceledException)
        {
            finished.TrySetResult();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The speech model could not be saved ({Type}).", ex.GetType().Name);
            error = SpeechErrors.DiskSpace;
        }

        lock (_gate)
        {
            if (installed)
            {
                _active = model.Id;
                _readyPath = FinalPath(model);
                DeleteModels(keep: model);
            }
            _error = error;
            _wanted = null;
            _download = null;
            _finished = null;
            Save(new Saved(_active, null));
        }
        download.Dispose();
        if (installed)
        {
            Changed?.Invoke();
            Ready?.Invoke(false);
            _logger.LogInformation("Voice transcription is on, using {Model}.", model.Id);
        }
        else if (error is not null) _logger.LogWarning("The speech model {Model} was not installed: {Error}.", model.Id, error);
        finished.TrySetResult();
    }

    private async Task InstallAsync(SpeechModel model, CancellationToken ct)
    {
        Directory.CreateDirectory(_dir);
        var part = PartPath(model);
        var final = FinalPath(model);
        if (Size(final) != model.Bytes)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await FetchAsync(model, part, ct);
                    break;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or HttpIOException
                    || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    if (attempt >= Attempts) throw new DownloadFailed(SpeechErrors.Network);
                    await Task.Delay(Backoff * attempt, ct);
                }
            }
        }

        var candidate = Size(final) == model.Bytes ? final : part;
        await using (var file = File.OpenRead(candidate))
        {
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (hash != model.Sha256)
            {
                file.Close();
                TryDelete(candidate);
                throw new DownloadFailed(SpeechErrors.Checksum);
            }
        }
        if (candidate == part) File.Move(part, final, overwrite: true);
        if (!await _probe.WorksAsync(final, ct))
        {
            TryDelete(final);
            throw new DownloadFailed(SpeechErrors.LoadFailed);
        }
    }

    private async Task FetchAsync(SpeechModel model, string part, CancellationToken ct)
    {
        var have = Size(part);
        if (have > model.Bytes)
        {
            TryDelete(part);
            have = 0;
        }
        Progress(have);
        if (have == model.Bytes) return;
        if (FreeBytes(_dir) < model.Bytes - have + SpareBytes) throw new DownloadFailed(SpeechErrors.DiskSpace);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(Stall);
        using var response = await GetAsync(new Uri(_source, model.File), have, stall.Token);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDelete(part);
            throw new IOException("The partial file no longer matches.");
        }
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("The model server is not answering.");
        if (!response.IsSuccessStatusCode) throw new DownloadFailed(SpeechErrors.Refused);

        var resumed = response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == have;
        if (!resumed) have = 0;
        await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var target = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, stall.Token)) > 0)
        {
            stall.CancelAfter(Stall);
            if (have + read > model.Bytes) throw new DownloadFailed(SpeechErrors.Checksum);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            have += read;
            Progress(have);
        }
        if (have < model.Bytes) throw new IOException("The download stopped early.");
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, long from, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
            var response = await _client.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;

            var next = response.Headers.Location;
            response.Dispose();
            if (next is null) break;
            url = new Uri(url, next);
            if (url.Scheme != "https" && !_mirrored) break;
        }
        throw new DownloadFailed(SpeechErrors.Refused);
    }

    private void Progress(long done)
    {
        lock (_gate) _done = done;
    }

    private string FinalPath(SpeechModel model) => Path.Combine(_dir, model.File);

    private string PartPath(SpeechModel model) => FinalPath(model) + ".part";

    private static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private void DeleteModels(SpeechModel? keep)
    {
        foreach (var model in Catalog)
        {
            if (model == keep) continue;
            TryDelete(FinalPath(model));
            TryDelete(PartPath(model));
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string StatePath => Path.Combine(_dir, "state.json");

    private Saved Load()
    {
        try
        {
            return File.Exists(StatePath)
                ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(StatePath)) ?? new Saved(null, null)
                : new Saved(null, null);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new Saved(null, null);
        }
    }

    private void Save(Saved saved)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(saved));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The speech model settings could not be saved ({Type}).", ex.GetType().Name);
        }
    }
}
