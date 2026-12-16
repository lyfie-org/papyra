using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Papyra.Api.Data;
using Papyra.Api.Models;
using Papyra.Api.Storage.Speech;
using Whisper.net;

namespace Papyra.Api.Storage;

// Offline speech-to-text for recordings embedded in notes, with a local Whisper
// model. Runs as a MediaJobQueue handler: the queue decides when, stores the
// transcript as a sidecar (MediaTextStore, searchable through every note that
// embeds the file) and then this appends it to the note as a
// `> [Transcription]: …` quote — through NoteBodyWriter, so it is snapshotted,
// merged into a live room rather than written over it, and shown in an open
// editor.
//
// Graceful degradation: with no model installed (or one the engine cannot load),
// Enabled is false and nothing is queued for it. Only WAV is decoded
// in-process; compressed audio would need an external decoder (not bundled), so
// it isn't accepted.
public sealed class AudioTranscriptionService : IMediaJobHandler, IDisposable
{
    private static readonly HashSet<string> SendableOutside = new(StringComparer.OrdinalIgnoreCase)
        { ".wav", ".weba", ".webm", ".m4a", ".mp3", ".ogg", ".opus", ".flac" };

    private const double AssumedBytesPerSecond = 4000;

    private readonly SpeechModelService _speech;
    private readonly SpeechSettings _settings;
    private readonly SpeechPrefsStore _prefs;
    private readonly SpeechUsageStore _usage;
    private readonly ExternalTranscriber _external;
    private readonly VaultState _state;
    private readonly MediaReferences _refs;
    private readonly NoteBodyWriter _writer;
    private readonly IServiceProvider _services;
    private readonly JournalSettings _journalSettings;
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly string _contentRoot;
    private readonly TimeProvider _clock;
    private readonly ILogger<AudioTranscriptionService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WhisperFactory? _factory;
    private string? _loaded;

    public AudioTranscriptionService(SpeechModelService speech, SpeechSettings settings, SpeechPrefsStore prefs,
        SpeechUsageStore usage, ExternalTranscriber external, VaultState state, MediaReferences refs, NoteBodyWriter writer,
        JournalSettings journalSettings, IServiceProvider services, IServiceScopeFactory scopes, IConfiguration config,
        IHostEnvironment env, TimeProvider clock, ILogger<AudioTranscriptionService> logger)
    {
        _speech = speech;
        _settings = settings;
        _prefs = prefs;
        _usage = usage;
        _external = external;
        _state = state;
        _refs = refs;
        _writer = writer;
        _services = services;
        _journalSettings = journalSettings;
        _scopes = scopes;
        _config = config;
        _contentRoot = env.ContentRootPath;
        _clock = clock;
        _logger = logger;
        speech.Changed += () => _ = ReleaseAsync();
    }

    public string Kind => MediaTextStore.Transcript;

    public bool Enabled => _settings.Engine switch
    {
        SpeechEngines.Local => _speech.ModelPath is not null,
        SpeechEngines.External => _settings.External is not null,
        _ => false,
    };

    public bool ReadsLockedMedia => false;

    public bool Accepts(string fileName) => _settings.Engine == SpeechEngines.External
        ? SendableOutside.Contains(Path.GetExtension(fileName))
        : string.Equals(Path.GetExtension(fileName), ".wav", StringComparison.OrdinalIgnoreCase);

    public bool NeedsWav(string uid) => _settings.Engine == SpeechEngines.Local && WritesOut(uid);

    public bool WritesOut(string uid)
    {
        if (!Enabled) return false;
        var prefs = _prefs.Read(uid);
        return _settings.Engine == SpeechEngines.External
            ? prefs.AgreedHost is not null && prefs.AgreedHost == _settings.External?.Host
            : prefs.WriteOut;
    }

    public bool Takes(string uid, string name, bool asked)
    {
        if (!Accepts(name) || !WritesOut(uid)) return false;
        if (asked || _settings.Engine != SpeechEngines.External) return true;
        var path = Path.Combine(PapyraPaths.UserMediaDir(_config, _contentRoot, uid), name);
        return _prefs.Read(uid).AgreedAt is { } agreed && File.Exists(path) && File.GetLastWriteTimeUtc(path) >= agreed;
    }

    public Task<string> ExtractAsync(string mediaPath, CancellationToken ct) => LocalAsync(mediaPath, ct);

    public async Task<string> ExtractAsync(string uid, string mediaPath, CancellationToken ct)
    {
        if (_settings.Engine != SpeechEngines.External) return await LocalAsync(mediaPath, ct);

        var endpoint = _settings.External ?? throw new MediaJobRefused(SpeechRefusals.Refused);
        var month = SpeechUsageStore.Month(_clock.GetUtcNow(), (await UserAsync(uid, ct))?.TimeZone);
        var length = WavSeconds(mediaPath);
        var expected = length ?? new FileInfo(mediaPath).Length / AssumedBytesPerSecond;
        if (_settings.Cap is { } cap && _usage.Used(uid, month) + expected > cap * 60) throw new MediaJobRefused(SpeechRefusals.Limit);

        await using var audio = File.OpenRead(mediaPath);
        var result = await _external.SendAsync(endpoint, audio, Path.GetFileName(mediaPath), ct);
        _usage.Add(uid, month, length ?? result.Seconds ?? expected);
        return result.Text;
    }

    private async Task<string> LocalAsync(string mediaPath, CancellationToken ct)
    {
        await _gate.WaitAsync(ct); // Whisper is CPU-heavy: one at a time
        try
        {
            var factory = Factory() ?? throw new InvalidOperationException("Whisper model unavailable.");
            await using var audio = File.OpenRead(mediaPath);
            using var processor = factory.CreateBuilder().Build();
            var sb = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(audio, ct))
                sb.Append(segment.Text);
            return sb.ToString().Trim();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static double? WavSeconds(string path)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.BaseStream.Length < 44 || new string(reader.ReadChars(4)) != "RIFF") return null;
            reader.BaseStream.Position = 8;
            if (new string(reader.ReadChars(4)) != "WAVE") return null;
            int? bytesPerSecond = null;
            while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
            {
                var id = new string(reader.ReadChars(4));
                var size = reader.ReadUInt32();
                var next = reader.BaseStream.Position + size + (size & 1);
                if (id == "fmt " && size >= 16)
                {
                    reader.BaseStream.Position += 8;
                    bytesPerSecond = reader.ReadInt32();
                }
                else if (id == "data")
                {
                    var actual = Math.Max(0, reader.BaseStream.Length - reader.BaseStream.Position);
                    return bytesPerSecond is > 0 ? actual / (double)bytesPerSecond.Value : null;
                }
                reader.BaseStream.Position = next;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return null;
        }
    }

    // Add the transcript to the note that embeds the recording (the first by
    // id if several do, so it is always the same one). A Secure note is left alone: its text would then be
    // readable outside the vault in places that show note bodies. So is a journal day: it has no live
    // room, so a line appearing behind the writer's back would turn their next save into a conflict —
    // the page that recorded it reads the text from /api/media/{file}/text and writes it where it belongs.
    internal static bool TakesTranscript(Note n) => !n.Trashed && !n.Secure && !JournalPaths.IsJournal(n);

    public async Task CompletedAsync(string ownerUid, string fileName, string text, CancellationToken ct)
    {
        var referrers = _state.SnapshotAll(ownerUid).Where(n => !n.Trashed && !n.Secure && _refs.References(n, fileName))
            .OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
        var note = referrers.FirstOrDefault(TakesTranscript);
        if (note is null)
        {
            if (referrers.FirstOrDefault(JournalPaths.IsJournal) is { } day) await AddToDayAsync(ownerUid, day, text, ct);
            return;
        }

        await _writer.ChangeAsync(ownerUid, note.Id, current =>
            current.Secure || current.Trashed ? NoteEdit.Keep : new NoteEdit(AppendTranscription(current.Body, text)),
            LiveRoomPolicy.Merge, ct);
        _logger.LogInformation("Appended transcription of {File} to note {NoteId}.", fileName, note.Id);
    }

    private async Task AddToDayAsync(string uid, Note day, string text, CancellationToken ct)
    {
        if (!_prefs.Read(uid).AddAutomatically || !_journalSettings.IsEnabled(uid)) return;
        if (!JournalPaths.TryDateFromId(day.Id, out var date) || await UserAsync(uid, ct) is not { } user) return;
        var line = $"*Transcript: {string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}*";
        await _services.GetRequiredService<JournalService>().AppendAsync(uid, date, line, null, JournalActor.Owner, user.TimeZone,
            !string.IsNullOrEmpty(user.VaultPinHash), false, ct);
    }

    private async Task<User?> UserAsync(string uid, CancellationToken ct)
    {
        if (!int.TryParse(uid, CultureInfo.InvariantCulture, out var id)) return null;
        using var scope = _scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, ct);
    }

    private WhisperFactory? Factory()
    {
        var path = _speech.ModelPath;
        if (path is null) return null;
        if (_factory is not null && _loaded == path) return _factory;
        Drop();
        _factory = WhisperFactory.FromPath(path);
        _loaded = path;
        return _factory;
    }

    private void Drop()
    {
        _factory?.Dispose();
        _factory = null;
        _loaded = null;
    }

    private async Task ReleaseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_loaded != _speech.ModelPath) Drop();
        }
        finally
        {
            _gate.Release();
        }
    }

    // The append format is pure + deterministic, so it's a unit-testable seam.
    internal static string AppendTranscription(string body, string text)
    {
        var trimmed = (body ?? string.Empty).TrimEnd();
        var prefix = trimmed.Length == 0 ? string.Empty : trimmed + "\n\n";
        return $"{prefix}> [Transcription]: {text.Trim()}\n";
    }

    public void Dispose()
    {
        Drop();
        _gate.Dispose();
    }
}
