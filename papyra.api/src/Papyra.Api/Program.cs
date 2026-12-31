using System.IO.Compression;
using System.Security;
using System.Security.Claims;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Papyra.Api.Collab;
using Papyra.Api.Data;
using Papyra.Api.Features;
using Papyra.Api.Hubs;
using Papyra.Api.Models;
using Papyra.Api.Security;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Capture;
using Papyra.Api.Storage.Channels;
using Papyra.Api.Storage.Speech;
using Scalar.AspNetCore;

if (args is [SpeechProbe.Argument, var probedModel]) Environment.Exit(await SpeechProbe.RunAsync(probedModel));

var builder = WebApplication.CreateBuilder(args);

// Accept plain-English environment variables (PAPYRA_ALLOW_INSECURE_COOKIES,
// PAPYRA_ALLOWED_ORIGINS, …) alongside .NET's own `Section__Key` spelling.
// Added last so it has the highest precedence among *providers*, but EnvAliases
// only emits keys whose friendly variable was actually set — so a deployment
// using the .NET names is unaffected. See EnvAliases for why this exists.
builder.Configuration.AddInMemoryCollection(EnvAliases.Resolve(EnvAliases.FromProcess()));

var appBase = AppBase.From(builder.Configuration["Papyra:BasePath"]);
builder.Services.AddSingleton(appBase);
builder.Services.AddSingleton(sp => new AppShell(sp.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider, sp.GetRequiredService<AppBase>()));

// OpenAPI document for the /docs developer portal. A document transformer registers
// the personal-access-token scheme (X-API-Key) so the portal offers a token field
// and marks the endpoints as secured.
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, ct) =>
    {
        document.Info.Title = "Papyra API";
        document.Info.Description =
            "Self-hosted, file-first notes. Authenticate with a personal access token " +
            "(Settings → API Keys), sent as an `X-API-Key` header.";

        var apiKeyScheme = new Microsoft.OpenApi.OpenApiSecurityScheme
        {
            Type = Microsoft.OpenApi.SecuritySchemeType.ApiKey,
            In = Microsoft.OpenApi.ParameterLocation.Header,
            Name = "X-API-Key",
            Description = "Personal access token. Send as: X-API-Key: <token>",
        };

        document.Components ??= new Microsoft.OpenApi.OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, Microsoft.OpenApi.IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["ApiKey"] = apiKeyScheme;

        document.Security ??= [];
        document.Security.Add(new Microsoft.OpenApi.OpenApiSecurityRequirement
        {
            [new Microsoft.OpenApi.OpenApiSecuritySchemeReference("ApiKey", document)] = [],
        });
        return Task.CompletedTask;
    });
});

// ── Database (SQLite) ────────────────────────────────────────────────────────
// NOT wholly disposable. The note-metadata mirror (NoteCache) and embeddings are
// caches the files rebuild, but accounts, sessions, passkeys, TOTP, API keys,
// shares, webhooks, comments, notifications and instance settings live only here
// and in no per-account backup. Back up papyra.db with the rest of /data.
// Resolve the DB path at DI time (not builder time) so test/host config overrides
// of "Papyra:DataDir" are honored — same deferral the vault paths use below.
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var dbPath = PapyraPaths.DbPath(config, sp.GetRequiredService<IHostEnvironment>().ContentRootPath);
    Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
    options.UseSqlite($"Data Source={dbPath}");
    options.AddInterceptors(new SqlitePragmaInterceptor(config.GetValue(SqlitePragmaInterceptor.FeatureKey, true)));
});

// Zero-trust markdown engine (filesystem is the authority; this is the only
// thing that serializes notes to/from .md). Locked notes are sealed on the way
// to disk with each user's key (LockedNoteCipher), and swept into that form at
// boot wherever they are still readable (LockedNoteSealer).
builder.Services.AddSingleton<LockedNoteCipher>();
builder.Services.AddSingleton<MarkdownStorageService>();
builder.Services.AddSingleton<LockedNoteSealer>();

// Per-user manual note ordering (drag positions), persisted under .papyra/.
builder.Services.AddSingleton<OrderStore>();

// Per-user category registry (promoted tags + colours), persisted under .papyra/.
builder.Services.AddSingleton<CategoryStore>();

// The journal: day-wise entries (Kind=journal notes) and the person's journal preferences.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<JournalSettings>();
builder.Services.AddSingleton<JournalTemplates>();
builder.Services.AddSingleton<JournalService>();
builder.Services.AddSingleton<TodoDueIndex>();
builder.Services.AddSingleton<TodoSettings>();
builder.Services.AddSingleton<ReminderLedger>();
builder.Services.AddSingleton<ITodoReminderSink, EmailTodoReminderSink>();
builder.Services.AddSingleton<TodoReminderService>();

// ── Reactive observer: keep the in-memory vault in sync with the .md files ────
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<VaultState>();
// Which notes embed which attachment — parsed once per body, shared by share
// scoping, the vault gate on media and (later) orphan pruning.
builder.Services.AddSingleton<MediaReferences>();
// Derived attachment state (meta, posters, thumbnails) under users/{uid}/.papyra/media.
builder.Services.AddSingleton<MediaMetaStore>();
// Optional HEIC thumbnails through libheif's heif-convert (Media:HeifConvert; off by default).
builder.Services.AddSingleton<HeicConverter>();
// Per-request resolver for media reached through a share.
builder.Services.AddScoped<SharedMedia>();
builder.Services.AddSingleton(_ => new ShareUploads(TimeProvider.System));
builder.Services.AddSingleton<WriteRing>();
// Gives .md files other tools create without an `id:` one (watcher + cold boot).
builder.Services.AddSingleton<ForeignNoteAdopter>();
builder.Services.AddSingleton(sp => new VaultObserverOptions
{
    UsersDir = PapyraPaths.UsersDir(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IHostEnvironment>().ContentRootPath),
});

// ── Ephemeral full-text index (Lucene — disposable; rebuilt from the .md files) ─
// A note's document also carries the text read out of its attachments (OCR,
// transcripts — sidecars, so every rebuild keeps it); never for a Secure note.
builder.Services.AddSingleton<MediaTextStore>();
builder.Services.AddSingleton(sp =>
{
    var texts = sp.GetRequiredService<MediaTextStore>();
    return new SearchIndexService(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>())
    {
        AttachmentText = (uid, note) => texts.ForBody(uid, note.Body),
    };
});

// AES-GCM encrypted, password-derived vault backups (generate + restore).
builder.Services.AddSingleton<EncryptedBackupService>();
builder.Services.AddSingleton<BackupLayout>();

// Timestamped version history per note (throttled + age-pruned), for recovery.
builder.Services.AddSingleton<SnapshotService>();

// In-memory registry of sync-tool conflict copies awaiting resolution (disposable;
// rebuilt from disk by the cold-boot diff + watcher).
builder.Services.AddSingleton<ConflictState>();

// Reconcile disk vs the caches on boot (before ports open), then watch live, then
// sweep orphaned media nightly. Order matters: the cold-boot diff runs first.
// The observer is a singleton too so the setup/provision flow can call WatchUser
// when a new tenant's vault is created.
builder.Services.AddSingleton<VaultObserver>();
// Every background job reports here, so "what is Papyra doing when nobody is
// looking" has an answer that is not the server log.
builder.Services.AddSingleton<JobRegistry>();

// The instance's own rolling log for Settings → Logs: every ILogger call is
// scrubbed of personal data (LogScrubber) and kept as hourly files under
// .papyra/logs, expired by the retention the admin picks.
builder.Services.AddSingleton<ActivityLogStore>();
builder.Services.AddSingleton<ILoggerProvider, ActivityLoggerProvider>();
// The daily "is there a newer Papyra?" check — see Storage/UpdateCheck.cs for all it sends.
builder.Services.AddHttpClient("update-check").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10));
// Never from a development host (`dotnet run`, the test suite): only a real deployment counts as an install.
// Optional: PAPYRA_UPDATE_CHECK_ENABLED=false (Features:UpdateCheck) turns it off.
builder.Services.AddSingleton(sp => new UpdateStatus(
    ReadServerVersion(sp.GetRequiredService<IWebHostEnvironment>().WebRootPath),
    !sp.GetRequiredService<IWebHostEnvironment>().IsDevelopment(),
    sp.GetRequiredService<IConfiguration>().GetValue(UpdateStatus.FeatureKey, true)));
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
builder.Services.AddHostedService<LogCleanupJob>();

builder.Services.AddHostedService<ColdBootDiffService>();
builder.Services.AddHostedService<LockedNoteSweepService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<VaultObserver>());
// Registered as a singleton as well as a hosted service so the housekeeping
// endpoint can run the same sweep on demand — a 24h timer is not something an
// admin (or a test) can wait for.
builder.Services.AddSingleton<OrphanPruneService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OrphanPruneService>());

// Permanently purges trashed notes once they outlive the retention window.
builder.Services.AddHostedService<TrashPurgeService>();
builder.Services.AddHostedService<JournalReminderJob>();
builder.Services.AddHostedService<TodoReminderJob>();
// Daily search rebuild — the safety net under live indexing (see SearchRebuildJob).
builder.Services.AddHostedService<SearchRebuildJob>();
// Readable file names for notes still stored under an id (see NoteFileNamingJob).
builder.Services.AddHostedService<NoteFileNamingJob>();
// Drops the unused ^block markers older versions stamped on every line.
builder.Services.AddHostedService<BlockAnchorCleanupJob>();
// Purges accounts a week after their owner asked, with daily reminders.
builder.Services.AddHostedService<AccountDeletionJob>();

// Hard-deletes expired / view-exhausted share links (burn-after-reading cleanup).
builder.Services.AddHostedService<ShareCleanupService>();

// Phase 15.2 housekeeping: drop block grants whose source note or anchor is gone.
builder.Services.AddHostedService<GrantCleanupService>();

// Body changes made for someone other than the owner's editor (sharee edits,
// archive cards, transcripts): locked, snapshotted, live-room aware.
builder.Services.AddSingleton<NoteBodyWriter>();

// Text read out of attachments — local OCR (Tesseract) and transcription
// (Whisper), each a no-op unless configured — through one persisted, retrying
// queue fed by note saves, a boot scan and per-user media watchers.
builder.Services.AddSingleton<OcrProcessorService>();
builder.Services.AddSingleton<ISpeechProbe, SpeechProbe>();
builder.Services.AddSingleton<SpeechSettings>();
builder.Services.AddSingleton<SpeechPrefsStore>();
builder.Services.AddSingleton<SpeechUsageStore>();
builder.Services.AddSingleton<ExternalTranscriber>();
builder.Services.AddSingleton<SpeechModelService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SpeechModelService>());
builder.Services.AddSingleton<AudioTranscriptionService>();
builder.Services.AddSingleton<IMediaJobHandler>(sp => sp.GetRequiredService<OcrProcessorService>());
builder.Services.AddSingleton<IMediaJobHandler>(sp => sp.GetRequiredService<AudioTranscriptionService>());
builder.Services.AddSingleton<MediaJobQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MediaJobQueue>());

// Read-it-later web archiver: SSRF-guarded background fetch of URLs found in notes.
// Singleton so the note-write endpoint enqueues onto the same instance the worker drains.
builder.Services.AddSingleton<WebArchiverService>();
builder.Services.AddSingleton<ClipLedger>();
builder.Services.AddSingleton<ClipPairingStore>();
builder.Services.AddSingleton<IClipFetcher, PublicClipFetcher>();
builder.Services.AddSingleton<CaptureSink>();
builder.Services.AddSingleton<CaptureSettingsStore>();
builder.Services.AddSingleton<CaptureHistory>();
builder.Services.AddSingleton<CaptureRouter>();
builder.Services.AddSingleton<CaptureLinks>();
builder.Services.AddSingleton<TelegramCapture>();
builder.Services.AddSingleton<NtfyCapture>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NtfyCapture>());
builder.Services.AddSingleton<DiscordGateway>();
builder.Services.AddSingleton<DiscordCapture>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordCapture>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebArchiverService>());

// Event-driven outbound webhooks (HMAC-signed). Singleton so the note-write endpoint
// enqueues onto the same instance the dispatcher worker drains.
builder.Services.AddSingleton<WebhookDispatcherService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookDispatcherService>());

// Phase 15.2: @mention → a block reference in the mentioned user's inbox.
builder.Services.AddSingleton<MentionDeliveryService>();
// Links follow a note's new title; mentions follow a person's new username.
builder.Services.AddSingleton<RenamePropagationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RenamePropagationService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MentionDeliveryService>());

// Native git sync of the notes vault. Singleton so the manual-trigger endpoint runs
// the same instance as the background loop. Idle until a remote is configured.
builder.Services.AddSingleton<GitSyncService>();
// Accounts-and-settings backup: the database no per-account backup carries, plus its key ring.
builder.Services.AddSingleton<InstanceBackupService>();
builder.Services.AddHostedService<InstanceBackupJob>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GitSyncService>());
// Notifications to chat services (ntfy, Discord, Telegram). The providers are registered one by one
// as they land; this is the queue and the retry loop they all share.
builder.Services.AddSingleton<OutboundPolicy>();
builder.Services.AddSingleton<NtfyChannel>();
builder.Services.AddSingleton<INotificationChannel>(sp => sp.GetRequiredService<NtfyChannel>());
builder.Services.AddSingleton<DiscordBot>();
builder.Services.AddSingleton<DiscordChannel>();
builder.Services.AddSingleton<INotificationChannel>(sp => sp.GetRequiredService<DiscordChannel>());
builder.Services.AddSingleton<TelegramApi>();
builder.Services.AddSingleton<TelegramChannel>();
builder.Services.AddSingleton<INotificationChannel>(sp => sp.GetRequiredService<TelegramChannel>());
// Connects Telegram chats: reads what people send the bot (a long poll — no public address needed).
builder.Services.AddSingleton<TelegramLinker>();
builder.Services.AddHostedService<TelegramPoller>();
builder.Services.AddSingleton<ChannelDeliveryService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChannelDeliveryService>());

// ── WebAuthn (biometric gatekeeper) ─────────────────────────────────────────────
// No fixed relying party: it is resolved per request from the address the app was
// opened on (Security/WebAuthnRelyingParty.cs). WebAuthn:ServerDomain optionally
// names a parent domain to share passkeys across subdomains; WebAuthn:Origins
// lists extra origins for a split front-end. Verification is Fido2NetLib's.
// The one door to every AI backend (Ollama / OpenAI / Anthropic). Timeouts are set
// per purpose because the jobs differ by orders of magnitude: a status probe must
// fail fast enough that the settings page never hangs on it, while a model pull is
// several gigabytes over whatever connection the self-hoster has.
// Admin's "Test" on the SSO guide: fetch the provider's discovery document.
builder.Services.AddHttpClient("sso-probe").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddHttpClient("ai-probe").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddHttpClient("ai-embed").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHttpClient("ai-chat").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromMinutes(5));
builder.Services.AddHttpClient("ai-pull").ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<AiClient>();

// The assistant is held back for a later release. Everything below stays wired
// up so it returns by flipping one setting, but with the feature off the routes
// 404 and nothing reaches out to a model. See Features/AiFeature.cs.
var aiEnabled = AiFeature.Enabled(builder.Configuration);

// Local semantic index: chunks + embeds notes into the SQLite vector cache.
// Singleton so the note-write endpoint enqueues onto the worker's instance.
// Constructed by hand rather than by DI so the feature switch can be passed in:
// with the assistant off the service accepts writes and drops them, which keeps
// the note-write path free of feature checks.
builder.Services.AddSingleton(sp => new EmbeddingService(
    sp.GetRequiredService<IServiceScopeFactory>(),
    sp.GetRequiredService<AiClient>(),
    sp.GetRequiredService<VaultState>(),
    sp.GetRequiredService<ILogger<EmbeddingService>>(),
    aiEnabled));
if (aiEnabled) builder.Services.AddHostedService(sp => sp.GetRequiredService<EmbeddingService>());

// Retrieval-augmented chat over the vault (configured LLM + the vector cache).
builder.Services.AddSingleton<RagChatService>();

// Pending challenges + unlock tokens outlive a request, so they're singletons; the
// service itself is scoped because IFido2 and the DbContext are.
builder.Services.AddSingleton<WebAuthnChallengeStore>();
builder.Services.AddSingleton<UnlockTokenStore>();
builder.Services.AddScoped<BiometricAuthService>();
builder.Services.AddScoped<VaultPinService>();
builder.Services.AddScoped<TotpService>();
builder.Services.AddScoped<StepUpService>();
builder.Services.AddSingleton<PendingSignInStore>();

// Background import queue: drains uploaded Obsidian/Keep archives into the vault
// off the request thread, pushing progress over SignalR. Singleton so the endpoint
// can Enqueue onto the same instance the hosted worker drains.
builder.Services.AddSingleton<SearchRebuilder>();
builder.Services.AddSingleton<ExportTicketStore>();
builder.Services.AddSingleton<BlockAnchorCleanup>();
builder.Services.AddSingleton<AccountDeletion>();
builder.Services.AddSingleton<LinkPreviewService>();
builder.Services.AddSingleton<EmbedResolverService>();
builder.Services.AddSingleton<ImportService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ImportService>());

// Real-time push: the observer broadcasts metadata-only note events to clients.
builder.Services.AddSignalR();
// Live collaboration: the embedded engine (papyra.collab) runs as a child
// process of this API — see Collab/CollabHost.cs. Nothing to configure.
builder.Services.AddCollab(builder.Configuration);

// ── Cookie auth ──────────────────────────────────────────────────────────────
// Sessions ride a single HttpOnly cookie. SameSite=Strict + (in prod) Secure;
// sliding expiry keeps active users signed in. The SPA is same-origin in prod,
// so we never need to surface this cookie to JS. Unauthenticated API calls get a
// flat 401 (no login redirect) so the client router can route to /login itself.
// Optional OIDC SSO: enabled only when an Authority + ClientId are configured, so
// the default password-only deployment needs no IdP. SameSite must relax to Lax for
// the external redirect callback to carry the correlation cookie back.
// Seed values from appsettings/environment. These are only a *starting point*
// now: the live configuration lives in the database so an admin can set SSO up
// from the Settings UI, which is the only route available to someone running the
// published container. Anything found here is imported once, on first boot.
var oidcSeed = builder.Configuration.GetSection("Oidc").Get<OidcSettings>();

// Instance configuration (SSO, outbound mail) an admin edits from the UI.
builder.Services.AddSingleton<SecretBox>();
builder.Services.AddSingleton<InstanceConfigStore>();

// The cookie is only as durable as the key ring that signs it. By default those
// keys live in the container's ephemeral filesystem, so every restart or image
// upgrade silently signed every user out (and, with the offline outbox, stranded
// queued edits behind a 401). Persist them on the mounted /data volume instead.
var keysDir = PapyraPaths.DataProtectionKeysDir(builder.Configuration, builder.Environment.ContentRootPath);
Directory.CreateDirectory(keysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    // Pin the discriminator: it otherwise derives from the content root path,
    // which differs between `dotnet run` and the container image.
    .SetApplicationName("Papyra");

// Whether the session cookie may ride a plain-HTTP request.
//
// A `Secure` cookie is one a browser will only send back over a connection it
// considers trustworthy. `localhost` always counts, which is why this never
// shows up in local testing — but a self-hoster reaching the container at
// `http://100.64.22.10:11033` over a VPN does not, so Chrome silently discards
// the cookie at login and every subsequent request arrives anonymous. The
// symptom is "signing in appears to work, then every refresh signs me out",
// with no error anywhere to explain it.
//
// TLS remains the right answer for anything reachable from an untrusted
// network, so this stays off by default. It exists because a WireGuard/
// Tailscale tunnel already encrypts the transport, and demanding a certificate
// on top of that is a real cost with no attacker it defends against.
//
// SameAsRequest, not None: a deployment that later gains TLS goes straight back
// to marking the cookie Secure on HTTPS requests without touching this setting.
var allowInsecureCookies = builder.Configuration.GetValue("Papyra:AllowInsecureCookies", false);

var authBuilder = builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme);

authBuilder.AddCookie(options =>
    {
        options.Cookie.Name = "papyra.auth";
        options.Cookie.HttpOnly = true;
        // OIDC bounces the browser to the IdP and back; a Strict cookie wouldn't ride
        // the cross-site return, so relax to Lax when SSO is on (still not None).
        // Lax, not Strict. SSO is now configurable at runtime, so the cookie
        // policy can no longer be decided from startup config: an admin who
        // enables SSO under a Strict cookie would get a login loop, because the
        // correlation cookie is not sent on the IdP's top-level redirect back.
        // Lax still withholds the cookie from cross-site POST/PUT/DELETE, which
        // is every state-changing route Papyra has; Strict only added protection
        // for cross-site *navigation*, and Papyra's GETs are reads.
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() || allowInsecureCookies
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        // API, not MVC: answer with status codes instead of 302 redirects.
        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

// SSO. Each provider in Settings → SSO is its own OIDC scheme ("oidc" for the
// original single provider, "oidc-{id}" for the rest), added and removed at
// runtime as the admin edits the list (SsoProviders.SyncSchemesAsync) — no
// restart. Every scheme gets its options from OidcOptionsConfigurator, which
// reads the stored provider, and shares the event handlers below.
builder.Services.AddSingleton(new SsoHooks(new OpenIdConnectEvents
{
    // The redirect_uri must be exactly what Settings → SSO told the admin to
    // register. Left alone, the handler builds it from the request's own
    // scheme/host — behind a TLS-terminating proxy that is `http://…` or an
    // internal host, and the IdP rejects it.
    OnRedirectToIdentityProvider = async ctx =>
    {
        // The handler itself carries this value in state to the code redemption
        // (it Items.Add()s it after this event — setting that key here too threw
        // "same key already added" and turned every SSO click into a 500).
        ctx.ProtocolMessage.RedirectUri = await PublicRedirectUri(ctx.HttpContext, ctx.Scheme.Name);
    },
    OnAuthorizationCodeReceived = async ctx =>
    {
        if (ctx.TokenEndpointRequest is { } req)
            req.RedirectUri = await PublicRedirectUri(ctx.HttpContext, ctx.Scheme.Name);
    },
    // Anything that goes wrong on the way back (state/correlation lost, the
    // IdP refusing the code, a token that fails validation, a throw below)
    // lands here. Unhandled it is a bare 500; the admin needs the log line
    // and the person needs the sign-in page with a reason.
    // The reference rides to the sign-in page, so "SSO failed (ref E7K2-QX9M)"
    // finds this log line.
    OnRemoteFailure = ctx =>
    {
        var errorId = ErrorPages.NewErrorId();
        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Papyra.Sso")
            .LogWarning(ctx.Failure, "SSO sign-in via {Scheme} failed ({ErrorId}): {Reason}", ctx.Scheme.Name, errorId, ctx.Failure?.Message);
        ctx.HandleResponse();
        ctx.Response.Redirect($"{ctx.HttpContext.BasePath()}/login?sso=failed&ref={errorId}");
        return Task.CompletedTask;
    },
    // Existing accounts only — SSO never creates one. Within a provider the
    // IdP's `sub` is the durable key (an ExternalLogin row). The first sign-in
    // through a provider links it to the Papyra account whose email matches
    // the IdP's `email` claim; after that only `sub` is consulted, so a later
    // email change on either side doesn't matter. Then swap in an
    // internal-claims principal so the cookie carries our UserId (chroot key).
    OnTokenValidated = async ctx =>
    {
        var sp = ctx.HttpContext.RequestServices;
        var db = sp.GetRequiredService<AppDbContext>();
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Papyra.Sso");
        var ct = ctx.HttpContext.RequestAborted;
        var provider = SsoProviders.IdFromScheme(ctx.Scheme.Name) ?? SsoProviders.LegacyId;

        var ext = ctx.Principal;
        var sub = ext?.FindFirstValue(ClaimTypes.NameIdentifier) ?? ext?.FindFirstValue("sub");
        if (string.IsNullOrEmpty(sub)) { ctx.Fail("OIDC token carries no subject."); return; }

        var login = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Provider == provider && l.Subject == sub, ct);
        var user = login is null ? null : await db.Users.FindAsync([login.UserId], ct);
        if (user is null)
        {
            var email = (ext?.FindFirstValue(ClaimTypes.Email) ?? ext?.FindFirstValue("email") ?? string.Empty).Trim();
            // The IdP's email is trusted for this one-time link (email_verified
            // isn't required: some IdPs send false for every user). Settings → SSO
            // tells the admin to keep people from editing their own address.
            var matches = email.Length == 0
                ? []
                : await db.Users.Where(u => u.Email.ToLower() == email.ToLower()).Take(2).ToListAsync(ct);
            // Exactly one: two accounts sharing an address is ambiguous, and
            // guessing would hand one person the other's vault. And an account
            // already linked to a different identity at this provider stays with it.
            var target = matches.Count == 1 ? matches[0] : null;
            if (target is not null && await db.ExternalLogins.AnyAsync(l => l.UserId == target.Id && l.Provider == provider, ct))
                target = null;
            if (target is null)
            {
                log.LogWarning(
                    "SSO sign-in via {Provider} refused: no single unlinked Papyra account with email {Email} (sub {Sub}, matches {Count})",
                    provider, email, sub, matches.Count);
                ctx.HandleResponse();
                ctx.Response.Redirect($"{ctx.HttpContext.BasePath()}/login?sso=no_account");
                return;
            }
            user = target;
            db.ExternalLogins.Add(new ExternalLogin { UserId = user.Id, Provider = provider, Subject = sub, CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync(ct);
            log.LogInformation("Linked {Provider} identity {Sub} to @{Username} by email", provider, sub, user.Username);
        }

        if (user.DisabledUtc is not null)
        {
            // Back to the sign-in page with the reason, not an error page.
            ctx.HandleResponse();
            ctx.Response.Redirect($"{ctx.HttpContext.BasePath()}/login?disabled=1");
            return;
        }
        await SignInNotices.RecordAsync(ctx.HttpContext, db, sp.GetRequiredService<EmailSender>(), user, "Single sign-on", ct);

        // The identity provider already asked for whatever second factor
        // it enforces, so SSO skips Papyra's own two-step sign-in.
        var sid = await Sessions.CreateAsync(ctx.HttpContext, db, user, remember: false, "Single sign-on", ct);
        ctx.Principal = Sessions.Principal(user, sid);
    },
}));
builder.Services.ConfigureOptions<OidcOptionsConfigurator>();
// The static "oidc" scheme; the rest are registered from the stored list at startup.
authBuilder.AddOpenIdConnect("oidc", _ => { });

builder.Services.AddAuthorization();

builder.Services.AddSingleton<LoginThrottle>();
// Outbound mail. Singleton like the config it reads; every send is best-effort.
builder.Services.AddSingleton<EmailSender>();
builder.Services.AddHostedService<EmailOutboxService>();

const string ClipPairRateLimit = "clip-pair";
const string UserSearchRateLimit = "user-search";
const string AuthRateLimit = "auth";
const string PreviewRateLimit = "previews";
const string EmbedRateLimit = "embeds";
const string ClientLogRateLimit = "client-logs";

// The mention typeahead is the one endpoint on which any tenant can ask about
// accounts other than their own, so it gets a per-account budget: comfortably
// more than a person types, far less than a cheap walk of the user table. Keyed
// on the caller's user id (falling back to the remote address for an unauthenticated
// request, which 401s anyway) so one noisy account can't spend everyone's budget.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(ClipPairRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy(ClipEndpoints.RateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy(UserSearchRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? ctx.Connection.RemoteIpAddress?.ToString()
                ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromSeconds(10),
                QueueLimit = 0, // shed instead of queueing: a stale suggestion is useless
            }));

    // Browser errors sent to the instance log: a crash loop must not fill it.
    options.AddPolicy(ClientLogRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // Credential endpoints, keyed on the caller's address — the blunt half of the
    // brute-force defence, and the half a reverse proxy weakens: without
    // Papyra:TrustedProxies every request arrives from the proxy's address and
    // shares one bucket, as do all users behind a single NAT.
    //
    // That shared bucket is why this ceiling is loose. LoginThrottle is the
    // control that actually caps guessing (10 per account per 15 min) and it is
    // immune to network shape; this only exists to blunt a naive flood. Tuned
    // down to 20/min it was measurably harmful — one attacker spent the budget
    // and a bystander on the same address was refused a correct password until
    // the window rolled over.
    options.AddPolicy(AuthRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // Link previews: per account, generous enough for a desk full of links
    // (cached server-side, so repeats are free), and apart from the sign-in
    // bucket so browsing notes can never lock anyone out of logging in.
    // Embedding a link: someone pasting links into notes, one probe each (cached
    // an hour). Its own bucket, so embeds never eat the link previews' budget.
    options.AddPolicy(EmbedRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
    options.AddPolicy(PreviewRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // Attachment uploads, per account. Roomy enough to drop a whole camera roll
    // (a burst queues rather than failing), firm enough that a runaway client
    // can't write to disk as fast as the network allows.
    options.AddPolicy(MediaEndpoints.UploadRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 200,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));

    options.AddPolicy(TranscriptionEndpoints.DictateRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    // "Send a test" to a chat service: a request to a third party each time, so a few per minute per account.
    options.AddPolicy(ChannelEndpoints.TestRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    // Live-editing tickets: one per (re)connect of each open note/tab, so a healthy
    // client asks a handful of times an hour. Per account, well above a desk of
    // tabs riding out a flaky network, far below a loop hammering the endpoint.
    options.AddPolicy(CollabEndpoints.TicketRateLimit, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

// Behind a reverse proxy every request otherwise arrives from the proxy's address
// (Docker's bridge gateway, 172.x/192.168.x), which collapses the IP-keyed limiter
// into one shared bucket and shows the proxy under Signed-in devices instead of the
// client. So X-Forwarded-For/-Proto are honoured from private and loopback
// addresses by default — where a self-hosted proxy lives — walking back through
// every trusted hop to the first public one. A public caller can't forge its
// address this way; only something already on the private network can.
//
// PAPYRA_TRUSTED_PROXIES narrows that to named IPs/CIDRs, or `none` turns it off
// (Papyra exposed directly on a LAN it doesn't trust). Development keeps it off
// unless named: the dev sign-in bypass keys on a loopback peer.
var trustedProxies = builder.Configuration.GetSection("Papyra:TrustedProxies").Get<string[]>() ?? [];
var forwardedNetworks = ForwardedNetworks(trustedProxies, builder.Environment.IsDevelopment());
if (forwardedNetworks.Count > 0)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = null; // CDN → proxy → Papyra: resolve every trusted hop
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var network in forwardedNetworks) options.KnownIPNetworks.Add(network);
    });
}

// CORS is a dev affordance: in prod the SPA is served same-origin from wwwroot,
// so cross-origin requests never happen. Enable it only in Development, or in prod
// when a self-hoster explicitly lists origins (split reverse-proxy deploy). Never a
// wildcard — credentialed requests require named origins anyway.
var configuredOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>();
var enableCors = builder.Environment.IsDevelopment() || configuredOrigins is { Length: > 0 };
var allowedOrigins = configuredOrigins ?? ["http://localhost:5173"];

if (enableCors)
{
    builder.Services.AddCors(options => options.AddPolicy("AllowedOrigins", policy =>
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials()));
}

var app = builder.Build();

// A queued instance restore (Settings → Instance backup, or the first screen) is
// swapped in here, before anything opens the database or the key ring.
PendingInstanceRestore.ApplyIfAny(app.Configuration, app.Environment.ContentRootPath, app.Logger);

// Whole-vault uploads — a backup restore, a Takeout/Obsidian import — are far
// bigger than Kestrel's ~28.6 MB default body limit, which used to refuse any
// real vault with pictures in it. They get their own ceiling (4 GB unless the
// operator sets Papyra:Limits:ImportMaxBytes).
var importMaxBytes = Math.Max(1_048_576L,
    app.Configuration.GetValue<long?>("Papyra:Limits:ImportMaxBytes") ?? 4L * 1024 * 1024 * 1024);

// Say it out loud. This weakens a real defence, and the person who set it six
// months ago should be able to find out why their cookies are not Secure by
// reading the boot log rather than the source.
if (allowInsecureCookies && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning(
        "Papyra:AllowInsecureCookies is ON: the session cookie is sent over plain HTTP. " +
        "Only safe when the transport is already private (a WireGuard/Tailscale tunnel, " +
        "or a host-only network). Anything reachable from an untrusted network needs TLS.");
}

// Run migrations on boot so papyra.db materializes before ports open.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate();
}

// Warm the instance config before the first request: the OIDC options
// configurator resolves synchronously inside the auth stack and cannot await.
{
    var instanceConfig = app.Services.GetRequiredService<InstanceConfigStore>();
    await instanceConfig.EnsureLoadedAsync();

    // One-time import of SSO settings that used to live in appsettings/env. An
    // existing deployment keeps working after upgrading without the admin having
    // to re-enter anything; from then on the database is the authority, so the
    // import never overwrites what they later change in the UI.
    if (!instanceConfig.Has(OidcKeys.Authority)
        && !string.IsNullOrWhiteSpace(oidcSeed?.Authority)
        && !string.IsNullOrWhiteSpace(oidcSeed.ClientId))
    {
        await instanceConfig.SetAsync(new Dictionary<string, string?>
        {
            [OidcKeys.Enabled] = "true",
            [OidcKeys.Authority] = oidcSeed.Authority,
            [OidcKeys.ClientId] = oidcSeed.ClientId,
            [OidcKeys.ClientSecret] = oidcSeed.ClientSecret,
            [OidcKeys.DisplayName] = oidcSeed.DisplayName ?? string.Empty,
        });
        app.Logger.LogInformation("Imported SSO configuration from appsettings into the database");
    }

    // One OIDC scheme per stored provider (see SsoProviders).
    await SsoProviders.SyncSchemesAsync(
        app.Services.GetRequiredService<IAuthenticationSchemeProvider>(),
        app.Services.GetRequiredService<IOptionsMonitorCache<OpenIdConnectOptions>>(),
        SsoProviders.Read(instanceConfig));
}

// One-time move of git sync from an instance-wide setting to a per-account one.
//
// The old config initialised a single repository over the *users* directory, so
// whoever set a remote was pushing every tenant's notes to it. Git sync is now
// per account and scoped to that account's own vault. The existing settings are
// handed to the first admin — the person who almost certainly entered them — so
// their backup keeps running, and the legacy keys are removed so the old
// instance-wide path can never be revived by a stale row.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var legacy = await db.Settings.Where(s => GitKeys.LegacyKeys.Contains(s.Key)).ToListAsync();
    if (legacy.Count > 0)
    {
        var owner = await db.Users
            .Where(u => u.Role == "Admin")
            .OrderBy(u => u.Id)
            .Select(u => u.Id)
            .FirstOrDefaultAsync();

        if (owner != 0)
        {
            var uid = owner.ToString();
            foreach (var row in legacy)
            {
                var suffix = row.Key["git.".Length..];
                var moved = GitKeys.Prefix(uid) + suffix;
                if (await db.Settings.FindAsync(moved) is null && !string.IsNullOrWhiteSpace(row.Value))
                    db.Settings.Add(new AppSetting { Key = moved, Value = row.Value });
            }
            app.Logger.LogWarning(
                "Git sync was instance-wide and pushed every user's notes. Moved that configuration "
                + "to admin user {User}; it now backs up only their own vault. Other users can set "
                + "up their own backup in Settings.", uid);
        }

        db.Settings.RemoveRange(legacy);
        await db.SaveChangesAsync();
    }
}

// Secrets typed into Settings (the SMTP password, SSO client secrets, git tokens) used to be stored
// as plain text. Seal the ones still in plain, once, so an upgrade needs nothing from the admin.
// Idempotent; a failure here never stops the boot (the plain values keep working).
using (var scope = app.Services.CreateScope())
{
    await SecretSettings.SealLegacyAsync(
        scope.ServiceProvider.GetRequiredService<AppDbContext>(),
        scope.ServiceProvider.GetRequiredService<SecretBox>(),
        app.Logger);
}

// Chat services set up in the environment (PAPYRA_NTFY_URL, PAPYRA_TELEGRAM_BOT_TOKEN, …) are imported once.
// In the background: the checks talk to the network, and starting up must not wait on them.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        await ChannelSeed.SeedAsync(
            app.Configuration, app.Services.GetRequiredService<InstanceConfigStore>(),
            app.Services.GetRequiredService<OutboundPolicy>(), app.Services.GetRequiredService<TelegramApi>(),
            app.Logger, app.Lifetime.ApplicationStopping);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        app.Logger.LogWarning("Chat notification settings from the environment could not be imported ({Type})", ex.GetType().Name);
    }
}));

// First in the pipeline so everything downstream — the rate limiter's partition
// key, the access log, the HTTPS check below — sees the real client rather than
// the proxy. See ForwardedNetworks for whom that trusts.
if (!appBase.IsRoot)
{
    app.UsePathBase(appBase.Path);
    app.UseRouting();
}
if (forwardedNetworks.Count > 0) app.UseForwardedHeaders();

// ── Unhandled errors ──────────────────────────────────────────────────────────
// Right after the real client address is known, so it wraps everything else.
// Anything that escapes a handler gets an error id, logged beside the full
// exception, and a readable answer: JSON the SPA renders for API calls, a
// Papyra-styled page for browser navigations (the SSO callback, redirects) —
// never the browser's bare "HTTP ERROR 500". See ErrorPages.
var errorDetails = app.Configuration.GetValue("Papyra:ErrorDetails", true);
var serverVersion = ReadServerVersion(app.Environment.WebRootPath);
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The client went away; there is nobody to answer.
    }
    catch (Exception ex)
    {
        var errorId = ErrorPages.NewErrorId();
        // The route template ("/api/notes/{id}") says where without saying whose;
        // the concrete path is for the host's console only (Settings → Logs drops it).
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(no route)";
        app.Logger.LogError(ex, "Unhandled error {ErrorId} on {Method} {Route} ({Path})", errorId, context.Request.Method, route, context.Request.Path.Value);
        if (context.Response.HasStarted) throw;
        await ErrorPages.WriteAsync(context, ErrorPages.For(context, ex, errorId, errorDetails, serverVersion));
    }
});

// ── Response hardening ────────────────────────────────────────────────────────
// Papyra serves its own SPA, so these apply to the whole origin. The CSP's
// script-src carries the hash of whatever inline script actually shipped in
// wwwroot/index.html (the anti-flash theme bootstrap), read once at startup.
var indexHtmlPath = Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html");
var appCsp = SecurityHeaders.AppPolicy(
    File.Exists(indexHtmlPath)
        ? SecurityHeaders.InlineScriptHashes(File.ReadAllText(indexHtmlPath))
        : []);
var docsCsp = SecurityHeaders.DocsPolicy();

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";              // legacy peer of frame-ancestors
    headers["Referrer-Policy"] = "no-referrer";
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    // Recording audio for transcription is a first-party feature; nothing else is.
    headers["Permissions-Policy"] = "camera=(), geolocation=(), microphone=(self)";

    // Only meaningful over TLS, and only outside Development, where a stray HSTS
    // header would pin localhost to https for months.
    if (context.Request.IsHttps && !app.Environment.IsDevelopment())
        headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";

    headers["Content-Security-Policy"] =
        context.Request.Path.StartsWithSegments("/docs")
        || context.Request.Path.StartsWithSegments("/openapi")
            ? docsCsp
            : appCsp;

    await next();
});

if (enableCors) app.UseCors("AllowedOrigins");

// ── Init gate ────────────────────────────────────────────────────────────────
// Until the first admin exists, every /api call (except the auth endpoints that
// create that admin) short-circuits to 428 Precondition Required so the SPA can
// route the user to the setup screen. Static files + Scalar stay reachable so the
// setup UI can load.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (path.StartsWithSegments("/api") && !path.StartsWithSegments("/api/auth"))
    {
        var db = context.RequestServices.GetRequiredService<AppDbContext>();
        if (!await db.Users.AnyAsync(context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status428PreconditionRequired;
            await context.Response.WriteAsJsonAsync(
                new { error = "Setup required.", code = "setup_required" },
                context.RequestAborted);
            return;
        }
    }

    await next();
});

var appShell = app.Services.GetRequiredService<AppShell>();
app.Use(async (context, next) =>
{
    if (!await appShell.TryServeAsync(context)) await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.File.Name;
        // The service worker and the shell must be revalidated on every load, or
        // an upgrade never reaches an open tab: without an explicit header the
        // browser heuristically caches /sw.js and keeps serving the previous
        // worker, which keeps serving the previous bundle. /assets/* is content-
        // hashed, so that stays immutable and long-lived.
        if (path is "sw.js" or "index.html")
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    },
});

// The services that are simply always on. They have no timer and nothing to
// trigger, but leaving them off the Jobs screen would suggest Papyra does less
// in the background than it does.
{
    var jobs = app.Services.GetRequiredService<JobRegistry>();
    jobs.RegisterContinuous("vault-watcher", "Watch your notes folder",
        "Notices when a note changes on disk — edited by another app, restored from a backup, "
        + "or synced in — and brings it into Papyra without you doing anything.");
    jobs.RegisterContinuous("mention-delivery", "Deliver mentions",
        "When someone names you in a note, this puts a notice in your inbox and emails you if you asked it to.");
    jobs.RegisterContinuous("search-index", "Keep search up to date",
        "Re-reads a note the moment it changes so searching finds what you wrote a second ago.");
    jobs.RegisterContinuous("webhooks", "Send webhooks",
        "Passes changes on to anything you have connected to Papyra, retrying if it can't be reached.");

    // A housekeeping job that starts failing is the admins' business.
    var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
    var mailer = app.Services.GetRequiredService<EmailSender>();
    jobs.OnFailure = async (job, error) =>
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var admin in await db.Users.Where(u => u.Role == "Admin" && u.DisabledUtc == null).ToListAsync())
            mailer.NotifyInBackground(admin, NotificationCatalog.AdminJobFailed,
                $"“{job.Name}” failed on your Papyra",
                $"The background job “{job.Name}” failed. It will try again on its next run; you'll hear again only "
                + "if it fails after working.\n\nSee Server settings → Jobs in Papyra for details, or run it again from there.",
                [new("Job", job.Name), new("Error", error.Length > 300 ? error[..300] + "…" : error)]);
    };
}

app.UseAuthentication();

// ── Development sign-in bypass ────────────────────────────────────────────────
// Treats a loopback request as an already-signed-in user, so a local browser
// session (or an automated UI run) reaches the app without going through the
// login form. Development convenience only: it hands out a session with no
// credential, which is exactly the thing the rest of this file exists to prevent.
//
// Three locks, all of which must be open:
//   1. the environment is Development,
//   2. `Papyra:DevSignInAs` names a user — absent, the middleware is never even
//      added to the pipeline, so there is nothing to misfire in production,
//   3. the request came from loopback, so a Development build accidentally
//      exposed to a network still refuses remote callers.
//
// `DevSignInBypassTests` asserts locks 1 and 2 hold. A null RemoteIpAddress is
// accepted because the in-process TestServer has no socket to report — a real
// Kestrel connection always has an address.
var devSignInAs = app.Configuration["Papyra:DevSignInAs"];
if (app.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(devSignInAs))
{
    app.Logger.LogWarning(
        "Development sign-in bypass ACTIVE: loopback requests are treated as '{User}' with no password. " +
        "Papyra:DevSignInAs must never be set outside local development.", devSignInAs);

    app.Use(async (context, next) =>
    {
        var remote = context.Connection.RemoteIpAddress;
        // A request carrying an API key is that key's, so scripts can be tried
        // against a dev server the browser is signed into by this bypass.
        var keyed = context.Request.Headers.ContainsKey("X-API-Key")
                    || context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal);
        if (context.User.Identity?.IsAuthenticated != true && !keyed && (remote is null || IPAddress.IsLoopback(remote)))
        {
            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            var user = await db.Users.FirstOrDefaultAsync(
                u => u.Username == devSignInAs, context.RequestAborted);
            if (user is not null)
            {
                // Same claim shape as SignInAsync: UserId as NameIdentifier, so the
                // per-tenant path jail scopes this session like any other.
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new Claim(ClaimTypes.Name, user.Username),
                    new Claim(ClaimTypes.Role, user.Role),
                ], "DevSignIn"));
            }
        }
        await next();
    });
}

// ── API-key auth ───────────────────────────────────────────────────────────────
// When a request arrives without a cookie session, resolve a personal-access-token
// from either the dedicated `X-API-Key: <token>` header or the standard
// `Authorization: Bearer <token>` form (SHA-256 lookup) and attach the owning user
// as the principal — built with the SAME UserId, so the key inherits the per-tenant
// chroot jail. The same RequireAuthorization endpoints then work for scripts and
// integrations, not just the browser.
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        var token = context.Request.Headers["X-API-Key"].ToString().Trim();
        if (token.Length == 0)
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (header.StartsWith("Bearer ", StringComparison.Ordinal))
                token = header["Bearer ".Length..].Trim();
        }

        if (token.Length > 0)
        {
            var hash = Sha256Hex(ApiKeyScopes.HashedForm(token));
            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            var key = await db.ApiKeys.FirstOrDefaultAsync(k => k.TokenHash == hash, context.RequestAborted);
            if (key is not null)
            {
                var user = await db.Users.FindAsync([key.UserId], context.RequestAborted);
                if (user is not null)
                {
                    key.LastUsedUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(context.RequestAborted);
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                        new Claim(ClaimTypes.Name, user.Username),
                        new Claim(ClaimTypes.Role, user.Role),
                        // Which key: a live note's presence and history name it.
                        new Claim(LiveAgentEdits.KeyIdClaim, key.Id.ToString()),
                        new Claim(LiveAgentEdits.KeyNameClaim, key.Name),
                        new Claim(ApiKeyScopes.ClaimType, ApiKeyScopes.Normalize(key.Scope)),
                    ], "ApiKey"));
                }
            }
        }
    }
    await next();
});

// ── Account standing: disabled, role, forced password change, deletion ───────
// Read from the database on every authenticated request rather than trusted from
// the cookie, so an administrator's decision takes effect on sessions that are
// already open — not at their next sign-in, up to a week later.
//
//   • Disabled: nothing gets through, API keys and the live-update socket
//     included, and the cookie is cleared so the browser lands on the sign-in page.
//   • Role: the claim is replaced with the current one, so a demoted admin loses
//     the admin routes on their very next request (and a promotion needs no
//     sign-out either).
//   • MustChangePassword: an account an admin provisioned (or reset) can only see
//     who it is, set a new password, and sign out. A flag the client could ignore
//     would be decoration, so the refusal lives here.
//   • Deletion scheduled: the account can only cancel.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (context.User.Identity?.IsAuthenticated == true
        && (path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs"))
        && int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var callerId))
    {
        var db = context.RequestServices.GetRequiredService<AppDbContext>();
        var flags = await db.Users
            .Where(u => u.Id == callerId)
            .Select(u => new { u.MustChangePassword, u.DeletionScheduledUtc, u.DisabledUtc, u.Role, HasTotp = db.UserAuthenticators.Any(a => a.UserId == u.Id) })
            .FirstOrDefaultAsync(context.RequestAborted);

        if (flags?.DisabledUtc is not null && !path.StartsWithSegments("/api/auth/logout"))
        {
            if (context.User.Identity.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme)
                await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            context.RequestServices.GetRequiredService<UnlockTokenStore>().RevokeUser(callerId.ToString());
            await Results.Json(
                new { error = "This account has been disabled. Ask your Papyra administrator.", code = "account_disabled" },
                statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }

        // Browser sessions are rows (Security/Sessions.cs): one ended from
        // Settings → Security stops here on its next request.
        var isCookie = context.User.Identity.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme;
        if (isCookie && flags is not null)
        {
            var now = DateTime.UtcNow;
            // A cookie from before sessions were tracked (no sid) is signed out
            // once; the next sign-in starts a tracked session.
            if (Sessions.CurrentSid(context.User) is not { } sid)
            {
                await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                if (!path.StartsWithSegments("/api/auth/logout"))
                {
                    await Results.Json(new { error = "Please sign in again.", code = "session_ended" },
                        statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                    return;
                }
            }
            else
            {
                var hash = Sessions.Hash(sid);
                var row = await db.UserSessions.FirstOrDefaultAsync(s => s.SessionHash == hash, context.RequestAborted);
                if (row is null || row.UserId != callerId || row.ExpiresUtc < now)
                {
                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    if (!path.StartsWithSegments("/api/auth/logout"))
                    {
                        await Results.Json(new { error = "You were signed out on this device.", code = "session_ended" },
                            statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                        return;
                    }
                }
                else if (now - row.LastSeenUtc > Sessions.TouchEvery)
                {
                    row.LastSeenUtc = now;
                    row.ExpiresUtc = now + (row.Remember ? Sessions.RememberFor : Sessions.DefaultFor);
                    row.LastIp = context.Connection.RemoteIpAddress?.ToString();
                    await db.SaveChangesAsync(context.RequestAborted);
                }
            }
        }

        if (flags is not null && context.User.FindFirstValue(ClaimTypes.Role) != flags.Role
            && context.User.Identity is ClaimsIdentity current)
        {
            var identity = new ClaimsIdentity(
                current.Claims.Where(c => c.Type != ClaimTypes.Role).Append(new Claim(ClaimTypes.Role, flags.Role)),
                current.AuthenticationType);
            context.User = new ClaimsPrincipal(identity);
        }

        var exempt = path.StartsWithSegments("/hubs")
            || path.StartsWithSegments("/api/auth/me")
            || path.StartsWithSegments("/api/auth/password")
            || path.StartsWithSegments("/api/auth/logout")
            || path.StartsWithSegments("/api/auth/totp");
        if (!exempt && flags is not null)
        {
            // An account on its way out can do one thing: cancel.
            if (flags.DeletionScheduledUtc is not null && !path.StartsWithSegments("/api/account/delete"))
            {
                await Results.Json(
                    new { error = "This account is scheduled for deletion.", code = "deletion_scheduled" },
                    statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
                return;
            }
            if (flags.MustChangePassword)
            {
                await Results.Json(
                    new { error = "Choose your own password before you carry on.", code = "password_change_required" },
                    statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
                return;
            }
            // Every account has an authenticator: sensitive steps ask for its
            // code. One signed in without (a new account, or after an admin reset
            // it) sets it up before anything else. Scripts on an API key are
            // left alone — they never answer a code anyway.
            if (!flags.HasTotp && isCookie)
            {
                await Results.Json(
                    new { error = "Set up an authenticator app to carry on.", code = "totp_setup_required" },
                    statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
                return;
            }
        }
    }
    await next();
});

// ── API-key scope: deny by default ───────────────────────────────────────────────
// A "journal" key reaches the journal API and nothing else; a "notes" key reaches
// everything but the journal (including any route that names a journal entry's id,
// so a route added later can't leak it). Cookie sessions are the owner and skip this.
app.Use(async (context, next) =>
{
    if (context.User.Identity?.AuthenticationType == "ApiKey")
    {
        var scope = ApiKeyScopes.Normalize(context.User.FindFirstValue(ApiKeyScopes.ClaimType));
        var path = context.Request.Path;
        var inJournal = path.StartsWithSegments("/api/journal");
        var allowed = scope switch
        {
            ApiKeyScopes.Journal => inJournal || path.StartsWithSegments("/health"),
            ApiKeyScopes.Capture => path.StartsWithSegments("/api/clip") || path.StartsWithSegments("/health"),
            _ => !inJournal && !JournalPaths.NamesAnEntry(path.Value + context.Request.QueryString.Value),
        };
        if (!allowed)
        {
            await Results.Json(
                new
                {
                    error = scope switch
                    {
                        ApiKeyScopes.Journal => "This key can only use the journal.",
                        ApiKeyScopes.Capture => "This key can only save clips.",
                        _ => "This key can't reach the journal.",
                    },
                    code = "key_scope",
                },
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            return;
        }
        if (ApiKeyReach.NeedsSignIn(context.Request.Method, path))
        {
            await Results.Json(
                new { error = "This needs you signed in, not an API key.", code = "key_forbidden" },
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            return;
        }
        context.User = ApiKeyReach.WithoutRoles(context.User);
    }
    await next();
});

app.UseAuthorization();

// After authentication, so a limiter partition can key on the caller's id rather
// than on a shared proxy address. Only endpoints that opt in are affected.
app.UseRateLimiter();

// ── SSO reachability backstop ─────────────────────────────────────────────────
// A challenge fetches the IdP's discovery document, so an authority that is
// wrong, unreachable, or not an OIDC provider throws from inside the handler.
// An admin now types that URL into a form, which makes misconfiguration an
// expected failure — and it has to read as one. An unhandled 500 says nothing
// about what to fix.
app.Use(async (context, next) =>
{
    var isSsoPath = context.Request.Path.StartsWithSegments("/api/auth/login/sso")
        || context.Request.Path.StartsWithSegments("/signin-oidc");
    if (!isSsoPath)
    {
        await next();
        return;
    }

    try
    {
        await next();
    }
    // The transport failure arrives buried: the handler throws
    // InvalidOperationException (IDX20803) wrapping an IOException (IDX20804)
    // wrapping the actual HttpRequestException, so only walking the whole chain
    // recognises it.
    catch (Exception ex) when (IsNetworkFailure(ex))
    {
        var errorId = ErrorPages.NewErrorId();
        app.Logger.LogWarning(ex, "SSO sign-in failed ({ErrorId}) — the configured authority was unreachable", errorId);
        // Anything already streamed can't be replaced with a clean error.
        if (context.Response.HasStarted) throw;
        // Someone clicked the button: back to the sign-in page with the reason,
        // not a page of JSON.
        if (context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Redirect($"{context.BasePath()}/login?sso=unreachable&ref={errorId}");
            return;
        }
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Couldn't reach the identity provider. Check the Authority URL in Server settings → Single sign-on.",
            errorId,
        });
    }
});

// ── Path-jail backstop ────────────────────────────────────────────────────────
// Any filename that escapes a tenant's vault throws SecurityException from
// PathGuard; translate it to a flat 403 (the breach is already logged at source).
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (SecurityException)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(
            new { error = "Forbidden.", code = "path_jail" },
            context.RequestAborted);
    }
});

// OpenAPI document + Scalar developer portal, mounted at /docs. Deliberately
// reachable in prod (a carve-out from P8 hardening) so self-hosters get live API
// docs; the documented surface is the same authenticated endpoints, gated by a
// personal access token (X-API-Key) the reader pastes into the portal.
app.MapOpenApi();

app.MapScalarApiReference("/docs", options =>
    options.WithTitle("Papyra API")
           .WithClassicLayout()
           .HideSearch()
           .HideDeveloperTools()
           .WithDocumentDownloadType(DocumentDownloadType.None)
           .DisableAgent()
           .WithCustomCss(".scalar-app .references-header { display: none !important; }"));

// ── Health ─────────────────────────────────────────────────────────────────
app.MapGet("/health", (ICollabEngine collab) => Results.Ok(new
    {
        status = "Healthy",
        app = "Papyra API",
        // ok | starting | degraded | disabled — degraded never makes the app
        // unhealthy: notes just use the classic editor.
        collab = collab.Status.ToString().ToLowerInvariant(),
        // ok | unavailable — the native image library didn't load on this
        // platform: attachments still serve, thumbnails fall back to originals.
        thumbnails = ImageProcessor.Available ? "ok" : "unavailable",
    }))
    .ExcludeFromDescription();

// ── Auth: first-admin setup ──────────────────────────────────────────────────
// One-shot bootstrap. Only succeeds while the user table is empty; the created
// account is always the admin. Login/logout + cookie sessions land in Sprint 6.2.
var auth = app.MapGroup("/api/auth").WithTags("Auth");

// A BCrypt hash no password will ever match, used to spend the same work on a
// login for an account that doesn't exist as on one that does. Computed once.
var DummyPasswordHash = SecretHasher.HashPassword(Guid.NewGuid().ToString("N"));

// ── First-run setup (guided) ─────────────────────────────────────────────────
// Every /setup route answers only while the instance has no accounts: the first
// person to reach a fresh Papyra is, by definition, the one setting it up — the
// rule POST /setup always had. Once the admin exists they all answer 409.
//
// The flow the SPA walks: (optionally) stage a backup to restore → username →
// email + a code sent to it (configuring outbound mail first if needed) →
// password → vault PIN → time zone → POST /setup, which creates the admin, sets
// the PIN and applies the staged backup in one go. Import and theme follow,
// signed in, through the ordinary endpoints.
auth.MapGet("/setup/status", async (AppDbContext db, EmailSender email, InstanceConfigStore config, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    return Results.Ok(new
    {
        needsSetup = !await db.Users.AnyAsync(ct),
        emailConfigured = email.IsConfigured,
        serverTimeZone = ServerTimeZoneId(),
    });
});

// Outbound mail, so the verification code has a way out. Same validation as the
// admin form; saving here switches mail on.
auth.MapPut("/setup/smtp", async (SmtpConfigWrite body, AppDbContext db, InstanceConfigStore config, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    var (values, problem) = SmtpValues(body with { Enabled = true });
    if (problem is not null) return Results.BadRequest(new { error = problem });
    await config.SetAsync(values!, ct);
    return Results.NoContent();
}).RequireRateLimiting(AuthRateLimit);

auth.MapPost("/setup/email/code", async (
    SetupEmailCodeRequest body, AppDbContext db, EmailSender email, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    var address = body.Email?.Trim() ?? string.Empty;
    if (!ProfileRules.IsEmail(address))
        return Results.BadRequest(new { error = "That doesn’t look like an email address.", field = "email" });
    if (!email.IsConfigured)
        return Results.BadRequest(new { error = "Papyra can't send email yet. Set up outgoing mail first.", code = "email_not_configured" });

    var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    db.AuthTokens.RemoveRange(db.AuthTokens.Where(t => t.Kind == "setup-email"));
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = SetupCodeHash(address, code),
        Kind = "setup-email",
        Email = address,
        ExpiresUtc = DateTime.UtcNow.AddMinutes(15),
    });
    await db.SaveChangesAsync(ct);

    var sent = await email.SendAsync(address, $"{code} is your Papyra setup code",
        $"You're setting up a new Papyra. Enter this code to confirm your email address:\n\n{code}\n\n"
        + "It works for 15 minutes. If you aren't setting up Papyra, ignore this email.",
        [new EmailDetail("Code", code)], ct);
    return sent.Sent
        ? Results.Ok(new { sentTo = address })
        : Results.BadRequest(new { error = $"The code couldn't be emailed: {sent.Error}", code = "send_failed" });
}).RequireRateLimiting(AuthRateLimit);

// Check a code without spending it, so the wizard can move on with confidence;
// POST /setup spends it.
auth.MapPost("/setup/email/verify", async (SetupEmailVerifyRequest body, AppDbContext db, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    return await LiveSetupCodeAsync(db, body.Email, body.Code, ct) is null
        ? Results.BadRequest(new { error = "That code is wrong or has expired.", field = "emailCode" })
        : Results.Ok(new { ok = true });
}).RequireRateLimiting(AuthRateLimit);

// The first admin's authenticator. A fresh Papyra usually has no outgoing mail,
// so an emailed code can't be the account's proof of identity; an authenticator
// app needs nothing from the server but a clock. The secret travels back with
// POST /setup (there is no account to keep it on yet) and is only stored once a
// code from it has been checked.
auth.MapPost("/setup/totp", async (SetupTotpRequest body, AppDbContext db, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    var secret = Totp.NewSecret();
    var account = string.IsNullOrWhiteSpace(body.Account) ? "admin" : body.Account.Trim();
    return Results.Ok(new { secret, uri = Totp.ProvisioningUri(secret, account) });
}).RequireRateLimiting(AuthRateLimit);

// A matching code is remembered for the rest of the wizard: by the time POST
// /setup runs, minutes later, the code typed here has long rolled over.
auth.MapPost("/setup/totp/verify", async (TotpVerifyRequest body, AppDbContext db, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    var secret = body.Secret?.Trim() ?? string.Empty;
    if (Totp.Match(secret, body.Code, DateTimeOffset.UtcNow) is null)
        return Results.BadRequest(new { error = "That code didn’t match. Check the time on your phone and try the newest code.", field = "totpCode" });
    db.AuthTokens.RemoveRange(db.AuthTokens.Where(t => t.Kind == "setup-totp"));
    db.AuthTokens.Add(new AuthToken { TokenHash = SetupTotpHash(secret), Kind = "setup-totp", ExpiresUtc = DateTime.UtcNow.AddHours(1) });
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting(AuthRateLimit);

// Stage a backup to restore into the account about to be created: decrypt and
// unpack it now (so a wrong password is caught before anything else), report
// what it holds and the preferences it carries, and keep it until POST /setup.
// Multipart: kind=file (file + password) or kind=git (remoteUrl, branch, token,
// password when the repository is encrypted).
auth.MapPost("/setup/restore", async (
    HttpRequest request, AppDbContext db, EncryptedBackupService backup, GitSyncService git,
    IConfiguration config, IHostEnvironment env, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct)) return Results.Conflict(new { error = "Already initialized." });
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart upload." });
    var form = await request.ReadFormAsync(ct);
    var kind = form["kind"].ToString();
    var password = form["password"].ToString();

    // One staged restore at a time: starting another replaces it.
    var stagingRoot = SetupStagingRoot(config, env);
    if (Directory.Exists(stagingRoot)) DeleteDirectoryForce(stagingRoot);
    var id = Guid.NewGuid().ToString("N");
    var dir = Path.Combine(stagingRoot, id);
    var plain = Path.Combine(dir, "plain");
    Directory.CreateDirectory(dir);

    try
    {
        SetupRestoreMeta meta;
        if (kind == "file")
        {
            var file = form.Files["file"];
            if (file is null || file.Length == 0 || string.IsNullOrEmpty(password))
                return Results.BadRequest(new { error = "Choose the backup file and enter the password it was made with." });
            Directory.CreateDirectory(plain);
            await using var upload = file.OpenReadStream();
            try { await backup.RestoreAsync(upload, password, plain, ct); }
            catch (System.Security.Cryptography.CryptographicException)
            { return Results.BadRequest(new { error = "Wrong password, or the file is damaged.", code = "password_wrong" }); }
            catch (InvalidDataException)
            { return Results.BadRequest(new { error = "That isn't a Papyra backup file (.papyra-vault)." }); }
            meta = new SetupRestoreMeta(null, null, null, null, null, null);
        }
        else if (kind == "git")
        {
            var remote = form["remoteUrl"].ToString().Trim();
            if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return Results.BadRequest(new { error = "Paste the repository's https address, e.g. https://github.com/you/papyra-notes.git" });
            var branch = string.IsNullOrWhiteSpace(form["branch"]) ? "main" : form["branch"].ToString().Trim();
            var token = form["token"].ToString().Trim();
            var staged = await StageGitBackupAsync(remote, branch, token, password, plain, git, ct);
            if (staged.Error is not null) return Results.BadRequest(new { error = staged.Error, code = staged.Code });
            meta = new SetupRestoreMeta(remote, branch, token, staged.Source!.Mode, staged.Source.SealedKey, staged.Source.HeaderJson);
        }
        else return Results.BadRequest(new { error = "Restore from a file or a git repository." });

        await File.WriteAllTextAsync(Path.Combine(dir, "meta.json"), System.Text.Json.JsonSerializer.Serialize(meta), ct);
        return Results.Ok(new { restoreId = id, summary = BackupLayout.Summarize(plain) });
    }
    catch
    {
        DeleteDirectoryForce(dir);
        throw;
    }
    finally
    {
        // A failed attempt leaves nothing staged.
        if (!File.Exists(Path.Combine(dir, "meta.json")) && Directory.Exists(dir)) DeleteDirectoryForce(dir);
    }
}).DisableAntiforgery().RequireRateLimiting(AuthRateLimit)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(importMaxBytes))
    .WithFormOptions(multipartBodyLengthLimit: importMaxBytes);

auth.MapPost("/setup", async (
    SetupRequest body, HttpContext http, AppDbContext db, VaultObserver observer, EmailSender email,
    VaultPinService pins, TotpService totp, BackupLayout layout, GitSyncService git, VaultState state, MarkdownStorageService storage,
    SearchIndexService search, IHubContext<NotesHub> hub, IConfiguration config, IHostEnvironment env, CancellationToken ct) =>
{
    if (await db.Users.AnyAsync(ct))
        return Results.Conflict(new { error = "Already initialized." });

    if (string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
        return Results.BadRequest(new { error = "Username and password are required." });
    var username = body.Username.Trim();
    if (ProfileRules.UsernameProblem(username) is { } badName)
        return Results.BadRequest(new { error = badName, field = "username" });

    if (PasswordPolicy.Validate(body.Password) is { } setupWeak)
        return Results.BadRequest(new { error = setupWeak, field = "password" });

    // An address is confirmed with the code sent to it whenever this Papyra can
    // send mail. Without mail there is nothing to confirm it with, and it is
    // kept as typed.
    var address = body.Email?.Trim() ?? string.Empty;
    AuthToken? emailToken = null;
    if (address.Length > 0)
    {
        if (!ProfileRules.IsEmail(address))
            return Results.BadRequest(new { error = "That doesn’t look like an email address.", field = "email" });
        if (email.IsConfigured)
        {
            emailToken = await LiveSetupCodeAsync(db, address, body.EmailCode, ct);
            if (emailToken is null)
                return Results.BadRequest(new { error = "Confirm your email with the code we sent to it.", field = "emailCode" });
        }
    }

    // An authenticator is compulsory for the first admin: it is the account's
    // proof of identity before anything sensitive (a fresh Papyra usually has no
    // mail to send a code with). Proven either by a code now or by
    // /setup/totp/verify earlier in the wizard.
    if (string.IsNullOrWhiteSpace(body.TotpSecret))
        return Results.BadRequest(new { error = "Set up an authenticator app first.", field = "totpCode" });
    var totpSecret = body.TotpSecret.Trim();
    AuthToken? totpProof = null;
    var totpStep = Totp.Match(totpSecret, body.TotpCode, DateTimeOffset.UtcNow);
    if (totpStep is null)
    {
        var hash = SetupTotpHash(totpSecret);
        totpProof = await db.AuthTokens.FirstOrDefaultAsync(t => t.Kind == "setup-totp" && t.TokenHash == hash, ct);
        if (totpProof is null || totpProof.UsedUtc is not null || totpProof.ExpiresUtc < DateTime.UtcNow)
            return Results.BadRequest(new { error = "That authenticator code didn’t match. Try the newest one.", field = "totpCode" });
        // Nothing typed now to spend: refuse this step's code from here on.
        totpStep = Totp.StepAt(DateTimeOffset.UtcNow);
    }

    if (body.Pin is { Length: > 0 } && VaultPin.Validate(body.Pin) is { } badPin)
        return Results.BadRequest(new { error = badPin, field = "pin" });
    var zone = body.TimeZone?.Trim();
    if (!string.IsNullOrEmpty(zone) && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        return Results.BadRequest(new { error = "That isn’t a time zone this server recognises.", field = "timeZone" });
    if (body.Theme is not null && !ThemeChoice.IsValid(body.Theme))
        return Results.BadRequest(new { error = ThemeChoice.Problem, field = "theme" });

    // A staged restore is addressed by the id /setup/restore handed out — a GUID,
    // parsed as one so it can never name a path.
    string? restoreDir = null;
    if (!string.IsNullOrEmpty(body.RestoreId))
    {
        if (!Guid.TryParseExact(body.RestoreId, "N", out _)
            || !File.Exists(Path.Combine(SetupStagingRoot(config, env), body.RestoreId, "meta.json")))
            return Results.BadRequest(new { error = "The backup you chose is no longer staged. Choose it again.", field = "restore" });
        restoreDir = Path.Combine(SetupStagingRoot(config, env), body.RestoreId);
    }

    var user = new User
    {
        Username = username,
        Name = string.IsNullOrWhiteSpace(body.Name) ? username : body.Name.Trim(),
        Email = address,
        PasswordHash = SecretHasher.HashPassword(body.Password),
        PasswordChangedUtc = DateTime.UtcNow,
        Role = "Admin",
        TimeZone = string.IsNullOrEmpty(zone) ? null : zone,
        Theme = body.Theme,
    };

    db.Users.Add(user);
    if (emailToken is not null) emailToken.UsedUtc = DateTime.UtcNow;
    if (totpProof is not null) totpProof.UsedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    totp.Add(user.Id, "Authenticator app", totpSecret, totpStep.Value);
    await db.SaveChangesAsync(ct);

    observer.WatchUser(user.Id.ToString()); // create + watch the new tenant's vault
    if (body.Pin is { Length: > 0 }) await pins.SetAsync(user, body.Pin, ct);

    var restored = 0;
    if (restoreDir is not null)
    {
        try
        {
            await layout.ApplyAsync(Path.Combine(restoreDir, "plain"), user, db, restoreProfile: true, ct);
            // What was just chosen in the wizard beats what the backup remembered.
            if (!string.IsNullOrEmpty(zone)) user.TimeZone = zone;
            if (body.Theme is not null) user.Theme = body.Theme;
            if (!string.IsNullOrWhiteSpace(body.Name)) user.Name = body.Name.Trim();
            await db.SaveChangesAsync(ct);
            restored = await RescanUserAsync(user.Id.ToString(), config, env, state, storage, search, observer, hub, ct);

            var meta = System.Text.Json.JsonSerializer.Deserialize<SetupRestoreMeta>(
                await File.ReadAllTextAsync(Path.Combine(restoreDir, "meta.json"), ct));
            if (meta?.RemoteUrl is { Length: > 0 })
                await SaveGitBackupConfigAsync(db, git, user.Id.ToString(), meta.RemoteUrl, meta.Branch ?? "main", meta.Token,
                    new GitRestoreSource(meta.Mode ?? "plain", meta.SealedKey, meta.HeaderJson), body.Password, config, env, ct);
        }
        finally
        {
            DeleteDirectoryForce(restoreDir);
        }
    }

    await Sessions.SignInAsync(http, db, user, remember: false, "Setup", ct); // the first admin starts signed in
    return Results.Ok(new
    {
        user.Id, user.Username, user.Name, user.Email, user.Role, user.TimeZone, user.Theme,
        serverTimeZone = ServerTimeZoneId(), restored,
    });
}).RequireRateLimiting(AuthRateLimit);

// Validate credentials against the BCrypt hash and mint the session cookie. Same
// generic 401 for unknown user and bad password so we don't leak which one failed.
auth.MapPost("/login", async (
    LoginRequest body, HttpContext http, AppDbContext db, LoginThrottle throttle, EmailSender email,
    PendingSignInStore pending, StepUpService stepUp, TotpService totp, LockedNoteCipher lockedNotes, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
        return Results.BadRequest(new { error = "Username and password are required." });

    if (throttle.IsLockedOut(body.Username))
        return Results.Json(
            new { error = "Too many failed attempts. Try again later." },
            statusCode: StatusCodes.Status429TooManyRequests);

    var user = await db.Users.FirstOrDefaultAsync(u => u.Username == body.Username.Trim(), ct);

    // Verify against a throwaway hash when the account doesn't exist, so a miss
    // costs the same BCrypt work as a wrong password. Skipping it would make
    // "no such user" measurably faster than "wrong password" and turn this
    // endpoint into a username oracle.
    bool ok;
    if (user is null)
    {
        BCrypt.Net.BCrypt.Verify(body.Password, DummyPasswordHash);
        ok = false;
    }
    else
    {
        ok = BCrypt.Net.BCrypt.Verify(body.Password, user.PasswordHash);
    }

    if (!ok)
    {
        throttle.RecordFailure(body.Username);
        return Results.Json(new { error = "Invalid credentials." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    throttle.Reset(body.Username);
    // Only after the password checks out, so "disabled" is never a free answer
    // to "does this account exist".
    if (user!.DisabledUtc is not null) return AccountDisabled();
    var remember = body.Remember == true;
    // The one moment the password is in hand: keep the copy of the locked-note
    // keys sealed under it current, so a plain backup can be restored with it.
    lockedNotes.EnsureSealed(user.Id.ToString(), body.Password, user.PasswordHash);

    // Two-step sign-in: the password was right, now the authenticator. A browser
    // the person told to remember them skips it until that runs out.
    if (NeedsSecondStep(user, await totp.HasAnyAsync(user.Id, ct)) && !await SignInNotices.IsTrustedAsync(http, db, user.Id, ct))
        return Results.Ok(new { twoFactorRequired = true, ticket = pending.Issue(user.Id, remember), canEmail = stepUp.CanEmail(user) });

    await Sessions.SignInAsync(http, db, user, remember, "Password", ct);
    await SignInNotices.RecordAsync(http, db, email, user, "Password", ct);
    return Results.Ok(new { user.Id, user.Username, user.Name, user.Email, user.Role, user.TimeZone, user.Theme, serverTimeZone = ServerTimeZoneId() });
}).RequireRateLimiting(AuthRateLimit);

// Step two: the code for a sign-in whose password was right. The ticket from
// /login stands in for the password, so it's never sent twice.
auth.MapPost("/login/2fa", async (
    LoginCodeRequest body, HttpContext http, AppDbContext db, LoginThrottle throttle, EmailSender email,
    PendingSignInStore pending, StepUpService stepUp, CancellationToken ct) =>
{
    if (pending.Find(body.Ticket) is not { } p)
        return Results.Json(new { error = "That sign-in timed out. Enter your password again.", code = "ticket_expired" }, statusCode: 401);
    var user = await db.Users.FindAsync([p.UserId], ct);
    if (user is null || user.DisabledUtc is not null) { pending.Spend(body.Ticket!); return AccountDisabled(); }
    if (throttle.IsLockedOut(user.Username))
        return Results.Json(new { error = "Too many failed attempts. Try again later." }, statusCode: StatusCodes.Status429TooManyRequests);

    if (!await stepUp.VerifyAsync(db, user, body.Code, ct))
    {
        throttle.RecordFailure(user.Username);
        pending.Fail(body.Ticket!);
        return Results.Json(new { error = "That code didn’t match. Try the newest one.", field = "code" }, statusCode: 401);
    }
    pending.Spend(body.Ticket!);
    throttle.Reset(user.Username);
    await db.SaveChangesAsync(ct);

    await Sessions.SignInAsync(http, db, user, p.Remember, "Password + code", ct);
    var device = await SignInNotices.RecordAsync(http, db, email, user, "Password + code", ct);
    if (p.Remember) await SignInNotices.TrustAsync(http, db, user.Id, device, Sessions.RememberFor, ct);
    return Results.Ok(new { user.Id, user.Username, user.Name, user.Email, user.Role, user.TimeZone, user.Theme, serverTimeZone = ServerTimeZoneId() });
}).RequireRateLimiting(AuthRateLimit);

// No authenticator to hand: email the code instead (where mail works).
auth.MapPost("/login/2fa/email", async (
    LoginCodeRequest body, HttpContext http, AppDbContext db, PendingSignInStore pending, StepUpService stepUp, CancellationToken ct) =>
{
    if (pending.Find(body.Ticket) is not { } p)
        return Results.Json(new { error = "That sign-in timed out. Enter your password again.", code = "ticket_expired" }, statusCode: 401);
    var user = await db.Users.FindAsync([p.UserId], ct);
    if (user is null) return Results.NotFound();
    return await stepUp.EmailCodeAsync(db, user, RequestDetails(user, http), ct) is { } sentTo
        ? Results.Ok(new { sentTo })
        : Results.BadRequest(new { error = "A code can't be emailed to this account." });
}).RequireRateLimiting(AuthRateLimit);

// ── Sign in with a passkey ──────────────────────────────────────────────────────
// The biometric devices registered under Settings → Security also sign in, from
// the address they were registered on. Two steps: options for the named account
// (always answered, so it never reveals whether the account exists or has a
// passkey), then the signed assertion. Failures count against the same lockout
// as wrong passwords.
auth.MapPost("/passkey/options", async (
    PasskeyOptionsRequest body, HttpRequest request, IConfiguration config, AppDbContext db,
    BiometricAuthService bio, LoginThrottle throttle, CancellationToken ct) =>
{
    var username = body.Username?.Trim() ?? string.Empty;
    if (username.Length == 0) return Results.BadRequest(new { error = "Enter your username first." });
    if (throttle.IsLockedOut(username))
        return Results.Json(new { error = "Too many failed attempts. Try again later." },
            statusCode: StatusCodes.Status429TooManyRequests);
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });
    var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
    return Results.Text((await bio.LoginChallengeAsync(user, party, ct)).ToJson(), "application/json");
}).RequireRateLimiting(AuthRateLimit);

auth.MapPost("/passkey/verify", async (
    PasskeyVerifyRequest body, HttpContext http, IConfiguration config, AppDbContext db,
    BiometricAuthService bio, LoginThrottle throttle, EmailSender email, CancellationToken ct) =>
{
    var username = body.Username?.Trim() ?? string.Empty;
    if (username.Length == 0 || body.Response is null)
        return Results.BadRequest(new { error = "Missing passkey response." });
    if (throttle.IsLockedOut(username))
        return Results.Json(new { error = "Too many failed attempts. Try again later." },
            statusCode: StatusCodes.Status429TooManyRequests);
    var (party, problem) = WebAuthnRelyingParty.Resolve(http.Request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });

    var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
    if (user is null || !await bio.LoginVerifyAsync(user.Id, body.Response, party, ct))
    {
        throttle.RecordFailure(username);
        return Results.Json(new { error = "That passkey didn't work. Try again, or use your password." },
            statusCode: StatusCodes.Status401Unauthorized);
    }

    throttle.Reset(username);
    if (user.DisabledUtc is not null) return AccountDisabled();
    // A passkey is already two factors (the device, and the face or finger that unlocks it).
    await Sessions.SignInAsync(http, db, user, body.Remember == true, "Passkey", ct);
    await SignInNotices.RecordAsync(http, db, email, user, "Passkey", ct);
    return Results.Ok(new { user.Id, user.Username, user.Name, user.Email, user.Role, user.TimeZone, user.Theme, serverTimeZone = ServerTimeZoneId() });
}).RequireRateLimiting(AuthRateLimit);

auth.MapPost("/logout", async (HttpContext http, AppDbContext db, UnlockTokenStore unlockTokens) =>
{
    // An open vault closes with the session.
    if (http.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } uid) unlockTokens.RevokeUser(uid);
    UnlockCookie.Clear(http);
    if (Sessions.CurrentSid(http.User) is { } sid)
    {
        var hash = Sessions.Hash(sid);
        await db.UserSessions.Where(s => s.SessionHash == hash).ExecuteDeleteAsync();
    }
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
});

// ── SSO (OIDC) ────────────────────────────────────────────────────────────────
// Anonymous. `providers` tells the login screen whether an SSO button belongs
// there; `login/sso` kicks off the OIDC challenge (→ IdP → /signin-oidc callback →
// cookie session via OnTokenValidated → back to the app).
auth.MapGet("/providers", async (InstanceConfigStore config, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    var ready = SsoProviders.Read(config).Where(p => p.Ready).ToList();
    return Results.Ok(new
    {
        sso = ready.Count > 0,
        // Buttons (one per provider) or a row of icons — the admin's choice.
        display = SsoProviders.Display(config),
        providers = ready.Select(p => new
        {
            p.Id, name = p.DisplayName, p.Kind, p.Icon, p.IconData,
            hoverText = string.IsNullOrWhiteSpace(p.HoverText) ? $"Continue with {p.DisplayName}" : p.HoverText,
        }),
    });
});

// Kick off sign-in with one provider. Bare /login/sso (older links, bookmarks)
// uses the first ready one.
auth.MapGet("/login/sso/{id?}", async (string? id, HttpContext http, InstanceConfigStore config, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    var provider = SsoProviders.Read(config).Where(p => p.Ready).FirstOrDefault(p => id is null || p.Id == id);
    if (provider is null) return Results.NotFound(new { error = "SSO is not configured." });
    return Results.Challenge(new AuthenticationProperties { RedirectUri = $"{http.BasePath()}/" }, [SsoProviders.Scheme(provider.Id)]);
});


// ── Password reset + invitation redemption (anonymous) ────────────────────────
// Rate-limited with the other credential routes. Three rules hold throughout:
//   • the response never reveals whether an account exists (no enumeration),
//   • only the SHA-256 of a token is stored, so a database read cannot mint one,
//   • redemption is single-use and marks the row before the password changes.
auth.MapPost("/forgot-password", async (
    ForgotPasswordRequest body, AppDbContext db, EmailSender email,
    ILogger<Program> logger, CancellationToken ct) =>
{
    var identifier = body.UsernameOrEmail?.Trim() ?? string.Empty;

    // Always the same answer, whatever happens next. "No such account" here is a
    // free membership oracle for anyone with a list of addresses.
    var vague = Results.Ok(new
    {
        message = "If that account exists and has an email address, a reset link is on its way.",
    });
    if (identifier.Length == 0 || !email.IsConfigured) return vague;

    var user = await db.Users.FirstOrDefaultAsync(
        u => u.Username == identifier || u.Email == identifier, ct);
    if (user is null || string.IsNullOrWhiteSpace(user.Email) || user.DisabledUtc is not null) return vague;

    if (email.TrustedOrigin is not { } origin)
    {
        logger.LogWarning("A password reset was asked for, but no email was sent: an administrator needs to open Papyra once, or set the public URL under email settings.");
        return vague;
    }

    var (token, hash) = NewAuthToken();
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = hash,
        Kind = "reset",
        UserId = user.Id,
        Email = user.Email,
        Username = user.Username,
        // Short window: a reset link sitting in an inbox is a standing key to
        // the account.
        ExpiresUtc = DateTime.UtcNow.AddHours(1),
    });
    await db.SaveChangesAsync(ct);

    var link = $"{origin}/reset-password?token={token}";
    email.NotifyInBackground(
        user, NotificationCatalog.PasswordReset,
        "Reset your Papyra password",
        $"Someone asked to reset the password for \"{user.Username}\".\n\n"
        + $"Set a new one here:\n{link}\n\n"
        + "This link expires in 1 hour and can be used once. "
        + "If this wasn't you, ignore this email — nothing has changed.");

    return vague;
})
    .RequireRateLimiting(AuthRateLimit)
    .WithSummary("Request a password reset link");

// Shared by both flows: report what a token is for without consuming it, so the
// SPA can render the right form (or a clean "link expired" page).
auth.MapGet("/token/{token}", async (string token, AppDbContext db, CancellationToken ct) =>
{
    var row = await FindLiveToken(db, token, ct);
    return row is null
        ? Results.NotFound(new { error = "This link is invalid or has expired." })
        : Results.Ok(new { kind = row.Kind, username = row.Username, email = row.Email });
})
    .RequireRateLimiting(AuthRateLimit);

auth.MapPost("/reset-password", async (
    ResetPasswordRequest body, AppDbContext db, EmailSender email, GitSyncService git, CancellationToken ct) =>
{
    if (PasswordPolicy.Validate(body.Password) is { } weak)
        return Results.BadRequest(new { error = weak });

    var row = await FindLiveToken(db, body.Token ?? string.Empty, ct);
    if (row is null || row.Kind != "reset" || row.UserId is null)
        return Results.BadRequest(new { error = "This link is invalid or has expired." });

    var user = await db.Users.FindAsync([row.UserId.Value], ct);
    if (user is null) return Results.BadRequest(new { error = "This link is invalid or has expired." });
    if (user.DisabledUtc is not null) return AccountDisabled();

    user.PasswordHash = SecretHasher.HashPassword(body.Password!);
    user.PasswordChangedUtc = DateTime.UtcNow;
    user.MustChangePassword = false; // they chose this one themselves
    row.UsedUtc = DateTime.UtcNow;   // burn it in the same transaction as the change
    await RewrapGitBackupKeyAsync(db, git, user.Id.ToString(), body.Password!, ct);
    await db.SaveChangesAsync(ct);
    await Sessions.RevokeAllAsync(db, user.Id, ct: ct);

    // Security mail, sent regardless of notification preferences: being told your
    // password changed is how you find out it wasn't you who changed it.
    email.NotifyInBackground(
        user, NotificationCatalog.PasswordChanged,
        "Your Papyra password was changed",
        $"The password for \"{user.Username}\" was just reset.\n\n"
        + "If that wasn't you, contact your Papyra administrator immediately.",
        [new("When", SignInNotices.When(user, DateTime.UtcNow))]);

    return Results.NoContent();
})
    .RequireRateLimiting(AuthRateLimit)
    .WithSummary("Set a new password from a reset link");

auth.MapPost("/accept-invite", async (
    ResetPasswordRequest body, AppDbContext db, VaultObserver observer, CancellationToken ct) =>
{
    if (PasswordPolicy.Validate(body.Password) is { } weak)
        return Results.BadRequest(new { error = weak });

    var row = await FindLiveToken(db, body.Token ?? string.Empty, ct);
    if (row is null || row.Kind != "invite")
        return Results.BadRequest(new { error = "This invitation is invalid or has expired." });

    // The username was reserved when the invite was sent, not taken — someone
    // else may have claimed it in the meantime.
    if (await db.Users.AnyAsync(u => u.Username == row.Username, ct))
        return Results.Conflict(new { error = "That username has been taken since the invitation was sent." });

    var user = new User
    {
        Username = row.Username,
        Name = row.Username,
        Email = row.Email,
        PasswordHash = SecretHasher.HashPassword(body.Password!),
        PasswordChangedUtc = DateTime.UtcNow,
        Role = row.Role == "Admin" ? "Admin" : "User",
    };
    db.Users.Add(user);
    row.UsedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);

    observer.WatchUser(user.Id.ToString()); // create + watch the new tenant's vault
    return Results.Ok(new { user.Username });
})
    .RequireRateLimiting(AuthRateLimit)
    .WithSummary("Redeem an invitation and create the account");

// Current-session probe the SPA auth guard polls: 428 before any user exists
// (route to /setup), 401 when unauthenticated (route to /login), else the user.
auth.MapGet("/me", async (HttpContext http, AppDbContext db, StepUpService stepUp, TotpService totp, CancellationToken ct) =>
{
    if (!await db.Users.AnyAsync(ct))
        return Results.Json(new { error = "Setup required.", code = "setup_required" },
            statusCode: StatusCodes.Status428PreconditionRequired);

    if (http.User.Identity?.IsAuthenticated != true)
        return Results.Json(new { error = "Not authenticated." },
            statusCode: StatusCodes.Status401Unauthorized);

    var id = int.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var user = await db.Users.FindAsync([id], ct);
    if (user is null)
        return Results.Json(new { error = "Not authenticated." },
            statusCode: StatusCodes.Status401Unauthorized);

    await RememberAdminOriginAsync(http, user.Role, ct);

    var hasTotp = await totp.HasAnyAsync(user.Id, ct);
    return Results.Ok(new
    {
        user.Id, user.Username, user.Name, user.Email, user.Role,
        // The SPA routes to the change-password screen on this rather than on a
        // 403, so a freshly provisioned user lands there instead of watching
        // every request on the page fail.
        user.MustChangePassword,
        // Set while the account waits out its deletion week — the app shows the
        // "keep my account" screen instead of the desk.
        deletionScheduledUtc = user.DeletionScheduledUtc is { } due ? DateTime.SpecifyKind(due, DateTimeKind.Utc) : (DateTime?)null,
        // Times are shown in the person's chosen zone, else the server's (the
        // container's TZ) — the client falls back from one to the other.
        user.TimeZone,
        serverTimeZone = ServerTimeZoneId(),
        // The theme follows the person, not the browser: every sign-in opens in it.
        user.Theme,
        totpEnabled = hasTotp,
        // Signed in without one: the app shows the set-up screen (see the gate above).
        mustSetUpTotp = !hasTotp,
        // SSO accounts have no Papyra password to confirm things with.
        hasPassword = !string.IsNullOrEmpty(user.PasswordHash),
        // Whether "email me a code instead" can be offered.
        canEmailCode = stepUp.CanEmail(user),
        twoFactorLogin = NeedsSecondStep(user, hasTotp),
    });
});

// ── Vault: PIN (required) + biometrics (optional) ─────────────────────────────
// Secure notes open with a short-lived unlock token (UnlockTokenStore). There are
// two ways to earn one: the vault PIN, which every vault must have, and a
// registered platform authenticator, which is an extra convenience on devices
// that support it. Neither route accepts an API key: a key is for scripts, and a
// script that can unlock the vault is a stolen key away from reading it.
var vault = auth.MapGroup("/vault").RequireAuthorization().WithTags("Vault")
    .AddEndpointFilter(async (ctx, next) =>
        IsApiKey(ctx.HttpContext.User)
            ? Results.Json(new { error = "The vault cannot be opened with an API key.", code = "session_required" },
                statusCode: StatusCodes.Status403Forbidden)
            : await next(ctx));

vault.MapGet("/", async (
    ClaimsPrincipal principal, HttpRequest request, AppDbContext db, IConfiguration config, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([uid], ct);
    if (user is null) return Results.NotFound();
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    var credentials = await db.WebAuthnCredentials.Where(c => c.UserId == uid).ToListAsync(ct);
    var now = DateTime.UtcNow;
    return Results.Ok(new
    {
        pinSet = !string.IsNullOrEmpty(user.VaultPinHash),
        pinDisabled = VaultPin.IsHardLocked(user.VaultPinFailures),
        // SQLite hands DateTime back unmarked; say it is UTC, or the browser reads
        // the lockout as local time and shows it as already over.
        lockedUntilUtc = user.VaultPinLockedUntilUtc > now
            ? DateTime.SpecifyKind(user.VaultPinLockedUntilUtc.Value, DateTimeKind.Utc)
            : (DateTime?)null,
        attemptsLeft = VaultPin.AttemptsLeft(user.VaultPinFailures),
        pinLength = new { min = VaultPin.MinLength, max = VaultPin.MaxLength },
        hasPassword = !string.IsNullOrEmpty(user.PasswordHash),
        biometric = new
        {
            available = party is not null,
            problem,
            rpId = party?.RpId,
            // Credentials this address can use (a passkey belongs to one host).
            usableHere = party is null ? 0 : credentials.Count(c => c.RpId.Length == 0 || c.RpId == party.RpId),
            registered = credentials.Count,
        },
    });
});

// Set or change the PIN. Needs proof it is the owner, not just someone holding the
// session: the current PIN, the account password (the "forgot PIN" route), or a
// live unlock (e.g. a biometric one). The single exception is an account with no
// local password (SSO) setting its first PIN while it has nothing locked yet.
vault.MapPost("/pin", async (
    VaultPinSetRequest body, ClaimsPrincipal principal, HttpContext http, HttpRequest request, AppDbContext db,
    VaultState state, VaultPinService pins, UnlockTokenStore unlockTokens, LoginThrottle throttle,
    CancellationToken ct) =>
{
    if (VaultPin.Validate(body.Pin) is { } invalid) return Results.BadRequest(new { error = invalid, code = "pin_invalid" });

    var uid = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([uid], ct);
    if (user is null) return Results.NotFound();
    var pinSet = !string.IsNullOrEmpty(user.VaultPinHash);

    var authorised = unlockTokens.IsValid(request.Headers["X-Unlock-Token"].ToString(), uid.ToString());
    if (!authorised && !string.IsNullOrEmpty(body.Password))
    {
        if (string.IsNullOrEmpty(user.PasswordHash))
            return Results.BadRequest(new { error = "This account signs in with SSO and has no password.", code = "no_password" });
        if (throttle.IsLockedOut(user.Username))
            return Results.Json(new { error = "Too many wrong passwords. Try again later.", code = "password_locked" },
                statusCode: StatusCodes.Status429TooManyRequests);
        if (!BCrypt.Net.BCrypt.Verify(body.Password, user.PasswordHash))
        {
            throttle.RecordFailure(user.Username);
            return Results.Json(new { error = "Password is incorrect.", code = "password_wrong" },
                statusCode: StatusCodes.Status401Unauthorized);
        }
        throttle.Reset(user.Username);
        authorised = true;
    }
    if (!authorised && pinSet && body.CurrentPin is not null)
    {
        var verdict = await pins.CheckAsync(uid, body.CurrentPin, ct);
        if (verdict.Result != PinCheck.Ok) return PinFailure(verdict);
        authorised = true;
    }
    if (!authorised && !pinSet && string.IsNullOrEmpty(user.PasswordHash)
        && !state.SnapshotAll(uid.ToString()).Any(n => n.Secure))
        authorised = true;

    if (!authorised)
        return Results.Json(new
        {
            error = pinSet ? "Enter your current PIN or your account password." : "Confirm with your account password.",
            code = "proof_required",
        }, statusCode: StatusCodes.Status401Unauthorized);

    await pins.SetAsync(user, body.Pin!, ct);
    // Setting the PIN proves possession, so hand back an unlock for this session.
    var issued = unlockTokens.Issue(uid.ToString());
    UnlockCookie.Set(http, issued);
    return Results.Ok(new { unlockToken = issued });
}).RequireRateLimiting(AuthRateLimit);

vault.MapPost("/unlock", async (
    VaultUnlockRequest body, ClaimsPrincipal principal, HttpContext http, VaultPinService pins,
    UnlockTokenStore unlockTokens, CancellationToken ct) =>
{
    var uid = Uid(principal);
    var verdict = await pins.CheckAsync(int.Parse(uid), body.Pin, ct);
    if (verdict.Result != PinCheck.Ok) return PinFailure(verdict);
    var issued = unlockTokens.Issue(uid);
    // Locked notes' pictures load through <img>, which can't send the header.
    UnlockCookie.Set(http, issued);
    return Results.Ok(new { unlockToken = issued });
}).RequireRateLimiting(AuthRateLimit);

// Close the vault on this session now (the lock button), rather than waiting for
// the unlock to expire.
// Sliding expiry: the client calls this while someone is actively reading or
// editing locked notes, so the vault doesn't shut mid-read. An idle vault still
// closes five minutes after the last touch. Needs the live token itself — a
// session alone can never re-open or extend anything.
vault.MapPost("/keepalive", (ClaimsPrincipal principal, HttpContext http, UnlockTokenStore unlockTokens) =>
{
    var token = http.Request.Headers["X-Unlock-Token"].ToString();
    if (!unlockTokens.Touch(token, Uid(principal)))
        return Results.Json(new { error = "Unlock the vault first.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);
    // Re-assert the media cookie too, so an unlock made before it existed (or a
    // cleared cookie) still lets the open note's pictures load.
    UnlockCookie.Set(http, token);
    return Results.NoContent();
});

vault.MapPost("/lock", (ClaimsPrincipal principal, HttpContext http, UnlockTokenStore unlockTokens) =>
{
    unlockTokens.RevokeUser(Uid(principal));
    UnlockCookie.Clear(http);
    return Results.NoContent();
});

// ── WebAuthn (optional biometric unlock) ─────────────────────────────────────
// Enrolling or removing an authenticator needs the vault PIN to exist and a live
// unlock: otherwise anyone holding a session could enrol their own fingerprint
// and walk straight past the PIN. Verification is delegated to Fido2NetLib;
// challenges are single-use, expiring, and bound to the address they were issued on.
var webauthn = auth.MapGroup("/webauthn").RequireAuthorization().WithTags("Vault")
    .AddEndpointFilter(async (ctx, next) =>
        IsApiKey(ctx.HttpContext.User)
            ? Results.Json(new { error = "The vault cannot be opened with an API key.", code = "session_required" },
                statusCode: StatusCodes.Status403Forbidden)
            : await next(ctx));

webauthn.MapGet("/credentials", async (ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    return Results.Ok(await db.WebAuthnCredentials
        .Where(c => c.UserId == uid)
        .Select(c => new { c.Id, c.Name, c.CreatedUtc, c.LastUsedUtc, c.RpId })
        .ToListAsync(ct));
});

webauthn.MapPost("/register/challenge", async (
    ClaimsPrincipal principal, HttpRequest request, AppDbContext db, IConfiguration config,
    BiometricAuthService bio, UnlockTokenStore unlockTokens, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    if (VaultGuard(user, request, unlockTokens) is { } refused) return refused;
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });
    return Results.Text((await bio.RegisterChallengeAsync(user, party, ct)).ToJson(), "application/json");
});

webauthn.MapPost("/register/verify", async (
    WebAuthnRegisterRequest body, ClaimsPrincipal principal, HttpRequest request, AppDbContext db,
    IConfiguration config, BiometricAuthService bio, UnlockTokenStore unlockTokens, EmailSender email,
    HttpContext http, CancellationToken ct) =>
{
    if (body.Response is null) return Results.BadRequest(new { error = "Missing attestation response." });
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    if (VaultGuard(user, request, unlockTokens) is { } refused) return refused;
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });
    try
    {
        var error = await bio.RegisterVerifyAsync(user, body.Response, body.Name, party, ct);
        if (error is not null) return Results.BadRequest(new { error });
        email.NotifyInBackground(user, NotificationCatalog.PasskeyAdded,
            "A passkey was added to your Papyra account",
            "A device was registered to sign in to your account and open your vault with biometrics.\n\n"
            + "If that wasn't you, remove it under Settings → Security and change your password.",
            [new("Device name", string.IsNullOrWhiteSpace(body.Name) ? "(unnamed)" : body.Name.Trim()),
             new("Works at", party.RpId), .. RequestDetails(user, http)]);
        return Results.Ok(new { registered = true });
    }
    catch (Fido2NetLib.Fido2VerificationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

webauthn.MapPost("/challenge", async (
    ClaimsPrincipal principal, HttpRequest request, IConfiguration config, BiometricAuthService bio,
    CancellationToken ct) =>
{
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });
    var options = await bio.AssertChallengeAsync(int.Parse(Uid(principal)), party, ct);
    return options is null
        ? Results.BadRequest(new { error = "No authenticator registered for this address.", code = "no_credential" })
        : Results.Text(options.ToJson(), "application/json");
}).RequireRateLimiting(AuthRateLimit);

webauthn.MapPost("/verify", async (
    WebAuthnAssertRequest body, ClaimsPrincipal principal, HttpContext http, HttpRequest request, IConfiguration config,
    BiometricAuthService bio, CancellationToken ct) =>
{
    if (body.Response is null) return Results.BadRequest(new { error = "Missing assertion response." });
    var (party, problem) = WebAuthnRelyingParty.Resolve(request, config);
    if (party is null) return Results.BadRequest(new { error = problem!.Message, code = problem.Code });
    var token = await bio.AssertVerifyAsync(int.Parse(Uid(principal)), body.Response, party, ct);
    // A failed assertion never explains why — don't help an attacker probe.
    if (token is null)
        return Results.Json(new { error = "Verification failed." }, statusCode: StatusCodes.Status401Unauthorized);
    UnlockCookie.Set(http, token);
    return Results.Ok(new { unlockToken = token });
}).RequireRateLimiting(AuthRateLimit);

webauthn.MapDelete("/credentials/{id:int}", async (
    int id, ClaimsPrincipal principal, HttpRequest request, AppDbContext db, UnlockTokenStore unlockTokens,
    EmailSender email, HttpContext http, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([uid], ct);
    if (user is null) return Results.NotFound();
    if (VaultGuard(user, request, unlockTokens) is { } refused) return refused;
    var credential = await db.WebAuthnCredentials.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (credential is null) return Results.NotFound();
    db.WebAuthnCredentials.Remove(credential);
    await db.SaveChangesAsync(ct);
    email.NotifyInBackground(user, NotificationCatalog.PasskeyRemoved,
        "A passkey was removed from your Papyra account",
        "A registered device can no longer sign in to your account or open your vault.",
        [new("Device name", credential.Name), .. RequestDetails(user, http)]);
    return Results.NoContent();
});

// Rename a passkey. Harmless — it can't add or remove a way in — so no vault unlock.
webauthn.MapPut("/credentials/{id:int}", async (int id, RenameRequest body, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    var credential = await db.WebAuthnCredentials.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (credential is null) return Results.NotFound();
    if (RenameProblem(body.Name) is { } bad) return Results.BadRequest(new { error = bad, field = "name" });
    if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "Give it a name.", field = "name" });
    credential.Name = body.Name.Trim();
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { credential.Id, credential.Name });
});

// ── Profile (self-service) ──────────────────────────────────────────────────────
// The signed-in user edits their own display name + email, changes their password,
// and uploads an avatar. Avatar lives under the user's hidden .papyra dir (UI
// state, not the notes vault).
auth.MapPut("/profile", async (
    ProfileRequest body, HttpContext http, ClaimsPrincipal principal, AppDbContext db, EmailSender mail,
    LoginThrottle throttle, TotpService totp, RenamePropagationService renames, CancellationToken ct) =>
{
    var id = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();

    // Username: optional in the payload (older clients never send it). Renaming
    // is safe because everything a user owns is keyed by their numeric id — the
    // vault dir, shares, keys, the avatar — and the avatar-by-username lookup
    // reads the live row. Text follows too: `@oldname` mentions in every note
    // and comment are rewritten in the background (RenamePropagationService).
    var renamed = false;
    string? oldUsername = null;
    var previousEmail = user.Email;
    if (body.Username is not null)
    {
        var wanted = body.Username.Trim();
        if (ProfileRules.UsernameProblem(wanted) is { } bad)
            return Results.BadRequest(new { error = bad, field = "username" });
        if (!string.Equals(wanted, user.Username, StringComparison.Ordinal))
        {
            // Case-insensitive: "Bea" and "bea" as two accounts would make every
            // @mention and every sign-in ambiguous.
            var lower = wanted.ToLower();
            if (await db.Users.AnyAsync(u => u.Id != id && u.Username.ToLower() == lower, ct))
                return Results.Conflict(new { error = "That username is taken.", field = "username" });
            oldUsername = user.Username;
            user.Username = wanted;
            renamed = true;
        }
    }

    if (body.Name is not null)
    {
        var name = body.Name.Trim();
        if (name.Length > ProfileRules.MaxNameLength)
            return Results.BadRequest(new { error = $"Keep the name under {ProfileRules.MaxNameLength} characters.", field = "name" });
        // Blank means "no display name": fall back to the username, as setup does.
        user.Name = name.Length == 0 ? user.Username : name;
    }

    if (body.Email is not null)
    {
        var email = body.Email.Trim();
        if (email.Length > 0)
        {
            if (!ProfileRules.IsEmail(email))
                return Results.BadRequest(new { error = "That doesn’t look like an email address.", field = "email" });
            // Password reset finds an account by email; two accounts sharing one
            // would hand the reset link for one to the owner of the other.
            var lower = email.ToLower();
            if (await db.Users.AnyAsync(u => u.Id != id && u.Email.ToLower() == lower, ct))
                return Results.Conflict(new { error = "Another account already uses that email.", field = "email" });
        }

        // Moving the account to another address is how a stolen session becomes
        // a stolen account: every reset link would follow it. So the change needs
        // proof: the authenticator app's code, or a code sent to the address it is
        // leaving, or — with neither available — the account password.
        if (!string.Equals(email, user.Email, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(user.Email))
        {
            var key = $"email-change:{user.Id}";
            if (throttle.IsLockedOut(key))
                return Results.Json(new { error = "Too many attempts. Try again later.", field = "emailCode" }, statusCode: 429);
            if (!string.IsNullOrWhiteSpace(body.TotpCode))
            {
                if (!await totp.VerifyAsync(user, body.TotpCode, ct))
                {
                    throttle.RecordFailure(key);
                    return Results.BadRequest(new { error = "That authenticator code didn’t match. Try the newest one.", field = "totpCode" });
                }
            }
            else if (await totp.HasAnyAsync(user.Id, ct) && string.IsNullOrWhiteSpace(body.EmailCode))
            {
                return Results.Json(new { error = "Enter the code from your authenticator app.", field = "totpCode", code = "totp_required" },
                    statusCode: StatusCodes.Status428PreconditionRequired);
            }
            else if (mail.IsConfigured)
            {
                var code = body.EmailCode?.Trim() ?? string.Empty;
                if (code.Length == 0)
                    return Results.Json(new { error = "Enter the code we emailed to your current address.", field = "emailCode", code = "email_code_required" },
                        statusCode: StatusCodes.Status428PreconditionRequired);
                var hash = EmailChangeCodeHash(user.Id, email, code);
                var token = await db.AuthTokens.FirstOrDefaultAsync(t => t.UserId == user.Id && t.Kind == "email-change" && t.TokenHash == hash, ct);
                if (token is null || token.UsedUtc is not null || token.ExpiresUtc < DateTime.UtcNow)
                {
                    throttle.RecordFailure(key);
                    return Results.BadRequest(new { error = "That code is wrong or has expired. Send a new one.", field = "emailCode" });
                }
                token.UsedUtc = DateTime.UtcNow;
            }
            else if (string.IsNullOrEmpty(body.CurrentPassword) || !BCrypt.Net.BCrypt.Verify(body.CurrentPassword, user.PasswordHash))
            {
                if (!string.IsNullOrEmpty(body.CurrentPassword)) throttle.RecordFailure(key);
                return Results.Json(new { error = "Confirm with your account password to change your email.", field = "currentPassword", code = "password_required" },
                    statusCode: StatusCodes.Status428PreconditionRequired);
            }
            throttle.Reset(key);
        }
        user.Email = email;
    }

    if (body.Theme is not null)
    {
        if (!ThemeChoice.IsValid(body.Theme))
            return Results.BadRequest(new { error = ThemeChoice.Problem, field = "theme" });
        user.Theme = body.Theme;
    }

    // Empty = "use the server's zone"; anything else must be a zone this machine
    // knows, or every timestamp the person reads would quietly fall back to UTC.
    if (body.TimeZone is not null)
    {
        var tz = body.TimeZone.Trim();
        if (tz.Length > 0 && !TimeZoneInfo.TryFindSystemTimeZoneById(tz, out _))
            return Results.BadRequest(new { error = "That isn’t a time zone this server recognises.", field = "timeZone" });
        user.TimeZone = tz.Length == 0 ? null : tz;
    }

    await db.SaveChangesAsync(ct);
    // Saved: now `@old` mentions everywhere follow the new name.
    if (oldUsername is not null) renames.UsernameChanged(oldUsername, user.Username);

    // The session cookie carries the username as a claim; re-issue it so the new
    // name is what the rest of this session sees. Only for a cookie session — an
    // API-key request has no cookie to replace.
    if (renamed && principal.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme)
        await Sessions.SignInAsync(http, db, user, remember: false, "Password", ct);

    // To the address being replaced: it's the one an attacker who took the
    // session would want to stop hearing from Papyra.
    if (!string.IsNullOrWhiteSpace(previousEmail)
        && !string.Equals(previousEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        mail.NotifyInBackground(user, previousEmail, NotificationCatalog.EmailChanged,
            "The email on your Papyra account changed",
            $"The email address on \"{user.Username}\" was changed, so Papyra will write to the new one from now on.\n\n"
            + "If that wasn't you, sign in and change your password, then put your address back under Settings → Profile.",
            [new("New address", string.IsNullOrWhiteSpace(user.Email) ? "(none)" : user.Email), .. RequestDetails(user, http)]);

    return Results.Ok(new { user.Id, user.Username, user.Name, user.Email, user.Role, user.TimeZone, user.Theme, serverTimeZone = ServerTimeZoneId() });
}).RequireAuthorization();

// Step one of changing your email: a six-digit code to the address you have now,
// bound to the address you are moving to. PUT /profile spends it.
auth.MapPost("/email/code", async (
    EmailCodeRequest body, ClaimsPrincipal principal, HttpContext http, AppDbContext db, EmailSender mail, TotpService totp, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    var wanted = body.Email?.Trim() ?? string.Empty;
    if (!ProfileRules.IsEmail(wanted))
        return Results.BadRequest(new { error = "That doesn’t look like an email address.", field = "email" });
    if (string.Equals(wanted, user.Email, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "That is already your email.", field = "email" });
    var lower = wanted.ToLower();
    if (await db.Users.AnyAsync(u => u.Id != user.Id && u.Email.ToLower() == lower, ct))
        return Results.Conflict(new { error = "Another account already uses that email.", field = "email" });
    if (string.IsNullOrWhiteSpace(user.Email)) return Results.Ok(new { required = false });
    var canEmail = mail.IsConfigured;
    // An authenticator is the first choice: nothing has to be delivered. Email is
    // the fallback, on request, when this Papyra can send it.
    var hasTotp = await totp.HasAnyAsync(user.Id, ct);
    if (hasTotp && !(body.ViaEmail && canEmail))
        return Results.Ok(new { required = true, method = "totp", canEmail });
    if (!canEmail) return Results.Ok(new { required = false, passwordRequired = true });

    var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    db.AuthTokens.RemoveRange(db.AuthTokens.Where(t => t.UserId == user.Id && t.Kind == "email-change"));
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = EmailChangeCodeHash(user.Id, wanted, code),
        Kind = "email-change",
        UserId = user.Id,
        Email = wanted,
        Username = user.Username,
        ExpiresUtc = DateTime.UtcNow.AddMinutes(10),
    });
    await db.SaveChangesAsync(ct);

    var sent = await mail.SendAsync(user.Email, $"{code} is your code to change your Papyra email",
        $"Someone — hopefully you — asked to move the Papyra account @{user.Username} to a new email address.\n\n"
        + $"Your code is {code}. It works once, for 10 minutes.\n\n"
        + "If this wasn't you, don't share the code: change your password now. Your email stays as it is.",
        [new EmailDetail("Code", code), new EmailDetail("New address", wanted), .. RequestDetails(user, http)], ct);
    return sent.Sent
        ? Results.Ok(new { required = true, method = "email", sentTo = MaskEmail(user.Email), totp = hasTotp })
        : Results.BadRequest(new { error = "The code couldn't be emailed. Try again shortly." });
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

// ── Authenticator apps (TOTP) ─────────────────────────────────────────────────
// The first way to confirm a sensitive action; an emailed code is the second.
// An account can have several (a phone and a password manager); any one of them
// answers. Adding one asks for the password — and, once there is one already, a
// code — and it's only for a signed-in person, never an API key.
auth.MapGet("/totp", async (ClaimsPrincipal principal, TotpService totp, CancellationToken ct) =>
{
    var list = await totp.ListAsync(int.Parse(Uid(principal)), ct);
    return Results.Ok(new
    {
        enabled = list.Count > 0,
        authenticators = list.Select(a => new { a.Id, a.Name, createdUtc = AsUtc(a.CreatedUtc), lastUsedUtc = AsUtc(a.LastUsedUtc) }),
    });
}).RequireAuthorization();

// A fresh secret to scan. Nothing is stored until POST /totp proves it with a code.
auth.MapPost("/totp/begin", async (ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    var secret = Totp.NewSecret();
    return Results.Ok(new { secret, uri = Totp.ProvisioningUri(secret, user.Username) });
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

auth.MapPost("/totp", async (
    TotpEnableRequest body, ClaimsPrincipal principal, HttpContext http, AppDbContext db, TotpService totp,
    StepUpService stepUp, EmailSender mail, LoginThrottle throttle, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    var key = $"totp:{user.Id}";
    if (throttle.IsLockedOut(key)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);
    // The first authenticator is the sign-in gate itself (a new account, or one an
    // admin reset): the person just signed in to reach it, so asking for the
    // password again proves nothing. Adding another app later is a second key to
    // the account — that asks for the password (an SSO account has none; its
    // identity provider vouched for it) and a code from an app you already have.
    var existing = await totp.HasAnyAsync(user.Id, ct);
    if (existing && !string.IsNullOrEmpty(user.PasswordHash)
        && (string.IsNullOrEmpty(body.Password) || !BCrypt.Net.BCrypt.Verify(body.Password, user.PasswordHash)))
    {
        throttle.RecordFailure(key);
        return Results.Json(new { error = "That password isn't right.", field = "password" }, statusCode: 401);
    }
    if (existing && !await stepUp.VerifyAsync(db, user, body.ConfirmCode, ct))
    {
        throttle.RecordFailure(key);
        return Results.BadRequest(new { error = "Enter a code from an authenticator you already have.", field = "confirmCode" });
    }
    var secret = body.Secret?.Trim() ?? string.Empty;
    if (Totp.Match(secret, body.Code, DateTimeOffset.UtcNow) is not { } step)
    {
        throttle.RecordFailure(key);
        return Results.BadRequest(new { error = "That code didn’t match. Check the time on your phone and try the newest code.", field = "totpCode" });
    }
    totp.Add(user.Id, body.Name ?? string.Empty, secret, step);
    await db.SaveChangesAsync(ct);
    throttle.Reset(key);
    mail.NotifyInBackground(user, NotificationCatalog.TotpChanged,
        "An authenticator was added to your Papyra account",
        $"An authenticator app was added to @{user.Username}. Its codes now confirm sensitive changes.\n\n"
        + "If that wasn't you, change your password now.",
        RequestDetails(user, http));
    return Results.Ok(new { enabled = true });
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

// Remove one app (confirmed with a code). The last one stays: every account keeps one.
auth.MapPost("/totp/{id:int}/remove", async (
    int id, StepUpCodeRequest body, ClaimsPrincipal principal, HttpContext http, AppDbContext db, TotpService totp,
    StepUpService stepUp, EmailSender mail, LoginThrottle throttle, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    var list = await totp.ListAsync(user.Id, ct);
    var target = list.FirstOrDefault(a => a.Id == id);
    if (target is null) return Results.NotFound();
    if (list.Count == 1) return Results.BadRequest(new { error = "Add another authenticator before removing this one." });
    var key = $"totp:{user.Id}";
    if (throttle.IsLockedOut(key)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);
    if (!await stepUp.VerifyAsync(db, user, body.Code, ct))
    {
        throttle.RecordFailure(key);
        return Results.BadRequest(new { error = "That code didn’t match. Try the newest one.", field = "code" });
    }
    db.UserAuthenticators.Remove(target);
    await db.SaveChangesAsync(ct);
    throttle.Reset(key);
    mail.NotifyInBackground(user, NotificationCatalog.TotpChanged, "An authenticator was removed from your Papyra account",
        $"\"{target.Name}\" can no longer confirm changes on @{user.Username}.\n\nIf that wasn't you, change your password now.",
        RequestDetails(user, http));
    return Results.NoContent();
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

// Rename an authenticator ("Bitwarden", "Office phone"). Only the label changes.
auth.MapPut("/totp/{id:int}", async (int id, RenameRequest body, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var uid = int.Parse(Uid(principal));
    var row = await db.UserAuthenticators.FirstOrDefaultAsync(a => a.Id == id && a.UserId == uid, ct);
    if (row is null) return Results.NotFound();
    if (RenameProblem(body.Name) is { } bad) return Results.BadRequest(new { error = bad, field = "name" });
    row.Name = string.IsNullOrWhiteSpace(body.Name) ? "Authenticator app" : body.Name.Trim();
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { row.Id, row.Name });
}).RequireAuthorization();

// Two-step sign-in on or off. Always on for administrators. Turning it off
// asks for a code — it's the one switch an intruder would want flipped.
auth.MapPut("/totp/login", async (
    TwoFactorLoginRequest body, ClaimsPrincipal principal, AppDbContext db, StepUpService stepUp,
    LoginThrottle throttle, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    if (!body.Enabled && user.Role == "Admin")
        return Results.BadRequest(new { error = "Administrators always sign in with a code." });
    if (!body.Enabled)
    {
        var key = $"totp:{user.Id}";
        if (throttle.IsLockedOut(key)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);
        if (!await stepUp.VerifyAsync(db, user, body.Code, ct))
        {
            throttle.RecordFailure(key);
            return Results.BadRequest(new { error = "That code didn’t match. Try the newest one.", field = "code" });
        }
    }
    user.TwoFactorLogin = body.Enabled;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { twoFactorLogin = body.Enabled || user.Role == "Admin" });
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

// Email a code for a step that asks for one, for anyone without their authenticator to hand.
auth.MapPost("/step-up/email", async (ClaimsPrincipal principal, HttpContext http, AppDbContext db, StepUpService stepUp, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (user is null) return Results.NotFound();
    return await stepUp.EmailCodeAsync(db, user, RequestDetails(user, http), ct) is { } sentTo
        ? Results.Ok(new { sentTo })
        : Results.BadRequest(new { error = "A code can't be emailed to this account." });
}).RequireAuthorization().RequireRateLimiting(AuthRateLimit);

// ── Signed-in devices ─────────────────────────────────────────────────────────
// Every browser signed in to the account, newest activity first, and a way to
// end any of them (it signs out on its next request).
auth.MapGet("/sessions", async (ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    var current = Sessions.CurrentSid(principal) is { } sid ? Sessions.Hash(sid) : null;
    var now = DateTime.UtcNow;
    var rows = await db.UserSessions.Where(s => s.UserId == uid && s.ExpiresUtc > now)
        .OrderByDescending(s => s.LastSeenUtc).ToListAsync(ct);
    return Results.Ok(rows.Select(s => new
    {
        s.Id, s.Label, s.Method, s.Remember, ip = s.LastIp,
        createdUtc = AsUtc(s.CreatedUtc), lastSeenUtc = AsUtc(s.LastSeenUtc),
        current = s.SessionHash == current,
    }));
}).RequireAuthorization();

auth.MapDelete("/sessions/{id:int}", async (int id, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    await db.UserSessions.Where(s => s.Id == id && s.UserId == uid).ExecuteDeleteAsync(ct);
    return Results.NoContent();
}).RequireAuthorization();

auth.MapPost("/sessions/revoke-others", async (ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(principal));
    await Sessions.RevokeAllAsync(db, uid, Sessions.CurrentSid(principal), ct);
    // A remembered browser shouldn't skip the code after being signed out.
    await db.KnownDevices.Where(d => d.UserId == uid).ExecuteUpdateAsync(u => u.SetProperty(d => d.TrustedUntilUtc, (DateTime?)null), ct);
    return Results.NoContent();
}).RequireAuthorization();

// Rename a device ("Office laptop"). Blank goes back to what the browser reported.
auth.MapPut("/sessions/{id:int}", async (int id, RenameRequest body, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    if (IsApiKey(principal)) return Results.Json(new { error = "Use the app, not an API key." }, statusCode: 403);
    var uid = int.Parse(Uid(principal));
    var row = await db.UserSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == uid, ct);
    if (row is null) return Results.NotFound();
    if (RenameProblem(body.Name) is { } bad) return Results.BadRequest(new { error = bad, field = "name" });
    if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "Give it a name.", field = "name" });
    row.Label = body.Name.Trim();
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { row.Id, row.Label });
}).RequireAuthorization();

// Live "is this username free?" for the profile form. Usernames are unique per
// Papyra, case-insensitively. Answers only what the mention typeahead already
// does, and under the same per-account budget.
auth.MapGet("/username-available", async (string? name, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
{
    var wanted = name?.Trim() ?? string.Empty;
    if (ProfileRules.UsernameProblem(wanted) is { } problem) return Results.Ok(new { available = false, problem });
    var id = int.Parse(Uid(principal));
    var lower = wanted.ToLower();
    var taken = await db.Users.AnyAsync(u => u.Id != id && u.Username.ToLower() == lower, ct);
    return Results.Ok(new { available = !taken, problem = taken ? "That username is taken on this Papyra." : null });
}).RequireAuthorization().RequireRateLimiting(UserSearchRateLimit);

// Remove the profile picture; the initial takes its place everywhere.
auth.MapDelete("/avatar", (ClaimsPrincipal principal, IConfiguration config, IHostEnvironment env) =>
{
    var dir = PapyraPaths.UserDotPapyra(config, env.ContentRootPath, Uid(principal));
    if (Directory.Exists(dir))
        foreach (var old in Directory.EnumerateFiles(dir, "avatar.*")) File.Delete(old);
    return Results.NoContent();
}).RequireAuthorization();

auth.MapPost("/password", async (
    PasswordRequest body, ClaimsPrincipal principal, AppDbContext db, UnlockTokenStore unlockTokens,
    EmailSender email, GitSyncService git, LockedNoteCipher lockedNotes, HttpContext http, CancellationToken ct) =>
{
    if (PasswordPolicy.Validate(body.Next) is { } weak)
        return Results.BadRequest(new { error = weak });

    var id = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();

    // Choosing your own password after an admin set one is the sign-in gate, not a
    // settings change: the person typed the given password a moment ago to get
    // here, so it isn't asked for twice.
    if (!user.MustChangePassword
        && !BCrypt.Net.BCrypt.Verify(body.Current ?? string.Empty, user.PasswordHash))
        return Results.Json(new { error = "Current password is incorrect." }, statusCode: StatusCodes.Status400BadRequest);

    user.PasswordHash = SecretHasher.HashPassword(body.Next);
    user.PasswordChangedUtc = DateTime.UtcNow;
    // Picking your own password is exactly what the flag was waiting for.
    user.MustChangePassword = false;
    await RewrapGitBackupKeyAsync(db, git, user.Id.ToString(), body.Next!, ct);
    await db.SaveChangesAsync(ct);
    lockedNotes.EnsureSealed(user.Id.ToString(), body.Next!, user.PasswordHash);
    unlockTokens.RevokeUser(user.Id.ToString());
    // Everywhere else signs in again with the new password.
    await Sessions.RevokeAllAsync(db, user.Id, Sessions.CurrentSid(http.User), ct);
    email.NotifyInBackground(user, NotificationCatalog.PasswordChanged,
        "Your Papyra password was changed",
        $"The password for \"{user.Username}\" was just changed from inside Papyra.\n\n"
        + "If that wasn't you, reset it from the sign-in page straight away and tell your Papyra administrator.",
        RequestDetails(user, http));
    return Results.NoContent();
}).RequireAuthorization();

// Largest profile picture accepted. The browser sends a 512px square PNG, which
// is tens of kilobytes; this is headroom, not a target.
const long MaxAvatarBytes = 4L * 1024 * 1024;

// Upload a profile picture. The browser crops it to a square and re-encodes it
// as PNG before it gets here (see components/AvatarCropper.tsx), so this is the
// gate rather than the resizer: it takes the bytes only if they really are one
// of three raster formats, and stores them under an extension it chose itself.
//
// The old version trusted `file.FileName` for the extension and had no size cap,
// so an "avatar.svg" was stored and later served as image/svg+xml from the app's
// own origin — an SVG carries script, and navigating to that URL would run it.
auth.MapPost("/avatar", async (
    IFormFile file, ClaimsPrincipal principal, IConfiguration config, IHostEnvironment env, CancellationToken ct) =>
{
    if (file is null || file.Length == 0) return Results.BadRequest(new { error = "No file." });
    if (file.Length > MaxAvatarBytes)
        return Results.BadRequest(new { error = "That picture is too large. 4 MB is the limit." });

    // Read it once, decide from the bytes.
    using var buffer = new MemoryStream();
    await file.CopyToAsync(buffer, ct);
    var bytes = buffer.ToArray();
    if (SniffImage(bytes) is not { } image)
        return Results.BadRequest(new { error = "That file isn't a PNG, JPEG or WebP image." });

    var dir = PapyraPaths.UserDotPapyra(config, env.ContentRootPath, Uid(principal));
    Directory.CreateDirectory(dir);
    // One avatar per user: clear any prior file, then write avatar.<ext> atomically.
    foreach (var old in Directory.EnumerateFiles(dir, "avatar.*")) File.Delete(old);

    var dest = Path.Combine(dir, $"avatar{image.Extension}");
    var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
    await File.WriteAllBytesAsync(tmp, bytes, ct);
    File.Move(tmp, dest, overwrite: true);
    return Results.Ok(new { ok = true });
}).RequireAuthorization().DisableAntiforgery();

auth.MapGet("/avatar", (ClaimsPrincipal principal, HttpResponse response, IConfiguration config, IHostEnvironment env) =>
    AvatarFile(Uid(principal), config, env, response)).RequireAuthorization();

// Somebody else's picture, by username. A face next to a name is the point of
// having one, and these appear wherever a person does: the inbox, a shared note,
// the roster. Nothing leaks that the directory typeahead doesn't already give
// any signed-in user — an unknown name and a user with no picture answer the
// same 404.
auth.MapGet("/avatar/{username}", async (
    string username, HttpResponse response, AppDbContext db, IConfiguration config, IHostEnvironment env, CancellationToken ct) =>
{
    var name = username.Trim();
    var id = await db.Users.Where(u => u.Username == name).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct);
    return id is null ? Results.NotFound() : AvatarFile(id.Value.ToString(), config, env, response);
}).RequireAuthorization();

// ── Background jobs ───────────────────────────────────────────────────────────
// Admin-only, because these describe the whole instance rather than one vault,
// and running one affects everybody's notes.
var jobsApi = app.MapGroup("/api/jobs").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");

jobsApi.MapGet("/", (JobRegistry jobs) => Results.Ok(jobs.Snapshot().Select(j => new
{
    j.Id,
    j.Name,
    j.Description,
    kind = j.Kind.ToString().ToLowerInvariant(),
    intervalSeconds = j.Interval?.TotalSeconds,
    j.Running,
    // A job that can be asked to run now is exactly one that has a timer — the
    // always-on ones have nothing to start.
    canTrigger = j.Kind != JobKind.Continuous,
    lastRun = j.LastRun is null ? null : new
    {
        startedUtc = j.LastRun.StartedUtc,
        finishedUtc = j.LastRun.FinishedUtc,
        j.LastRun.Ok,
        j.LastRun.Summary,
        j.LastRun.Error,
        durationMs = Math.Round(j.LastRun.DurationMs),
    },
})));

jobsApi.MapPost("/{id}/run", async (string id, JobRegistry jobs, CancellationToken ct) =>
{
    if (!jobs.Knows(id)) return Results.NotFound(new { error = "No such job." });

    var run = await jobs.RunAsync(id, ct);
    if (run is null)
        return Results.BadRequest(new { error = "That job runs by itself and can't be started by hand." });

    // A job that failed is still a completed request: the caller asked for it to
    // run, it ran, and the answer is what happened.
    return Results.Ok(new
    {
        run.Ok,
        run.Summary,
        run.Error,
        durationMs = Math.Round(run.DurationMs),
        finishedUtc = run.FinishedUtc,
    });
});

// ── Logs ──────────────────────────────────────────────────────────────────────
// Admin-only: what the instance has been doing and what went wrong, scrubbed of
// anything personal so an entry can be pasted straight into a public issue.
var logsApi = app.MapGroup("/api/logs").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");

logsApi.MapGet("/", async (AppDbContext db, ActivityLogStore store, string? level, DateTime? before, int? limit, CancellationToken ct) =>
{
    if (level is not null && level is not ("error" or "warning" or "info"))
        return Results.BadRequest(new { error = "Unknown level." });
    var hours = await LogRetention.ReadHours(db, ct);
    var take = Math.Clamp(limit ?? 100, 1, 500);
    var (entries, hasMore) = await store.ReadAsync(
        DateTime.UtcNow.AddHours(-hours), level, before?.ToUniversalTime(), take, ct);
    return Results.Ok(new { retentionHours = hours, entries, hasMore });
});

logsApi.MapPut("/retention", async (LogRetentionWrite body, AppDbContext db, ActivityLogStore store, CancellationToken ct) =>
{
    if (!LogRetention.Allowed.Contains(body.Hours))
        return Results.BadRequest(new { error = "Choose one of the listed periods." });
    var row = await db.Settings.FindAsync([LogRetention.Key], ct);
    if (row is null) db.Settings.Add(new AppSetting { Key = LogRetention.Key, Value = body.Hours.ToString() });
    else row.Value = body.Hours.ToString();
    await db.SaveChangesAsync(ct);
    // A shorter window applies now, not at the next hourly sweep.
    store.Sweep(DateTime.UtcNow.AddHours(-body.Hours));
    return Results.Ok(new { retentionHours = body.Hours });
});

logsApi.MapDelete("/", (ActivityLogStore store) =>
{
    store.Clear();
    return Results.NoContent();
});

// Any signed-in browser reports its own crashes here (render errors, uncaught
// exceptions); they land in the admin's log as "Browser". Scrubbed like the
// server's: the route is a pattern, the message and frames are patterns too.
app.MapPost("/api/logs/client", (ClientLogReport body, ActivityLogStore store) =>
{
    var message = LogScrubber.Scrub(body.Message ?? "");
    if (message.Length == 0) return Results.BadRequest(new { error = "Nothing to log." });
    if (message.Length > 1_000) message = message[..1_000] + "…";
    // Client routes are patterns ("/note/:id"); anything else is dropped.
    var route = body.Route is { Length: <= 120 } r && System.Text.RegularExpressions.Regex.IsMatch(r, "^/[a-z0-9/:_-]*$") ? r : null;
    var stack = string.Join("\n\n", new[] { body.Stack, body.ComponentStack }
        .Where(t => !string.IsNullOrWhiteSpace(t))
        .Select(t => LogScrubber.Scrub(t!.Length > 6_000 ? t[..6_000] : t)));
    store.Add(new ActivityLogEntry(
        ActivityLogStore.NewId(), DateTime.UtcNow, "error", "Browser",
        route is null ? message : $"{message} (on {route})",
        stack.Length == 0 ? null : new ActivityLogException(body.Type is { Length: <= 80 } t && System.Text.RegularExpressions.Regex.IsMatch(t, "^[A-Za-z][A-Za-z0-9_.]*$") ? t : "Error", message, stack)));
    return Results.Accepted();
}).RequireAuthorization().RequireRateLimiting(ClientLogRateLimit).WithTags("Admin");

// ── Admin user management ──────────────────────────────────────────────────────
// Role-gated provisioning for the settings Admin tab. Provisioned users get their
// tenant vault created + watched, same as the first-admin setup flow.
var admin = auth.MapGroup("/users").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");

admin.MapGet("/", async (AppDbContext db, CancellationToken ct) =>
{
    var withTotp = (await db.UserAuthenticators.Select(a => a.UserId).Distinct().ToListAsync(ct)).ToHashSet();
    var linked = (await db.ExternalLogins.Select(l => l.UserId).Distinct().ToListAsync(ct)).ToHashSet();
    return Results.Ok((await db.Users.OrderBy(u => u.Id).ToListAsync(ct)).Select(u => new
    {
        u.Id, u.Username, u.Name, u.Email, u.Role, u.MustChangePassword,
        disabled = u.DisabledUtc is not null,
        disabledUtc = AsUtc(u.DisabledUtc),
        u.DisabledReason,
        lastSignInUtc = AsUtc(u.LastSignInUtc),
        sso = linked.Contains(u.Id),
        hasPassword = !string.IsNullOrEmpty(u.PasswordHash),
        totpEnabled = withTotp.Contains(u.Id),
        deletionScheduledUtc = AsUtc(u.DeletionScheduledUtc),
    }));
});

// Create an account on someone's behalf. The admin may type a first password or
// leave it blank for a generated one; either way the account is flagged
// MustChangePassword, because a password its owner did not choose is a password
// somebody else knows. The password comes back in the response exactly once —
// it is never stored in the clear and no later call can read it again.
admin.MapPost("/", async (
    ProvisionRequest body, AppDbContext db, VaultObserver observer,
    EmailSender email, HttpContext http, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Username))
        return Results.BadRequest(new { error = "Username is required." });

    var chosen = string.IsNullOrWhiteSpace(body.Password);
    var password = chosen ? GeneratePassword() : body.Password!;
    if (!chosen && PasswordPolicy.Validate(password) is { } weak)
        return Results.BadRequest(new { error = weak });

    var username = body.Username.Trim();
    if (await db.Users.AnyAsync(u => u.Username == username, ct))
        return Results.Conflict(new { error = "Username already taken." });

    var address = body.Email?.Trim() ?? string.Empty;
    if (body.SendEmail == true && address.Length == 0)
        return Results.BadRequest(new { error = "Add an email address to send the sign-in details to." });

    var user = new User
    {
        Username = username,
        Name = string.IsNullOrWhiteSpace(body.Name) ? username : body.Name.Trim(),
        Email = address,
        PasswordHash = SecretHasher.HashPassword(password),
        PasswordChangedUtc = DateTime.UtcNow,
        Role = body.Role == "Admin" ? "Admin" : "User",
        MustChangePassword = true,
    };
    db.Users.Add(user);
    await db.SaveChangesAsync(ct);

    observer.WatchUser(user.Id.ToString()); // create + watch the new tenant's vault

    var emailed = false;
    if (body.SendEmail == true)
    {
        var url = email.PublicUrl(http.PublicOrigin());
        var sent = await email.SendAsync(
            address,
            "Your Papyra account is ready",
            $"An account has been created for you on Papyra.\n\n"
            + $"Address: {url}\nUsername: {username}\nFirst password: {password}\n\n"
            + "You will be asked to choose your own password the first time you sign in. "
            + "Until you do, this one is known to whoever set the account up.",
            ct);
        emailed = sent.Sent;
    }

    return Results.Ok(new
    {
        user.Id, user.Username, user.Name, user.Email, user.Role, user.MustChangePassword,
        // Shown once, so the admin can pass it on by hand when no mail went out.
        password,
        emailed,
    });
});

// Reset someone's password to one the admin can read out. Same bargain as
// provisioning: typed or generated, returned once, and the account must change
// it before it can be used for anything else.
admin.MapPost("/{id:int}/reset", async (
    int id, ResetRequest body, AppDbContext db, EmailSender email, TotpService totp, CancellationToken ct) =>
{
    var generated = string.IsNullOrWhiteSpace(body.Password);
    var password = generated ? GeneratePassword() : body.Password!;
    if (!generated && PasswordPolicy.Validate(password) is { } weak)
        return Results.BadRequest(new { error = weak });

    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();

    user.PasswordHash = SecretHasher.HashPassword(password);
    user.PasswordChangedUtc = DateTime.UtcNow;
    user.MustChangePassword = true;
    // Lost the phone too: they set a new authenticator up at their next sign-in.
    if (body.ResetTwoFactor == true) await ResetTwoFactorAsync(totp, user, ct);
    await db.SaveChangesAsync(ct);
    await ForgetSignInsAsync(db, user.Id, ct);

    var emailed = false;
    if (body.SendEmail == true && !string.IsNullOrWhiteSpace(user.Email))
    {
        var sent = await email.NotifyAsync(
            user, NotificationCatalog.PasswordReset,
            "Your Papyra password was reset",
            $"An administrator reset the password for \"{user.Username}\".\n\n"
            + $"Temporary password: {password}\n\n"
            + "You will be asked to choose your own the next time you sign in.",
            ct: ct);
        emailed = sent.Sent;
    }

    return Results.Ok(new { password, emailed });
});

// Lost authenticator: clear it. The owner signs in with their password and sets a
// new one up before anything else (the enrolment gate), and every open session
// and remembered browser is forgotten.
admin.MapPost("/{id:int}/reset-2fa", async (int id, HttpContext http, AppDbContext db, EmailSender email, TotpService totp, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();
    await ResetTwoFactorAsync(totp, user, ct);
    await db.SaveChangesAsync(ct);
    await ForgetSignInsAsync(db, user.Id, ct);
    email.NotifyInBackground(user, NotificationCatalog.TotpChanged, "Your Papyra authenticator was reset",
        $"An administrator reset the authenticator on @{user.Username}. Set a new one up the next time you sign in.\n\n"
        + "If you didn't ask for this, tell your administrator.",
        RequestDetails(user, http));
    return Results.NoContent();
});

// A recovery link for an account whose owner can't sign in and shouldn't be read
// a password down the phone. Same one-hour, single-use token as the self-service
// "forgot password" flow — the difference is only who asked for it. Returned to
// the admin so it can be handed over out of band when mail isn't configured.
admin.MapPost("/{id:int}/recovery-link", async (
    int id, RecoveryLinkRequest body, AppDbContext db, EmailSender email,
    HttpContext http, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();

    if (body.SendEmail == true && string.IsNullOrWhiteSpace(user.Email))
        return Results.BadRequest(new { error = "That account has no email address to send to." });

    var (token, hash) = NewAuthToken();
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = hash,
        Kind = "reset",
        UserId = user.Id,
        Email = user.Email,
        Username = user.Username,
        ExpiresUtc = DateTime.UtcNow.AddHours(1),
    });
    await db.SaveChangesAsync(ct);

    var link = $"{email.PublicUrl(http.PublicOrigin())}/reset-password?token={token}";

    var emailed = false;
    if (body.SendEmail == true)
    {
        var sent = await email.NotifyAsync(
            user, NotificationCatalog.PasswordReset,
            "Reset your Papyra password",
            $"An administrator started a password reset for \"{user.Username}\".\n\n"
            + $"Set a new one here:\n{link}\n\n"
            + "This link expires in 1 hour and can be used once.",
            ct: ct);
        emailed = sent.Sent;
    }

    return Results.Ok(new { link, expiresInMinutes = 60, emailed });
});

// Delete a user account. Refuses self-deletion (avoid locking yourself out) and
// removing the last admin. Clears the account's API keys + shares (owned and
// received); the user's note files stay on disk (the source of truth) so nothing
// is silently destroyed — a self-hoster can reclaim or re-import them.
admin.MapDelete("/{id:int}", async (int id, ClaimsPrincipal me, AppDbContext db, EmailSender email, CancellationToken ct) =>
{
    if (id == int.Parse(Uid(me)))
        return Results.BadRequest(new { error = "You can't delete your own account." });

    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();

    if (user.Role == "Admin" && await db.Users.CountAsync(u => u.Role == "Admin", ct) <= 1)
        return Results.BadRequest(new { error = "Can't delete the last admin." });

    db.ApiKeys.RemoveRange(db.ApiKeys.Where(k => k.UserId == id));
    db.Shares.RemoveRange(db.Shares.Where(s => s.OwnerId == id || s.GranteeUserId == id));
    db.AccessRequests.RemoveRange(db.AccessRequests.Where(r => r.OwnerId == id || r.RequesterUserId == id));
    db.Notifications.RemoveRange(db.Notifications.Where(n => n.UserId == id || n.ActorUserId == id));
    db.KnownDevices.RemoveRange(db.KnownDevices.Where(d => d.UserId == id));
    db.ExternalLogins.RemoveRange(db.ExternalLogins.Where(l => l.UserId == id));
    var commentIds = db.NoteComments.Where(c => c.AuthorId == id || c.OwnerId == id).Select(c => c.Id);
    db.CommentReactions.RemoveRange(db.CommentReactions.Where(r => r.UserId == id || commentIds.Contains(r.CommentId)));
    db.NoteComments.RemoveRange(db.NoteComments.Where(c => c.AuthorId == id || c.OwnerId == id));
    db.Users.Remove(user);
    await db.SaveChangesAsync(ct);
    await TellOtherAdmins(db, email, int.Parse(Uid(me)), $"{user.Username}'s account was deleted",
        $"The account \"{user.Username}\" was deleted by @{me.Identity?.Name}. Their note files stay on the server's disk.", ct);
    return Results.NoContent();
});

// Promote to admin or return to a regular account. Takes effect on the person's
// very next request (the account-standing middleware re-reads the role), so no
// sign-out is needed either way. You can't change your own role — another admin
// has to — and the last active admin can't be demoted, or nobody could manage
// the instance any more.
// Correct someone's name, username or email. An admin can already reset the
// password, so moving the email grants nothing new — but the owner is told, at
// the address it's leaving, and their open tabs re-read who they are.
admin.MapPut("/{id:int}/profile", async (
    int id, AdminProfileRequest body, ClaimsPrincipal me, AppDbContext db, EmailSender email,
    IHubContext<NotesHub> hub, RenamePropagationService renames, CancellationToken ct) =>
{
    // Your own email change asks for a code (PUT /profile); this door must not skip it.
    if (id == int.Parse(Uid(me)))
        return Results.BadRequest(new { error = "Change your own details under Settings → Profile." });
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();
    var previousEmail = user.Email;
    var changes = new List<string>();
    string? oldUsername = null;

    if (body.Username is not null)
    {
        var wanted = body.Username.Trim();
        if (ProfileRules.UsernameProblem(wanted) is { } bad)
            return Results.BadRequest(new { error = bad, field = "username" });
        if (!string.Equals(wanted, user.Username, StringComparison.Ordinal))
        {
            var lower = wanted.ToLower();
            if (await db.Users.AnyAsync(u => u.Id != id && u.Username.ToLower() == lower, ct))
                return Results.Conflict(new { error = "That username is taken.", field = "username" });
            changes.Add($"username @{user.Username} → @{wanted}");
            oldUsername = user.Username;
            user.Username = wanted;
        }
    }
    if (body.Name is not null)
    {
        var name = body.Name.Trim();
        if (name.Length > ProfileRules.MaxNameLength)
            return Results.BadRequest(new { error = $"Keep the name under {ProfileRules.MaxNameLength} characters.", field = "name" });
        name = name.Length == 0 ? user.Username : name;
        if (name != user.Name) changes.Add($"name → {name}");
        user.Name = name;
    }
    if (body.Email is not null)
    {
        var address = body.Email.Trim();
        if (address.Length > 0)
        {
            if (!ProfileRules.IsEmail(address))
                return Results.BadRequest(new { error = "That doesn’t look like an email address.", field = "email" });
            var lower = address.ToLower();
            if (await db.Users.AnyAsync(u => u.Id != id && u.Email.ToLower() == lower, ct))
                return Results.Conflict(new { error = "Another account already uses that email.", field = "email" });
        }
        if (!string.Equals(address, user.Email, StringComparison.OrdinalIgnoreCase))
            changes.Add(address.Length == 0 ? "email removed" : $"email → {address}");
        user.Email = address;
    }

    await db.SaveChangesAsync(ct);
    if (oldUsername is not null) renames.UsernameChanged(oldUsername, user.Username);
    if (changes.Count > 0)
    {
        await hub.Clients.User(id.ToString()).SendAsync("AccountChanged", ct);
        if (!string.IsNullOrWhiteSpace(previousEmail))
            await email.SendAsync(previousEmail, "Your Papyra account details were changed",
                $"@{me.Identity?.Name} (an administrator) changed your account:\n\n{string.Join("\n", changes.Select(c => $"• {c}"))}\n\n"
                + "If you didn't expect this, contact your Papyra administrator.", ct);
    }
    return Results.Ok(new { user.Id, user.Username, user.Name, user.Email });
});

admin.MapPut("/{id:int}/role", async (
    int id, RoleChangeRequest body, ClaimsPrincipal me, AppDbContext db, EmailSender email,
    IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    var role = body.Role switch { "Admin" => "Admin", "User" => "User", _ => null };
    if (role is null) return Results.BadRequest(new { error = "Role must be Admin or User." });
    if (id == int.Parse(Uid(me)))
        return Results.BadRequest(new { error = "You can't change your own role. Ask another admin." });

    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();
    if (user.Role == role) return Results.Ok(new { user.Id, user.Role });

    if (user.Role == "Admin" && await ActiveAdminsOtherThan(db, id, ct) == 0)
        return Results.BadRequest(new { error = "That's the last active admin. Make someone else an admin first." });

    user.Role = role;
    await db.SaveChangesAsync(ct);
    // Their open tabs re-read who they are, so admin pages appear or go at once.
    await hub.Clients.User(id.ToString()).SendAsync("AccountChanged", ct);

    email.NotifyInBackground(user, NotificationCatalog.AccountStatus,
        role == "Admin" ? "You're now an administrator on Papyra" : "Your Papyra account is now a regular account",
        role == "Admin"
            ? $"@{me.Identity?.Name} made \"{user.Username}\" an administrator. You can now manage accounts and "
              + "this server's settings from Settings. Administrators still can't read anyone else's notes."
            : $"@{me.Identity?.Name} changed \"{user.Username}\" back to a regular account. Your notes are untouched; "
              + "the administration pages are no longer available to you.");
    await TellOtherAdmins(db, email, int.Parse(Uid(me)),
        $"{user.Username} is now {(role == "Admin" ? "an admin" : "a regular user")}",
        $"@{me.Identity?.Name} changed the role of \"{user.Username}\" to {role}.", ct, exceptUserId: user.Id);
    return Results.Ok(new { user.Id, user.Role });
});

// Lock an account out — a leaked password, a person who left — without deleting
// anything. Every way in is refused while it is disabled (password, passkey,
// SSO, API keys, reset links) and sessions already open end on their next request.
admin.MapPost("/{id:int}/disable", async (
    int id, DisableRequest body, ClaimsPrincipal me, AppDbContext db, EmailSender email,
    UnlockTokenStore unlockTokens, IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    if (id == int.Parse(Uid(me)))
        return Results.BadRequest(new { error = "You can't disable your own account." });
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();
    if (user.DisabledUtc is not null) return Results.NoContent();
    if (user.Role == "Admin" && await ActiveAdminsOtherThan(db, id, ct) == 0)
        return Results.BadRequest(new { error = "That's the last active admin." });

    var reason = body.Reason?.Trim();
    user.DisabledUtc = DateTime.UtcNow;
    user.DisabledReason = string.IsNullOrEmpty(reason) ? null : reason[..Math.Min(reason.Length, 200)];
    // Outstanding reset links would be a way back in.
    await db.AuthTokens.Where(t => t.UserId == id && t.UsedUtc == null)
        .ExecuteUpdateAsync(u => u.SetProperty(t => t.UsedUtc, DateTime.UtcNow), ct);
    await db.SaveChangesAsync(ct);
    unlockTokens.RevokeUser(id.ToString());
    // Open tabs find out now rather than at their next save.
    await hub.Clients.User(id.ToString()).SendAsync("AccountDisabled", ct);

    email.NotifyInBackground(user, NotificationCatalog.AccountStatus,
        "Your Papyra account has been disabled",
        $"An administrator disabled \"{user.Username}\". You can't sign in until it is turned back on. "
        + "Your notes are kept exactly as they were.\n\n"
        + "If you weren't expecting this, contact the person who runs your Papyra.");
    await TellOtherAdmins(db, email, int.Parse(Uid(me)), $"{user.Username}'s account was disabled",
        $"@{me.Identity?.Name} disabled \"{user.Username}\"."
        + (user.DisabledReason is null ? string.Empty : $"\n\nReason given: {user.DisabledReason}"), ct, exceptUserId: user.Id);
    return Results.NoContent();
});

admin.MapPost("/{id:int}/enable", async (
    int id, ClaimsPrincipal me, AppDbContext db, EmailSender email, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([id], ct);
    if (user is null) return Results.NotFound();
    if (user.DisabledUtc is null) return Results.NoContent();
    user.DisabledUtc = null;
    user.DisabledReason = null;
    await db.SaveChangesAsync(ct);

    email.NotifyInBackground(user, NotificationCatalog.AccountStatus,
        "Your Papyra account is active again",
        $"An administrator turned \"{user.Username}\" back on — you can sign in again.\n\n"
        + "If your password may have leaked, choose a new one under Settings → Profile after you sign in.");
    await TellOtherAdmins(db, email, int.Parse(Uid(me)), $"{user.Username}'s account was re-enabled",
        $"@{me.Identity?.Name} turned \"{user.Username}\" back on.", ct, exceptUserId: user.Id);
    return Results.NoContent();
});

// ── User directory (mention typeahead) ────────────────────────────────────────
// Typing `@` needs to resolve a name to a real account, but /api/auth/users is
// admin-only and handing the full roster to every tenant on a shared instance is
// too much to trade for autocomplete. This is the narrow version: prefix-only,
// two characters minimum, at most eight rows, and username + display name are the
// only fields that leave — no id, no email, no role. A determined caller can still
// enumerate by walking prefixes, which is inherent to any typeahead; the rate limit
// makes that slow and visible rather than free.
var directory = app.MapGroup("/api/users").RequireAuthorization().WithTags("Directory");

directory.MapGet("/search", async (string? q, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
{
    var query = (q ?? string.Empty).Trim();
    // A username is [A-Za-z0-9._-], so anything else is not a prefix any account
    // could have — reject it here rather than spending a query on it.
    // This also keeps LIKE metacharacters out of the pattern. EF already escapes
    // them (the translation is `LIKE @p ESCAPE '\'`, so a `%` is matched
    // literally), but a bare `%` matching the entire roster is the one failure
    // this endpoint must never have, and that guarantee is worth more than a
    // dependency on a provider translation detail.
    if (query.Length > 64 || !query.All(IsUsernameChar))
        return Results.Ok(Array.Empty<UserSuggestion>());

    var meId = int.Parse(Uid(me));
    var prefix = query.ToLowerInvariant();
    // An empty query lists the first page of accounts rather than nothing. This
    // endpoint originally required two characters, on the theory that it made the
    // roster harder to enumerate — but the only caller is the `@` typeahead, and
    // typing `@` is exactly when a person expects to see who they can mention.
    // The old rule meant the dropdown stayed empty until the third keystroke,
    // which reads as "mentions are broken". The privacy it bought was thin
    // anyway: an authenticated user on a self-hosted vault can page through
    // prefixes, and the cap plus the per-account rate limit are what actually
    // bound the exposure.
    var matches = await db.Users
        // Self is excluded: a self-mention is dropped at delivery, so offering it
        // would only invite a ping that silently goes nowhere.
        .Where(u => u.Id != meId && (prefix.Length == 0 || u.Username.ToLower().StartsWith(prefix)))
        .OrderBy(u => u.Username)
        .Take(8)
        .Select(u => new UserSuggestion(u.Username, u.Name))
        .ToListAsync(ct);

    return Results.Ok(matches);
}).RequireRateLimiting(UserSearchRateLimit);

// ── Per-user notification preferences ────────────────────────────────────────
// The catalog of everything Papyra can tell a person about, with their switch for
// each. Critical ones come back locked on. Email is the only channel today;
// `channels` is how the settings screen will learn about push.
auth.MapGet("/notifications", async (ClaimsPrincipal me, AppDbContext db, EmailSender email, ChannelDeliveryService delivery, InstanceConfigStore config, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    var user = await db.Users.FindAsync([int.Parse(Uid(me))], ct);
    if (user is null) return Results.NotFound();
    return Results.Ok(new
    {
        // The UI explains why the switches do nothing on an instance with no
        // mail configured, rather than silently pretending they work.
        emailConfigured = email.IsConfigured,
        hasAddress = !string.IsNullOrWhiteSpace(user.Email),
        channels = NotificationCatalog.Channels,
        // The chat channels an admin has switched on and set up (empty until a provider is).
        available = delivery.AvailableChannels(),
        groups = NotificationCatalog.Groups
            .Where(g => g.Key != "admin" || user.Role == "Admin")
            .Select(g => new { id = g.Key, label = g.Value }),
        events = NotificationCatalog.Events
            .Where(e => e.Listed && (!e.AdminOnly || user.Role == "Admin"))
            .Select(e => new
            {
                e.Id, e.Group, e.Label, e.Description, e.Critical,
                email = NotificationPrefs.Wants(user, e.Id, NotificationCatalog.Email),
                // The same switch for each chat channel. Always-on notices are mail only.
                chat = e.Critical
                    ? new Dictionary<string, bool>()
                    : NotificationCatalog.Channels.Where(NotificationCatalog.IsChatChannel)
                        .ToDictionary(c => c, c => NotificationPrefs.Wants(user, e.Id, c)),
            }),
        // The two original switches, for clients that predate the catalog.
        mention = NotificationPrefs.Wants(user, NotificationCatalog.Mention),
        share = NotificationPrefs.Wants(user, NotificationCatalog.Shared),
    });
}).RequireAuthorization();

auth.MapPut("/notifications", async (
    NotificationPrefsWrite body, ClaimsPrincipal me, AppDbContext db, CancellationToken ct) =>
{
    var user = await db.Users.FindAsync([int.Parse(Uid(me))], ct);
    if (user is null) return Results.NotFound();
    if (body.Mention is { } m) NotificationPrefs.Set(user, NotificationCatalog.Mention, m);
    if (body.Share is { } sh)
    {
        NotificationPrefs.Set(user, NotificationCatalog.Shared, sh);
        NotificationPrefs.Set(user, NotificationCatalog.AccessRequested, sh);
        NotificationPrefs.Set(user, NotificationCatalog.AccessAnswered, sh);
    }
    foreach (var change in body.Events ?? [])
    {
        if (!NotificationPrefs.Set(user, change.Id ?? string.Empty, change.Enabled, change.Channel ?? NotificationCatalog.Email))
            return Results.BadRequest(new { error = NotificationCatalog.Find(change.Id ?? string.Empty) is { Critical: true }
                ? "That notification is always sent — it keeps your account safe."
                : "No such notification." });
    }
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
}).RequireAuthorization();

// ── Admin: SSO (OIDC) configuration ───────────────────────────────────────────
// Admin-only. The client secret is never returned — only whether one is stored —
// so opening the settings page cannot leak it to a shoulder-surfer or a browser
// extension, and saving the form without retyping it keeps the stored value.
var oidcAdmin = auth.MapGroup("/oidc").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");

// The public origin the provider must redirect back to (Settings → Email's
// public URL when set, else the address this page was loaded from).
static string SsoOrigin(EmailSender email, HttpContext http) =>
    email.PublicUrl(http.PublicOrigin()).TrimEnd('/');

oidcAdmin.MapGet("/", async (InstanceConfigStore config, EmailSender email, HttpContext http, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    var origin = SsoOrigin(email, http);
    return Results.Ok(new
    {
        display = SsoProviders.Display(config),
        origin,
        // What a new provider's redirect URI will look like (its id comes from its name).
        redirectUriPrefix = $"{origin}/signin-oidc/",
        providers = SsoProviders.Read(config).Select(p => new
        {
            p.Id, p.Kind, p.DisplayName, p.Authority, p.ClientId, p.Enabled, p.Ready,
            hasClientSecret = !string.IsNullOrWhiteSpace(p.ClientSecret),
            p.Icon, p.IconData, p.HoverText,
            // The exact URI the IdP must whitelist. Getting this wrong is the most
            // common OIDC setup failure, so hand it to the admin rather than making
            // them infer it.
            redirectUri = $"{origin}{SsoProviders.CallbackPath(p.Id)}",
        }),
    });
});

oidcAdmin.MapPut("/display", async (SsoDisplayWrite body, InstanceConfigStore config, CancellationToken ct) =>
{
    var display = body.Display == "icons" ? "icons" : "buttons";
    await config.SetAsync(new Dictionary<string, string?> { [SsoProviders.DisplayKey] = display }, ct);
    return Results.Ok(new { display });
});

// Add a provider (no id) or change one. The client secret is only replaced when
// one is sent, so saving the form without retyping it keeps the stored value.
async Task<IResult> SaveSsoProvider(
    string? id, SsoProviderWrite body, InstanceConfigStore config, IAuthenticationSchemeProvider schemes,
    IOptionsMonitorCache<OpenIdConnectOptions> optionsCache, EmailSender email, HttpContext http, CancellationToken ct)
{
    await config.EnsureLoadedAsync(ct);
    var list = SsoProviders.Read(config);
    var existing = id is null ? null : list.FirstOrDefault(p => p.Id == id);
    if (id is not null && existing is null) return Results.NotFound();

    var name = body.DisplayName?.Trim() ?? string.Empty;
    var authority = body.Authority?.Trim() ?? string.Empty;
    var clientId = body.ClientId?.Trim() ?? string.Empty;
    var enabled = body.Enabled == true;
    if (name.Length == 0) return Results.BadRequest(new { error = "Give the provider a name.", field = "displayName" });
    if (name.Length > 40) return Results.BadRequest(new { error = "Keep the name under 40 characters.", field = "displayName" });
    // Refuse to switch on a configuration that cannot work — otherwise the login
    // screen advertises an SSO button that dead-ends at the IdP.
    if (enabled && (authority.Length == 0 || clientId.Length == 0))
        return Results.BadRequest(new { error = "Issuer URL and Client ID are required to turn it on." });
    if (authority.Length > 0)
    {
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri))
            return Results.BadRequest(new { error = "Issuer URL must be an absolute URL.", field = "authority" });
        // Tokens and the client secret cross this connection, so plaintext HTTP
        // is refused outright. Loopback stays allowed for local IdP testing.
        if (authorityUri.Scheme != Uri.UriSchemeHttps && !authorityUri.IsLoopback)
            return Results.BadRequest(new { error = "Issuer URL must use HTTPS (or be a loopback address for testing).", field = "authority" });
    }
    var hover = body.HoverText?.Trim();
    if (hover is { Length: > 80 }) return Results.BadRequest(new { error = "Keep the hover text under 80 characters.", field = "hoverText" });
    var iconData = body.IconData?.Trim();
    if (!string.IsNullOrEmpty(iconData))
    {
        // Shown in an <img>, so an SVG's scripts never run; still, only images, and small.
        if (!System.Text.RegularExpressions.Regex.IsMatch(iconData, @"^data:image/(png|jpeg|webp|gif|svg\+xml);base64,[A-Za-z0-9+/=]+$"))
            return Results.BadRequest(new { error = "The icon must be a PNG, JPEG, WebP, GIF or SVG image.", field = "iconData" });
        if (iconData.Length > 96_000)
            return Results.BadRequest(new { error = "Keep the icon under 64 KB.", field = "iconData" });
    }

    var provider = existing ?? new SsoProvider { Id = SsoProviders.NewId(name, list.Select(p => p.Id)) };
    provider.Kind = body.Kind is "authentik" or "keycloak" or "google" or "entra" ? body.Kind : "other";
    provider.DisplayName = name;
    provider.Authority = authority;
    provider.ClientId = clientId;
    provider.Enabled = enabled;
    provider.Icon = string.IsNullOrWhiteSpace(body.Icon) ? null : body.Icon.Trim();
    provider.IconData = string.IsNullOrEmpty(iconData) ? null : iconData;
    provider.HoverText = string.IsNullOrEmpty(hover) ? null : hover;
    if (body.ClientSecret is not null) provider.ClientSecret = body.ClientSecret.Trim();
    if (existing is null) list.Add(provider);

    await SsoProviders.WriteAsync(config, list, ct);
    // The auth stack caches resolved options per scheme; without this the
    // handler would keep using the previous IdP until the process restarted.
    await SsoProviders.SyncSchemesAsync(schemes, optionsCache, list);
    return Results.Ok(new { provider.Id, redirectUri = $"{SsoOrigin(email, http)}{SsoProviders.CallbackPath(provider.Id)}" });
}

oidcAdmin.MapPost("/providers", (SsoProviderWrite body, InstanceConfigStore config, IAuthenticationSchemeProvider schemes,
    IOptionsMonitorCache<OpenIdConnectOptions> cache, EmailSender email, HttpContext http, CancellationToken ct) =>
    SaveSsoProvider(null, body, config, schemes, cache, email, http, ct));

oidcAdmin.MapPut("/providers/{id}", (string id, SsoProviderWrite body, InstanceConfigStore config, IAuthenticationSchemeProvider schemes,
    IOptionsMonitorCache<OpenIdConnectOptions> cache, EmailSender email, HttpContext http, CancellationToken ct) =>
    SaveSsoProvider(id, body, config, schemes, cache, email, http, ct));

// Remove a provider. People linked through it keep their accounts (and any
// other way in); their link to it goes, so re-adding it links afresh by email.
oidcAdmin.MapDelete("/providers/{id}", async (string id, InstanceConfigStore config, AppDbContext db,
    IAuthenticationSchemeProvider schemes, IOptionsMonitorCache<OpenIdConnectOptions> cache, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    var list = SsoProviders.Read(config);
    if (list.RemoveAll(p => p.Id == id) == 0) return Results.NotFound();
    await SsoProviders.WriteAsync(config, list, ct);
    await SsoProviders.SyncSchemesAsync(schemes, cache, list);
    await db.ExternalLogins.Where(l => l.Provider == id).ExecuteDeleteAsync(ct);
    return Results.NoContent();
});

// "Test" in the SSO guide: can Papyra reach the provider, and is it an OIDC
// provider? Fetches its discovery document and reports what it found, so a
// wrong issuer URL fails here, with a reason, instead of at someone's sign-in.
oidcAdmin.MapPost("/test", async (OidcTestRequest body, IHttpClientFactory http, CancellationToken ct) =>
{
    var authority = body.Authority?.Trim().TrimEnd('/') ?? string.Empty;
    if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback))
        return Results.Ok(new { ok = false, error = "Use the issuer URL, starting with https://." });
    try
    {
        using var res = await http.CreateClient("sso-probe").GetAsync($"{authority}/.well-known/openid-configuration", ct);
        if (!res.IsSuccessStatusCode)
            return Results.Ok(new { ok = false, error = $"The provider answered {(int)res.StatusCode}. Check the issuer URL — it's usually shown on the app's page in your provider." });
        using var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var issuer = doc.RootElement.TryGetProperty("issuer", out var i) ? i.GetString() : null;
        if (issuer is null || !doc.RootElement.TryGetProperty("authorization_endpoint", out _))
            return Results.Ok(new { ok = false, error = "That address answered, but not like a sign-in provider." });
        return Results.Ok(new { ok = true, issuer });
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
    {
        return Results.Ok(new { ok = false, error = "Couldn’t reach that address from this server." });
    }
}).RequireRateLimiting(AuthRateLimit);

// ── Admin: outbound mail (SMTP) ───────────────────────────────────────────────
// Admin-only, same shape as the SSO panel: the password is write-only, and a
// test send proves the settings before anyone depends on them for a reset link.
var smtpAdmin = auth.MapGroup("/smtp").RequireAuthorization(p => p.RequireRole("Admin")).WithTags("Admin");

smtpAdmin.MapGet("/", async (InstanceConfigStore config, CancellationToken ct) =>
{
    await config.EnsureLoadedAsync(ct);
    return Results.Ok(new
    {
        enabled = config.GetBool(SmtpKeys.Enabled),
        host = config.GetOrEmpty(SmtpKeys.Host),
        port = config.GetInt(SmtpKeys.Port, 587),
        useSsl = config.GetBool(SmtpKeys.UseSsl),
        username = config.GetOrEmpty(SmtpKeys.Username),
        hasPassword = config.Has(SmtpKeys.Password),
        fromAddress = config.GetOrEmpty(SmtpKeys.FromAddress),
        fromName = config.GetOrEmpty(SmtpKeys.FromName),
        publicUrl = config.GetOrEmpty(SmtpKeys.PublicUrl),
    });
});

smtpAdmin.MapPut("/", async (SmtpConfigWrite body, InstanceConfigStore config, HttpContext http, CancellationToken ct) =>
{
    var (values, problem) = SmtpValues(body);
    if (problem is not null) return Results.BadRequest(new { error = problem });
    await config.SetAsync(values!, ct);
    await RememberAdminOriginAsync(http, "Admin", ct);
    return Results.NoContent();
})
    .WithSummary("Configure outbound email (admin)");

// Prove the settings work before anyone's password reset depends on them.
smtpAdmin.MapPost("/test", async (
    SmtpTestRequest body, ClaimsPrincipal me, AppDbContext db, EmailSender email, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(me));
    var self = await db.Users.FindAsync([uid], ct);
    var to = string.IsNullOrWhiteSpace(body.To) ? self?.Email : body.To.Trim();
    if (string.IsNullOrWhiteSpace(to))
        return Results.BadRequest(new { error = "No address to send to — set one on your profile or type one here." });

    var result = await email.SendAsync(
        to,
        "Papyra test email",
        "This is a test message from your Papyra instance.\n\n"
        + "If you're reading this, outbound email is working.",
        ct);

    return result.Sent
        ? Results.Ok(new { sent = true, to })
        : Results.BadRequest(new { sent = false, error = result.Error });
})
    .WithSummary("Send a test email (admin)");

// ── Admin: invitations ────────────────────────────────────────────────────────
// Invite by email instead of handing out a password. The token is single-use and
// short-lived; the account is created only when the invitee sets their password,
// so an unaccepted invite leaves nothing behind but an expiring row.
smtpAdmin.MapPost("/invite", async (
    InviteRequest body, AppDbContext db, EmailSender email, HttpContext http, CancellationToken ct) =>
{
    var username = body.Username?.Trim() ?? string.Empty;
    var address = body.Email?.Trim() ?? string.Empty;
    if (username.Length == 0 || address.Length == 0)
        return Results.BadRequest(new { error = "Username and email are required." });
    if (!MailAddress.TryCreate(address, out _))
        return Results.BadRequest(new { error = "That is not a valid email address." });
    if (await db.Users.AnyAsync(u => u.Username == username, ct))
        return Results.Conflict(new { error = "Username already taken." });
    if (!email.IsConfigured)
        return Results.BadRequest(new { error = "Configure outbound email before sending invitations." });

    var (token, hash) = NewAuthToken();
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = hash,
        Kind = "invite",
        Email = address,
        Username = username,
        Role = body.Role == "Admin" ? "Admin" : "User",
        ExpiresUtc = DateTime.UtcNow.AddDays(7),
    });
    await db.SaveChangesAsync(ct);

    var link = $"{email.PublicUrl(http.PublicOrigin())}/accept-invite?token={token}";
    var result = await email.SendAsync(
        address,
        "You've been invited to Papyra",
        $"You've been invited to join a Papyra vault as \"{username}\".\n\n"
        + $"Set your password to finish signing up:\n{link}\n\n"
        + "This link expires in 7 days. If you weren't expecting it, ignore this email.",
        ct);

    return result.Sent
        ? Results.Ok(new { sent = true })
        : Results.BadRequest(new { sent = false, error = result.Error });
})
    .WithSummary("Invite a user by email (admin)");

// ── Notes CRUD ───────────────────────────────────────────────────────────────
// Reads serve the in-memory vault (no disk hit); writes go through the atomic
// markdown engine, logging the path in the Write-Ring so the watcher ignores the
// echo. Filesystem stays the source of truth — VaultState is just a mirror.
var notes = app.MapGroup("/api/notes").RequireAuthorization().WithTags("Notes");

notes.MapGet("/", (ClaimsPrincipal user, VaultState state, DateTime? from, DateTime? to) =>
{
    var snap = state.SnapshotDesk(Uid(user));
    // Inclusive day-range filter (heatmap cell → dashboard filter).
    if (from is not null || to is not null)
        snap = snap.Where(n =>
            (from is null || n.Updated.Date >= from.Value.Date) &&
            (to is null || n.Updated.Date <= to.Value.Date)).ToList();
    // `secure: true` bodies never ride the list — metadata only.
    return Results.Ok(snap.Select(RedactSecure));
})
    .WithSummary("List notes")
    .WithDescription("Returns the caller's notes (metadata + body) from the in-memory vault. Optional from/to filter by last-modified date.");

// Note activity by day (year → month → day → count) for the knowledge heatmap.
notes.MapGet("/activity", (ClaimsPrincipal user, VaultState state) =>
    Results.Ok(TemporalActivity.Group(state.SnapshotDesk(Uid(user)).Where(n => !n.Trashed).Select(n => n.Updated))))
    .WithSummary("Note activity heatmap");

// Reveal a `secure: true` note's body. The ONLY route that serves it, and only in
// exchange for a live biometric unlock token belonging to this same user (see
// Sprint 17.1). Without one the body is never sent — the gate is server-side, so a
// bypassed client blur reveals nothing.
notes.MapGet("/{id}/secure", (
    string id, ClaimsPrincipal user, HttpRequest request, VaultState state, UnlockTokenStore unlockTokens) =>
{
    var uid = Uid(user);
    var token = request.Headers["X-Unlock-Token"].ToString();
    if (IsApiKey(user) || !unlockTokens.IsValid(token, uid))
        return Results.Json(new { error = "Unlock required.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);

    var path = state.PathFor(uid, id);
    if (path is null || !state.TryGet(uid, path, out var note) || note is null) return Results.NotFound();
    return Results.Ok(new { note.Id, note.Title, note.Body });
})
    .WithSummary("Reveal a secure note's body")
    .WithDescription("Requires a valid X-Unlock-Token from a successful WebAuthn assertion; 401 otherwise.");

// ── Manual ordering (drag-and-drop) ──────────────────────────────────────────
// The grid default-sorts by `updated` (recency); a manual drag overrides that by
// pinning a note to a fractional Key, kept until the note is dragged again (an
// edit no longer resets it). `SetAt` records when the drag happened.
// Literal "/order" outranks the "/{id}" param route, so there's no collision.
notes.MapGet("/order", (ClaimsPrincipal user, OrderStore order) =>
    Results.Ok(order.Read(Uid(user))));

notes.MapPut("/order", (OrderWrite body, ClaimsPrincipal user, OrderStore order) =>
{
    var map = (body.Entries ?? [])
        .Where(e => !string.IsNullOrEmpty(e.Id))
        .ToDictionary(e => e.Id, e => new OrderStore.Entry(e.Key, e.SetAt), StringComparer.Ordinal);
    order.Write(Uid(user), map);
    return Results.Ok(map);
});

notes.MapPut("/{id}", async (
    string id,
    NoteWrite body,
    ClaimsPrincipal user,
    VaultState state,
    MarkdownStorageService storage,
    WriteRing writeRing,
    SearchIndexService search,
    SnapshotService snapshots,
    WebArchiverService archiver,
    MediaJobQueue mediaJobs,
    WebhookDispatcherService webhooks,
    MentionDeliveryService mentions,
    EmbeddingService embeddings,
    VaultObserverOptions vault,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory loggerFactory,
    HttpContext http,
    ICollabEngine collab,
    NoteWriteLocks writeLocks,
    LockedNoteSealer sealer,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json,
    IHubContext<NotesHub> hub,
    CancellationToken ct) =>
{
    // A new note's file starts under its id until it has a title (then it is
    // renamed — see NoteFileNamer). PathGuard stops it escaping the vault, but
    // a name like `..%2F..%2Fetc%2Fpasswd` still landed as a literal file the API
    // could never address again — reject it up front instead.
    if (!PathGuard.IsValidNoteId(id))
        return Results.BadRequest(new { error = "Invalid note id." });

    var from = body.Base;
    if (from is { Body: null })
        return Results.BadRequest(new { error = "The base needs the text the edit started from.", code = "base_invalid" });

    var uid = Uid(user);
    // Capture the prior revision (if any) so we can diff for webhook events below.
    var priorPath = state.PathFor(uid, id);
    Note? prior = null;
    if (priorPath is not null) state.TryGet(uid, priorPath, out prior);
    // A journal entry is written through /api/journal (its own day, mood and lock
    // rules); the generic save would rebuild it as a plain note.
    if (prior is not null ? JournalPaths.IsJournal(prior) : JournalPaths.IsJournalId(id))
        return JournalGuards.NotHere();

    // Resolve under the caller's vault and verify it can't escape (→ 403).
    // Where it is now; a new note's file is named below, once its title is known.
    var path = priorPath;

    // Locking and unlocking a note are the two moves the vault has to police.
    // Locking needs a PIN to exist — a secure note must always have a way in that
    // does not depend on one device. Unlocking (secure → plain) releases the body
    // into the list, search and snapshots, so it needs the vault open right now:
    // a stolen session alone must not be able to take the lock off.
    var wasSecure = prior?.Secure ?? false;
    var wantsSecure = (from is not null && wasSecure) || (body.Secure ?? wasSecure);
    if (wantsSecure && !wasSecure)
    {
        var owner = await http.RequestServices.GetRequiredService<AppDbContext>().Users.FindAsync([int.Parse(uid)], ct);
        if (string.IsNullOrEmpty(owner?.VaultPinHash))
            return Results.Json(new { error = "Set a vault PIN before locking a note.", code = "pin_not_set" },
                statusCode: StatusCodes.Status409Conflict);
    }
    if (wasSecure && !wantsSecure && !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock the vault to take the lock off a note.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);

    // Tags: normalised (trimmed, de-duplicated) and capped — see TagPolicy.
    var tags = TagPolicy.Normalize(body.Tags);
    if (TagPolicy.Validate(tags, prior?.Tags.Count ?? 0) is { } badTags)
        return Results.BadRequest(new { error = badTags, code = "tags_invalid" });

    var note = new Note
    {
        Id = id,
        Title = body.Title ?? string.Empty,
        Tags = tags,
        Color = body.Color,
        Pinned = body.Pinned,
        Archived = body.Archived,
        // A locked note's body never rides the note list, so a save built from the
        // list (an older client's card pin/archive toggle) carries an empty body it
        // never saw — and writing that through erased the note. Only that exact
        // shape is caught: the open editor's autosave carries no unlock token
        // either, so any non-empty body must still land as written.
        Body = from is null && NoteWriteGuards.KeepsLockedBody(wasSecure, wantsSecure, body.Body, UnlockedNow(http, uid), prior is not null)
            ? prior!.Body
            : body.Body ?? string.Empty,
        Kind = string.Equals(body.Kind, "todo", StringComparison.OrdinalIgnoreCase) ? "todo" : "note",
        // Omitted `secure` keeps whatever the note already had — a client that
        // doesn't know about the flag must never silently unlock a secure note.
        Secure = wantsSecure,
        // Trash state belongs to /trash and /untrash, never to a content save. A
        // save used to rebuild the note without it, so an editor's last autosave
        // landing just after "Delete" (or an offline save replayed later) quietly
        // pulled the note back out of Trash — and re-dated it to the top.
        Trashed = prior?.Trashed ?? false,
        TrashedAt = prior?.TrashedAt,
        Updated = DateTime.UtcNow,
    };

    // The file is named after the note — its title, else its first line — and
    // follows it as that changes (see NoteFileNamer). Identity is the `id` in
    // the front matter, so a rename breaks nothing that points at the note.
    var desiredName = NoteFileNamer.DesiredBaseName(note);
    if (path is null)
    {
        var notesDir = vault.UserNotesDir(uid);
        Directory.CreateDirectory(notesDir);
        var fresh = NoteFileNamer.NewPath(notesDir, desiredName, id);
        path = PathGuard.ResolveAndVerify(notesDir, Path.GetFileName(fresh), loggerFactory.CreateLogger("PathGuard"));
    }

    // Locking a note someone has open live: save the room and close it for
    // good first, then lock exactly what the room saved.
    var closedRoom = prior is not null && note.Secure && !wasSecure && await collab.IsRoomActiveAsync(uid, id, ct);
    if (closedRoom) await collab.CloseAsync(uid, id, flush: true, ct);

    // A body change that names the version it was made against (If-Match — a
    // script or agent that read the note) to a note open live: merged into the
    // room, so nobody's typing is lost and the agent shows in its presence.
    // The room saves the body itself; this write then keeps it, like a live
    // editor's metadata save. (Outside the write lock: the room's save takes it.)
    var baseHash = from is null ? LiveAgentEdits.IfMatch(http.Request) : null;
    var mergedLive = false;
    var detailsOnly = http.Request.Headers.ContainsKey(CollabEndpoints.CollabClientHeader);
    var incoming = note.Body;
    var incomingTitle = note.Title;
    var liveOutcome = SaveOutcome.Saved;
    Note? beforeLive = null;
    if (from is not null && prior is not null && !closedRoom && !detailsOnly && incoming != from.Body
        && await collab.IsRoomActiveAsync(uid, id, ct))
    {
        await collab.FlushAsync(uid, id, ct);
        beforeLive = state.PathFor(uid, id) is { } openPath ? await storage.ReadAsync(openPath, ct) : null;
        var agent = await LiveAgentEdits.AgentAsync(user, http.RequestServices.GetRequiredService<AppDbContext>(), ct);
        var knownText = beforeLive?.Body ?? from.Body!;
        var (roomEdit, keptBoth) = NoteMerge.Merge(from.Body!, knownText, incoming);
        var settled = mergedLive = roomEdit == knownText;
        for (var attempt = 0; attempt < 3 && !settled; attempt++)
        {
            var outcome = await collab.AgentEditAsync(uid, id, CollabHash.Of(knownText), roomEdit, agent, ct);
            switch (outcome?.Kind)
            {
                case AgentEditOutcome.Applied:
                    settled = mergedLive = true;
                    liveOutcome = keptBoth || outcome.Conflicted ? SaveOutcome.KeptBoth
                        : outcome.Body != incoming ? SaveOutcome.Merged
                        : SaveOutcome.Saved;
                    break;
                case AgentEditOutcome.Stale:
                    knownText = outcome.Body ?? string.Empty;
                    var rebased = NoteMerge.Merge(from.Body!, knownText, incoming);
                    (roomEdit, keptBoth) = (rebased.Text, rebased.Conflicted);
                    settled = mergedLive = roomEdit == knownText;
                    break;
                case AgentEditOutcome.Gone:
                case AgentEditOutcome.NotLive:
                    settled = true;
                    break;
                default:
                    attempt = 3;
                    break;
            }
        }
        if (!settled)
            return Results.Json(new { error = "Live editing is unavailable right now.", code = "collab_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    if (baseHash is not null && prior is not null && !closedRoom && note.Body != prior.Body
        && await collab.IsRoomActiveAsync(uid, id, ct))
    {
        var agent = await LiveAgentEdits.AgentAsync(user, http.RequestServices.GetRequiredService<AppDbContext>(), ct);
        var outcome = await collab.AgentEditAsync(uid, id, baseHash, note.Body, agent, ct);
        switch (outcome?.Kind)
        {
            case AgentEditOutcome.Applied:
                mergedLive = true;
                // The room's save moved the note on: diff side effects against that.
                if (state.PathFor(uid, id) is { } livePath && state.TryGet(uid, livePath, out var saved) && saved is not null)
                    prior = saved;
                break;
            case AgentEditOutcome.Stale:
                return LiveAgentEdits.Stale(outcome.Body ?? string.Empty);
            case AgentEditOutcome.Gone:
                return Results.NotFound();
            case AgentEditOutcome.NotLive:
                break; // the room closed meanwhile: an ordinary (If-Match-checked) write
            default:
                return Results.Json(new { error = "Live editing is unavailable right now.", code = "collab_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // From here to the write, nothing else may write this note — a live room
    // saves its body in the background (see NoteWriteLocks).
    using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
    var seenBody = prior?.Body;
    if (state.PathFor(uid, id) is { } pathNow)
    {
        priorPath = path = pathNow;
        if (state.TryGet(uid, pathNow, out var priorNow) && priorNow is not null) prior = priorNow;
        if (prior is { Secure: true } && !wasSecure) note.Secure = true;
    }
    else
    {
        priorPath = null;
        if (from is not null) prior = null;
    }

    var saveOutcome = prior is null ? SaveOutcome.Restored : SaveOutcome.Saved;
    Note? replaced = null;
    if (prior is not null && File.Exists(path))
    {
        var onDisk = await storage.ReadAsync(path, ct);
        if (from is not null && onDisk is not null)
        {
            var merge = BaseMerge.Apply(note, from, onDisk, keepBody: detailsOnly || mergedLive);
            saveOutcome = mergedLive && liveOutcome != SaveOutcome.Saved ? liveOutcome : merge.Outcome;
            if (await CollabEndpoints.BodyWriteGuardAsync(collab, uid, id, onDisk.Body, note.Body, ct) is { } roomOpened)
                return roomOpened;
            if (!merge.Changed && saveOutcome == SaveOutcome.Saved) return Done(onDisk);
            prior = onDisk;
            replaced = beforeLive ?? onDisk;
        }
        // A live editor's metadata save (header) or any save that didn't touch
        // the body keeps the body as it is on disk right now — the freshest
        // copy, possibly just saved by the room — never a stale one.
        else if (onDisk is not null && (detailsOnly
                                   || note.Body == seenBody
                                   || closedRoom
                                   || mergedLive))
            note.Body = onDisk.Body;
        else if (baseHash is not null && onDisk is not null && CollabHash.Of(onDisk.Body) != baseHash)
            return onDisk.Secure && !UnlockedNow(http, uid) ? LiveAgentEdits.StaleLocked() : LiveAgentEdits.Stale(onDisk.Body);
        else if (await CollabEndpoints.BodyWriteGuardAsync(collab, uid, id, onDisk?.Body, note.Body, ct) is { } busy)
            return busy;
    }

    // Snapshot the prior on-disk revision before we overwrite it. Throttled for a
    // run of our own saves — but forced when that revision came from outside (or
    // the client says it is replacing one it never adopted), since nothing else
    // holds it once this write lands.
    var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
    var noteSnapDir = PathGuard.ResolveAndVerify(snapRoot, id, loggerFactory.CreateLogger("PathGuard"));
    var writer = user.FindFirstValue(LiveAgentEdits.KeyIdClaim) is { } keyId ? $"key:{keyId}" : user.FindFirstValue(Sessions.ClaimType) ?? string.Empty;
    var forceSnapshot = string.Equals(http.Request.Headers[SnapshotService.ForceHeader], "force", StringComparison.OrdinalIgnoreCase)
                        || snapshots.IsForeign(noteSnapDir, path)
                        || saveOutcome is SaveOutcome.Merged or SaveOutcome.KeptBoth
                        || (from is null && snapshots.SavedByAnother(noteSnapDir, writer));
    if (saveOutcome == SaveOutcome.KeptBoth && replaced is not null)
    {
        foreach (var (title, text, kind) in new[]
                 {
                     (replaced.Title, replaced.Body, SnapshotService.BeforeMerge),
                     (incomingTitle, incoming, SnapshotService.Offline),
                 })
        {
            var version = await snapshots.ArchiveAsync(noteSnapDir, new Note
            {
                Id = id, Title = title, Body = text, Tags = replaced.Tags, Color = replaced.Color, Pinned = replaced.Pinned,
                Archived = replaced.Archived, Kind = replaced.Kind, Secure = note.Secure, ExtraFrontmatter = replaced.ExtraFrontmatter,
            }, ct);
            snapshots.SetLabel(noteSnapDir, version, kind, int.Parse(uid));
        }
    }
    else if (priorPath is not null)
    {
        await snapshots.CaptureAsync(noteSnapDir, path, ct, force: forceSnapshot);
    }

    desiredName = NoteFileNamer.DesiredBaseName(note);

    if (priorPath is not null)
        path = NoteFileNamer.Move(uid, path, NoteFileNamer.TargetPath(path, desiredName, id),
            state, writeRing, loggerFactory.CreateLogger("NoteFileNamer"));

    writeRing.Mark(path); // log self-write before touching disk (loop prevention)
    if (priorPath is not null) await storage.WriteAsync(path, note, ct);
    else path = await NoteFileNamer.CreateAsync(vault.UserNotesDir(uid), desiredName, note, storage, writeRing, ct);
    snapshots.RememberSaved(noteSnapDir, path, writer);
    state.Upsert(uid, path, note);
    search.IndexNote(uid, note); // watcher skips our own write echo, so index here

    // Just locked: its history (including the version captured a moment ago)
    // and any saved live-editing state still hold it readable.
    if (note.Secure && !wasSecure && prior is not null) await sealer.SealHistoryAsync(uid, id, ct);

    archiver.Enqueue(uid, id, note.Body); // background-archive any new URLs in the body
    mediaJobs.EnqueueNewRefs(uid, prior?.Body, note.Body); // OCR / transcribe newly embedded attachments

    // Re-embed for semantic search — but never a secure note: its chunks would sit
    // in the vector cache as plaintext, outside the unlock gate.
    if (!note.Secure) embeddings.Enqueue(uid, id, note.Body);

    // Deliver any NEWLY added @mention to that user's inbox. Never from a secure
    // note: its body is withheld everywhere else, and a mention would carry a
    // block of it out to another account.
    if (!note.Secure)
        mentions.Enqueue(uid, user.Identity?.Name ?? uid, id, note.Body, prior?.Body);

    // Fire webhook events off the diff against the prior revision.
    if (prior is null)
        webhooks.Enqueue(uid, WebhookEvents.NoteCreated, WebhookPayload(WebhookEvents.NoteCreated, note));
    else
    {
        if (prior.Pinned != note.Pinned)
            webhooks.Enqueue(uid, WebhookEvents.PinToggled, WebhookPayload(WebhookEvents.PinToggled, note));
        if (note.Tags.Except(prior.Tags, StringComparer.OrdinalIgnoreCase).Any())
            webhooks.Enqueue(uid, WebhookEvents.TagAdded, WebhookPayload(WebhookEvents.TagAdded, note));
    }

    // Retitled: the owner's links to it by its old title follow it.
    if (prior is not null && !note.Secure)
        http.RequestServices.GetRequiredService<RenamePropagationService>().TitleChanged(uid, id, prior.Title, note.Title);

    hub.TellOthers(http, uid, prior is null ? "NoteCreated" : "NoteUpdated", NoteMetadata.From(note));
    return Done(note);

    IResult Done(Note saved)
    {
        if (!saved.Secure) http.Response.Headers.ETag = LiveAgentEdits.ETag(saved.Body);
        var shown = saved.Secure && saved.Body != (body.Body ?? string.Empty) && !UnlockedNow(http, uid) ? RedactSecure(saved) : saved;
        return from is null ? Results.Ok(shown) : Results.Ok(BaseMerge.Answer(shown, saveOutcome, json.Value.SerializerOptions));
    }
})
    .WithSummary("Save a note")
    .WithDescription("Writes the whole note. Send `base` (the title, tags, color, pinned, archived and body the edit started from) to have it merged with whatever was saved since: the answer then carries `outcome`: saved, merged, kept_both (the same part changed twice, both kept, both versions in History) or restored (the note had been deleted for good). Never send `base` for a locked note.");

// One note, read fresh from disk, with an ETag a later write can send back as
// If-Match (see LiveAgentEdits). A note open live has what's typed saved first,
// so the reader starts from the room's text.
notes.MapGet("/{id}", async (
    string id, ClaimsPrincipal user, HttpContext http, VaultState state, MarkdownStorageService storage,
    ICollabEngine collab, CancellationToken ct) =>
{
    var uid = Uid(user);
    if (state.PathFor(uid, id) is null) return Results.NotFound();
    if (await collab.IsRoomActiveAsync(uid, id, ct)) await collab.FlushAsync(uid, id, ct);
    var path = state.PathFor(uid, id);
    var note = path is null ? null : await storage.ReadAsync(path, ct);
    if (note is null) return Results.NotFound();
    if (!note.Secure) http.Response.Headers.ETag = LiveAgentEdits.ETag(note.Body);
    return Results.Ok(RedactSecure(note));
})
    .WithSummary("Get a note")
    .WithDescription("The note as on disk (a live room's typing saved first). The ETag names this body: send it as If-Match on PUT to have the edit merged into a live room rather than refused.");

notes.MapGet("/{id}/sections", (string id, ClaimsPrincipal user, VaultState state) =>
{
    var uid = Uid(user);
    if (state.PathFor(uid, id) is not { } path || !state.TryGet(uid, path, out var note) || note is null)
        return Results.NotFound();
    if (note.Secure) return Results.Json(new { error = "Unlock required.", code = "locked" }, statusCode: StatusCodes.Status401Unauthorized);
    return Results.Ok(NoteSections.Outline(note.Body));
})
    .WithSummary("List a note's sections")
    .WithDescription("The note's headings in order (text, level, and occurrence among equal headings) — the names PATCH /sections ops address.");

// Edit by heading instead of rewriting the body — see NoteSections. Applied to
// the latest text (a live room's typing saved first), so it needs no If-Match;
// open live, it is merged into the room like any agent edit.
notes.MapPatch("/{id}/sections", async (
    string id, SectionPatch body, ClaimsPrincipal user, HttpContext http, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search, SnapshotService snapshots,
    WebArchiverService archiver, MediaJobQueue mediaJobs, EmbeddingService embeddings, MentionDeliveryService mentions,
    AppDbContext db, IHubContext<NotesHub> hub, ICollabEngine collab, NoteWriteLocks writeLocks,
    VaultObserverOptions vault, IConfiguration config, IHostEnvironment env, ILoggerFactory lf, CancellationToken ct) =>
{
    var uid = Uid(user);
    if (!PathGuard.IsValidNoteId(id)) return Results.NotFound();
    if (JournalPaths.IsJournalId(id)) return JournalGuards.NotHere();
    var ops = body.Ops ?? [];

    IResult Done(Note note)
    {
        http.Response.Headers.ETag = LiveAgentEdits.ETag(note.Body);
        return Results.Ok(note);
    }

    // A save landing between our read and our write sends us round again.
    for (var attempt = 0; attempt < 3; attempt++)
    {
        var live = await collab.IsRoomActiveAsync(uid, id, ct);
        if (live) await collab.FlushAsync(uid, id, ct);
        var path = state.PathFor(uid, id);
        var current = path is null ? null : await storage.ReadAsync(path, ct);
        if (current is null || current.Trashed) return Results.NotFound();
        if (current.Secure)
            return Results.Json(new { error = "Unlock required.", code = "locked" }, statusCode: StatusCodes.Status401Unauthorized);

        var (patched, error) = NoteSections.Apply(current.Body, ops);
        if (error is not null) return Results.UnprocessableEntity(new { error, code = "section_patch_invalid" });
        if (patched == current.Body) return Done(current);
        var baseHash = CollabHash.Of(current.Body);

        if (live)
        {
            var outcome = await collab.AgentEditAsync(uid, id, baseHash, patched!, await LiveAgentEdits.AgentAsync(user, db, ct), ct);
            switch (outcome?.Kind)
            {
                case AgentEditOutcome.Applied:
                    return state.PathFor(uid, id) is { } livePath && state.TryGet(uid, livePath, out var saved) && saved is not null
                        ? Done(saved)
                        : Results.NotFound();
                case AgentEditOutcome.Stale:
                    continue;
                case AgentEditOutcome.Gone:
                    return Results.NotFound();
                case AgentEditOutcome.NotLive:
                    break;
                default:
                    return Results.Json(new { error = "Live editing is unavailable right now.", code = "collab_unavailable" },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }

        var writer = new NoteBodyWriter(state, storage, writeRing, search, snapshots, config, env, hub,
            collab, writeLocks, vault, lf);
        var (written, refusal) = await writer.ChangeAsync(uid, id, note =>
            CollabHash.Of(note.Body) == baseHash ? new NoteEdit(patched) : NoteEdit.Refuse(LiveAgentEdits.Stale(note.Body)),
            LiveRoomPolicy.Refuse, ct);
        // Moved on (412) or a room opened (409 collab_active): start over.
        if (refusal is IStatusCodeHttpResult { StatusCode: 409 or 412 }) continue;
        if (refusal is not null) return refusal;
        if (written is null) return Results.NotFound();

        archiver.Enqueue(uid, id, written.Body);
        mediaJobs.EnqueueNewRefs(uid, current.Body, written.Body);
        embeddings.Enqueue(uid, id, written.Body);
        mentions.Enqueue(uid, user.Identity?.Name ?? uid, id, written.Body, current.Body);
        return Done(written);
    }
    return Results.Json(new { error = "The note kept changing. Try again.", code = "busy" },
        statusCode: StatusCodes.Status409Conflict);
})
    .WithSummary("Edit a note by its sections")
    .WithDescription("Ops (replace, append, prepend, insertAfter, insertBefore, delete) addressed by heading, applied in order. Merged into a live room when the note is open; 422 when a heading is missing or ambiguous.");

notes.MapDelete("/{id}", async (
    string id,
    ClaimsPrincipal user,
    VaultState state,
    WriteRing writeRing,
    SearchIndexService search,
    EmbeddingService embeddings,
    ICollabEngine collab,
    NoteWriteLocks writeLocks,
    CollabStateStore collabStates,
    IHubContext<NotesHub> hub,
    HttpContext http,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    if (state.PathFor(uid, id) is null) return Results.NotFound();

    // Anyone still in the note's live room is sent away; nothing is saved.
    await collab.CloseAsync(uid, id, flush: false, ct);
    using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
    if (state.PathFor(uid, id) is not { } path) return Results.NotFound();
    collabStates.Delete(uid, id);

    writeRing.Mark(path); // watcher ignores the delete echo
    if (File.Exists(path)) File.Delete(path);
    state.Remove(uid, path);
    search.RemoveNote(uid, id); // watcher skips the echo, so drop from the index here
    await embeddings.RemoveNoteAsync(uid, id, ct); // and drop its vectors

    hub.TellOthers(http, uid, "NoteDeleted", new { id });
    return Results.NoContent();
});

// ── Soft-delete (trash / restore) ───────────────────────────────────────────────
// Trash flips the frontmatter flag + stamps TrashedAt; the note stays on disk
// (recoverable) until the retention sweep purges it. DELETE above is the permanent
// purge. Restore clears the flag and re-indexes the note.
notes.MapPost("/{id}/trash", async (
    string id, ClaimsPrincipal user, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    EmbeddingService embeddings, ICollabEngine collab, NoteWriteLocks writeLocks,
    IHubContext<NotesHub> hub, HttpContext http, CancellationToken ct) =>
{
    var uid = Uid(user);
    var path = state.PathFor(uid, id);
    if (path is null || !state.TryGet(uid, path, out var note) || note is null) return Results.NotFound();

    // A live room saves what everyone typed, then closes: nothing is lost.
    await collab.CloseAsync(uid, id, flush: true, ct);
    using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
    path = state.PathFor(uid, id);
    if (path is null) return Results.NotFound();
    note = await storage.ReadAsync(path, ct) ?? note;

    note.Trashed = true;
    note.TrashedAt = DateTime.UtcNow;
    writeRing.Mark(path);
    await storage.WriteAsync(path, note, ct);
    state.Upsert(uid, path, note);
    search.RemoveNote(uid, id); // hidden from search while trashed
    await embeddings.RemoveNoteAsync(uid, id, ct); // and from semantic search + RAG
    hub.TellOthers(http, uid, "NoteUpdated", NoteMetadata.From(note));
    return Results.NoContent();
});

notes.MapPost("/{id}/untrash", async (
    string id, ClaimsPrincipal user, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    EmbeddingService embeddings, NoteWriteLocks writeLocks,
    IHubContext<NotesHub> hub, HttpContext http, CancellationToken ct) =>
{
    var uid = Uid(user);
    var path = state.PathFor(uid, id);
    if (path is null || !state.TryGet(uid, path, out var note) || note is null) return Results.NotFound();
    using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
    path = state.PathFor(uid, id);
    if (path is null) return Results.NotFound();
    note = await storage.ReadAsync(path, ct) ?? note;

    note.Trashed = false;
    note.TrashedAt = null;
    writeRing.Mark(path);
    await storage.WriteAsync(path, note, ct);
    state.Upsert(uid, path, note);
    search.IndexNote(uid, note);
    // Restore semantic coverage too — the vectors were dropped when it was trashed.
    if (!note.Secure) embeddings.Enqueue(uid, id, note.Body);
    hub.TellOthers(http, uid, "NoteUpdated", NoteMetadata.From(note));
    return Results.NoContent();
});

// ── Bulk flags (multi-select) ─────────────────────────────────────────────────────
// One request for a selection: pin/unpin, archive/unarchive, trash/untrash. Only
// the flag moves — the body is never sent or rewritten, so a locked note in the
// selection is as safe as any other. Every id gets its own verdict, and one bad
// id never sinks the rest: "changed", "unchanged" (already in that state) or
// "notFound" (not the caller's, or gone).
notes.MapPost("/bulk", async (
    BulkNoteAction body, ClaimsPrincipal user, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    EmbeddingService embeddings, WebhookDispatcherService webhooks,
    IHubContext<NotesHub> hub, ICollabEngine collab, CollabStateStore collabStates, NoteWriteLocks writeLocks,
    CancellationToken ct) =>
{
    var action = body.Action?.Trim().ToLowerInvariant();
    if (action is not ("pin" or "unpin" or "archive" or "unarchive" or "trash" or "untrash" or "delete"))
        return Results.BadRequest(new { error = "action must be pin, unpin, archive, unarchive, trash, untrash or delete." });
    var ids = (body.Ids ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
    if (ids.Count == 0) return Results.BadRequest(new { error = "No notes selected." });
    if (ids.Count > BulkNoteAction.MaxIds)
        return Results.BadRequest(new { error = $"Select at most {BulkNoteAction.MaxIds} notes at a time." });

    var uid = Uid(user);
    var results = new List<object>(ids.Count);
    var changed = 0;
    foreach (var id in ids)
    {
        var path = state.PathFor(uid, id);
        if (path is null || !state.TryGet(uid, path, out var note) || note is null)
        {
            results.Add(new { id, status = "notFound" });
            continue;
        }
        if (JournalPaths.IsJournal(note))
        {
            results.Add(new { id, status = "journalEntry" });
            continue;
        }

        // Permanent delete empties Trash, and only Trash: a note that isn't in it
        // is refused ("notTrashed"), so no selection mistake can skip the
        // recoverable step.
        if (action == "delete")
        {
            if (!note.Trashed)
            {
                results.Add(new { id, status = "notTrashed" });
                continue;
            }
            await collab.CloseAsync(uid, id, flush: false, ct);
            using var deleteLock = await writeLocks.AcquireAsync(uid, id, ct);
            path = state.PathFor(uid, id);
            if (path is null || !state.TryGet(uid, path, out var now) || now is not { Trashed: true })
            {
                results.Add(new { id, status = path is null ? "notFound" : "notTrashed" });
                continue;
            }
            collabStates.Delete(uid, id);
            writeRing.Mark(path);
            if (File.Exists(path)) File.Delete(path);
            state.Remove(uid, path);
            search.RemoveNote(uid, id);
            await embeddings.RemoveNoteAsync(uid, id, ct);
            await hub.Clients.User(uid).SendAsync("NoteDeleted", new { id }, ct);
            results.Add(new { id, status = "changed" });
            changed++;
            continue;
        }

        // Trashing closes any live room after it saves; every flag write then
        // re-reads the body under the note's write lock (see NoteWriteLocks).
        if (action == "trash") await collab.CloseAsync(uid, id, flush: true, ct);
        using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
        path = state.PathFor(uid, id);
        if (path is null)
        {
            results.Add(new { id, status = "notFound" });
            continue;
        }
        note = await storage.ReadAsync(path, ct) ?? note;

        var before = (note.Pinned, note.Archived, note.Trashed);
        switch (action)
        {
            case "pin": note.Pinned = true; break;
            case "unpin": note.Pinned = false; break;
            case "archive": note.Archived = true; break;
            case "unarchive": note.Archived = false; break;
            case "trash": note.Trashed = true; note.TrashedAt ??= DateTime.UtcNow; break;
            case "untrash": note.Trashed = false; note.TrashedAt = null; break;
        }
        if (before == (note.Pinned, note.Archived, note.Trashed))
        {
            results.Add(new { id, status = "unchanged" });
            continue;
        }

        writeRing.Mark(path);
        await storage.WriteAsync(path, note, ct);
        note.Updated = File.GetLastWriteTimeUtc(path);
        state.Upsert(uid, path, note);
        if (action == "trash")
        {
            search.RemoveNote(uid, id);
            await embeddings.RemoveNoteAsync(uid, id, ct);
        }
        else
        {
            search.IndexNote(uid, note);
            if (action == "untrash" && !note.Secure) embeddings.Enqueue(uid, id, note.Body);
        }
        if (before.Pinned != note.Pinned)
            webhooks.Enqueue(uid, WebhookEvents.PinToggled, WebhookPayload(WebhookEvents.PinToggled, note));
        await hub.Clients.User(uid).SendAsync("NoteUpdated", NoteMetadata.From(note), ct);

        results.Add(new { id, status = "changed" });
        changed++;
    }

    return Results.Ok(new { changed, results });
})
.WithSummary("Pin, archive or trash many notes at once");

// ── Backlinks (ghost cards) ──────────────────────────────────────────────────────
// Notes that link to this one via a `[[Title]]` wikilink. Detection runs against
// the in-memory vault (the authority) by literal substring — Lucene's analyzer
// strips the `[[ ]]` brackets, so an exact wikilink match isn't reliable there; the
// highlighter still builds the ~150-char snippet around the title mention.
// ── Inbox (Phase 15.2) ────────────────────────────────────────────────────────
// Blocks other people have pinged the caller with. Entries are resolved
// server-side so the client never fans out one request per reference, and each
// resolution re-checks the grant.
var inbox = app.MapGroup("/api/inbox").RequireAuthorization().WithTags("Inbox");

inbox.MapGet("/", async (ClaimsPrincipal user, VaultState state, AppDbContext db, CancellationToken ct) =>
{
    if (!int.TryParse(Uid(user), out var callerId)) return Results.Unauthorized();

    var grants = await db.BlockGrants
        .Where(g => g.GranteeUserId == callerId && g.DismissedUtc == null)
        .OrderByDescending(g => g.CreatedUtc)
        .ToListAsync(ct);

    // Access is to the whole note or nothing: a mention is a notification, and
    // what the recipient may see of it is exactly what a Share of that note
    // allows. No share → who and when only, plus a way to ask for access.
    var shareRows = await db.Shares
        .Live(DateTime.UtcNow)
        .Where(s => s.GranteeUserId == callerId && s.Kind == "user")
        .Select(s => new { s.Id, s.OwnerId, s.NoteId, s.Access })
        .ToListAsync(ct);
    var sharesByNote = shareRows.ToDictionary(s => (s.OwnerId, s.NoteId));
    var pendingRequests = (await db.AccessRequests
            .Where(r => r.RequesterUserId == callerId && r.Status == "pending")
            .Select(r => new { r.OwnerId, r.NoteId })
            .ToListAsync(ct))
        .Select(r => (r.OwnerId, r.NoteId)).ToHashSet();

    var entries = grants.Select(g =>
    {
        sharesByNote.TryGetValue((g.SourceOwnerId, g.SourceNoteId), out var share);
        var ownerUid = g.SourceOwnerId.ToString();
        var ownerPath = state.PathFor(ownerUid, g.SourceNoteId);
        Note? source = null;
        if (ownerPath is not null) state.TryGet(ownerUid, ownerPath, out source);
        // A deleted source, or one that has since been locked, resolves to null —
        // the UI shows a "no longer available" chip rather than an error.
        //
        // An anchored grant is found by its `^id`; one delivered from a block that
        // never had an anchor is found by the line's own text. Both re-read the
        // author's live note on every request, so neither can serve a block the
        // author has since reworded or removed.
        var available = source is not null && !source.Secure && !source.Trashed;
        var visible = available && share is not null;
        var text = !visible
            ? null
            : g.BlockId.Length > 0
                ? BlockResolver.Resolve(source!.Body, g.BlockId)
                : BlockResolver.ResolveLine(source!.Body, g.BlockText);
        return new
        {
            g.Id,
            noteId = g.SourceNoteId,
            g.BlockId,
            from = g.SourceUsername,
            receivedUtc = g.CreatedUtc,
            title = visible ? source!.Title : null,
            text,
            readUtc = g.ReadUtc,
            available,
            shareId = share?.Id,
            access = share?.Access,
            requestPending = pendingRequests.Contains((g.SourceOwnerId, g.SourceNoteId)),
        };
    });

    return Results.Ok(entries);
})
    .WithSummary("List inbox entries")
    .WithDescription("Each entry is one anchored block another user pinged you with, already resolved.");

inbox.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (!int.TryParse(Uid(user), out var callerId)) return Results.Unauthorized();
    // Dismissal is the recipient's own act; it never touches the sender's note.
    var grant = await db.BlockGrants.FirstOrDefaultAsync(
        g => g.Id == id && g.GranteeUserId == callerId, ct);
    if (grant is null) return Results.NotFound();
    grant.DismissedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
    .WithSummary("Dismiss an inbox entry");

// Mark every outstanding entry read. Called when the recipient opens /inbox —
// the badge counts unread entries, and having looked at the list is what "read"
// means here. Scoped to the caller's own grants; reading never revokes anything.
inbox.MapPost("/read", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (!int.TryParse(Uid(user), out var callerId)) return Results.Unauthorized();
    var now = DateTime.UtcNow;
    var marked = await db.BlockGrants
        .Where(g => g.GranteeUserId == callerId && g.DismissedUtc == null && g.ReadUtc == null)
        .ExecuteUpdateAsync(s => s.SetProperty(g => g.ReadUtc, now), ct);
    return Results.Ok(new { marked });
})
    .WithSummary("Mark all inbox entries read");

// ── Block transclusion (Phase 15.1) ───────────────────────────────────────────
// The editor stamps a hidden `^id` anchor onto each block at save time; these
// routes serve ONE anchored block so a note can embed a fragment of another
// (`![[Note#^id]]`) without the reader gaining access to the rest of it.
notes.MapGet("/{id}/blocks", (string id, ClaimsPrincipal user, VaultState state) =>
{
    if (!PathGuard.IsValidNoteId(id)) return Results.NotFound();
    var uid = Uid(user);
    var path = state.PathFor(uid, id);
    if (path is null || !state.TryGet(uid, path, out var note) || note is null) return Results.NotFound();
    // A secure note's body is withheld until a WebAuthn unlock; its anchors are
    // part of that body, so listing them here would leak the note's structure.
    if (note.Secure) return Results.Forbid();

    return Results.Ok(BlockResolver.Anchors(note.Body)
        .Select(a => new { blockId = a.BlockId, text = a.Text, line = a.Line }));
})
    .WithSummary("List a note's block anchors")
    .WithDescription("Every `^id` anchor in the note, in document order, for building a block reference.");

notes.MapGet("/{id}/blocks/{blockId}", async (
    string id, string blockId, ClaimsPrincipal user, VaultState state, AppDbContext db, CancellationToken ct) =>
{
    if (!PathGuard.IsValidNoteId(id) || !BlockResolver.IsValidBlockId(blockId)) return Results.NotFound();
    var uid = Uid(user);
    var path = state.PathFor(uid, id);

    // Not in the caller's own vault: the only other way in is a BlockGrant, which
    // an @mention created for exactly this block. It authorises this block and
    // nothing else — not the note, not its neighbours.
    if (path is null && int.TryParse(uid, out var callerId))
    {
        var grant = await db.BlockGrants.FirstOrDefaultAsync(
            g => g.GranteeUserId == callerId && g.SourceNoteId == id
                 && g.BlockId == blockId && g.DismissedUtc == null, ct);
        // A mention alone no longer opens any of the note — access is the whole
        // note (a Share) or nothing.
        if (grant is not null && !await db.Shares.Live(DateTime.UtcNow).AnyAsync(
                s => s.OwnerId == grant.SourceOwnerId && s.NoteId == id
                     && s.Kind == "user" && s.GranteeUserId == callerId, ct))
            grant = null;
        if (grant is not null)
        {
            var ownerUid = grant.SourceOwnerId.ToString();
            var ownerPath = state.PathFor(ownerUid, id);
            if (ownerPath is null || !state.TryGet(ownerUid, ownerPath, out var owned) || owned is null)
                return Results.NotFound();
            if (owned.Secure) return Results.Forbid();
            var granted = BlockResolver.Resolve(owned.Body, blockId);
            if (granted is null) return Results.NotFound();
            return Results.Ok(new { noteId = id, blockId, text = granted, title = owned.Title, via = "grant" });
        }
    }

    // 404 rather than 403 for a missing note: a distinct status would confirm
    // that some other tenant owns that id.
    if (path is null || !state.TryGet(uid, path, out var note) || note is null) return Results.NotFound();
    // Transclusion must not become a bypass of the secure-note gate (17.2):
    // resolving a block IS a body read.
    if (note.Secure) return Results.Forbid();

    // `![[Todo#^checklist]]`: the whole checklist of a to-do (see Checklist) — a list has no
    // anchor of its own, and this id is one the editor never makes. A real anchor of that name wins.
    var text = BlockResolver.Resolve(note.Body, blockId)
        ?? (blockId == Checklist.BlockId && note.Kind == "todo" && !note.Trashed ? Checklist.Render(note.Body) : null);
    if (text is null) return Results.NotFound();

    return Results.Ok(new { noteId = id, blockId, text, title = note.Title });
})
    .WithSummary("Resolve one anchored block")
    .WithDescription("Returns only the anchored block's text — never the surrounding note body.");

notes.MapGet("/{id}/backlinks", (string id, ClaimsPrincipal user, VaultState state, SearchIndexService search, JournalSettings journalPrefs) =>
{
    var uid = Uid(user);
    var journalHidden = IsApiKey(user) || !journalPrefs.IsEnabled(uid);
    var path = state.PathFor(uid, id);
    if (path is null || !state.TryGet(uid, path, out var target) || target is null) return Results.NotFound();

    var title = target.Title;
    if (string.IsNullOrWhiteSpace(title)) return Results.Ok(Array.Empty<object>());

    var needle = $"[[{title}]]";
    var results = state.SnapshotAll(uid)
        // A secure note is left out entirely: even its title next to a snippet of
        // this note would confirm what it links to.
        .Where(n => !n.Trashed && !n.Secure && n.Id != id && !string.IsNullOrEmpty(n.Body)
                    && !(journalHidden && JournalPaths.IsJournal(n))
                    && n.Body.Contains(needle, StringComparison.OrdinalIgnoreCase))
        .Select(n => new
        {
            noteId = n.Id,
            title = n.Title,
            snippet = search.BuildSnippet(title, n.Body),
            color = n.Color,
            kind = n.Kind,
        })
        .ToList();

    return Results.Ok(results);
})
    .WithSummary("List backlinks")
    .WithDescription("Notes that reference this note through a [[Title]] wikilink, each with a highlighted snippet.");

// ── Tags (the /api/categories routes) ─────────────────────────────────────────────
// The path keeps its original name so existing clients and scripts keep working;
// everywhere a person reads it, it is a tag. A registered tag is a curated note tag. The notes' own `tags` frontmatter is the
// authority for membership; the registry (.papyra/categories.json) only adds a
// colour and lets an empty category exist before any note uses it. GET unions the
// registry with every tag live on the user's notes, attaching a count to each.
var categories = app.MapGroup("/api/categories").RequireAuthorization().WithTags("Categories");

categories.MapGet("/", (ClaimsPrincipal user, VaultState state, CategoryStore store) =>
{
    var uid = Uid(user);
    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var note in state.SnapshotDesk(uid).Where(n => !n.Trashed))
        foreach (var tag in note.Tags)
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            counts[tag] = counts.GetValueOrDefault(tag) + 1;
            display.TryAdd(tag, tag);
        }

    var colors = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    foreach (var c in store.Read(uid))
    {
        display.TryAdd(c.Name, c.Name);
        colors[c.Name] = c.Color;
    }

    var result = display.Values
        .Select(name => new
        {
            name,
            color = colors.GetValueOrDefault(name),
            count = counts.GetValueOrDefault(name),
        })
        .OrderByDescending(c => c.count)
        .ThenBy(c => c.name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    return Results.Ok(result);
});

categories.MapPost("/", (CategoryWrite body, ClaimsPrincipal user, CategoryStore store) =>
{
    var name = body.Name?.Trim();
    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest(new { error = "Tag name is required." });
    if (name.Length > TagPolicy.MaxTagLength)
        return Results.BadRequest(new { error = $"A tag can be at most {TagPolicy.MaxTagLength} characters." });
    store.Upsert(Uid(user), name, string.IsNullOrWhiteSpace(body.Color) ? null : body.Color);
    return Results.Ok(new { name, color = body.Color });
});

// Delete a tag. Removing it from the registry alone left it on every note that
// carried it, so it reappeared at once — "delete" did nothing anyone could see.
// With ?fromNotes=true the tag is also taken off each of the caller's notes
// (snapshotted first, like any edit, so it can be recovered from history).
categories.MapDelete("/{name}", async (
    string name, bool? fromNotes, ClaimsPrincipal user, CategoryStore store, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search, SnapshotService snapshots, NoteWriteLocks writeLocks,
    IHubContext<NotesHub> hub, IConfiguration config, IHostEnvironment env, ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    store.Remove(uid, name);
    var updated = 0;
    if (fromNotes == true)
    {
        var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
        var logger = loggerFactory.CreateLogger("PathGuard");
        foreach (var tagged in state.SnapshotAll(uid).Where(n => n.Tags.Any(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase))))
        {
            using var writeLock = await writeLocks.AcquireAsync(uid, tagged.Id, ct);
            var path = state.PathFor(uid, tagged.Id);
            if (path is null || await storage.ReadAsync(path, ct) is not { } note || note.Id != tagged.Id) continue;
            await snapshots.CaptureAsync(PathGuard.ResolveAndVerify(snapRoot, note.Id, logger), path, ct);
            note.Tags = note.Tags.Where(t => !string.Equals(t, name, StringComparison.OrdinalIgnoreCase)).ToList();
            note.Updated = DateTime.UtcNow;
            writeRing.Mark(path);
            await storage.WriteAsync(path, note, ct);
            state.Upsert(uid, path, note);
            search.IndexNote(uid, note);
            await hub.Clients.User(uid).SendAsync("NoteUpdated", NoteMetadata.From(note), ct);
            updated++;
        }
    }
    return Results.Ok(new { removed = name, notesUpdated = updated });
});

// ── API keys (personal access tokens) ────────────────────────────────────────────
// The raw token is returned exactly once at creation; only its SHA-256 hash is
// stored. Use it as `Authorization: Bearer <token>` (see the bearer middleware).
var keys = app.MapGroup("/api/keys").RequireAuthorization().WithTags("API Keys");

keys.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    return Results.Ok(await db.ApiKeys
        .Where(k => k.UserId == uid)
        .OrderByDescending(k => k.CreatedUtc)
        .Select(k => new { k.Id, k.Name, k.Prefix, k.CreatedUtc, k.LastUsedUtc, k.Scope })
        .ToListAsync(ct));
});

keys.MapPost("/", async (
    ApiKeyWrite body, ClaimsPrincipal user, AppDbContext db, EmailSender email, HttpContext http,
    StepUpService stepUp, LoginThrottle throttle, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var name = string.IsNullOrWhiteSpace(body.Name) ? "Untitled key" : body.Name.Trim();
    if (await ConfirmKeyOwnerAsync(uid, body.Code, db, stepUp, throttle, ct) is { } refused) return refused;

    var (key, token) = await IssueApiKeyAsync(uid, name, ApiKeyScopes.Normalize(body.Scope), db, email, http, ct);

    // token is shown to the caller this once, never persisted in the clear.
    return Results.Ok(new { key.Id, key.Name, key.Prefix, key.CreatedUtc, key.Scope, token });
})
    .WithSummary("Create API key")
    .WithDescription("Generates a personal access token. The raw token is returned once — store it; only its hash is kept.");

keys.MapPost("/pair", async (
    ClipPairWrite body, ClaimsPrincipal user, AppDbContext db, EmailSender email, HttpContext http,
    StepUpService stepUp, LoginThrottle throttle, ClipPairingStore pairing, CancellationToken ct) =>
{
    if (user.Identity?.AuthenticationType == "ApiKey")
        return Results.Json(new { error = "Connecting an extension takes a signed-in person.", code = "key_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
    var challenge = body.Challenge?.Trim();
    if (!ClipPairingStore.IsChallenge(challenge) || pairing.Has(challenge!))
        return Results.UnprocessableEntity(new { error = "That connection link isn’t valid. Start again from the extension.", code = "invalid" });

    var uid = int.Parse(Uid(user));
    if (await ConfirmKeyOwnerAsync(uid, body.Code, db, stepUp, throttle, ct) is { } refused) return refused;

    var name = string.IsNullOrWhiteSpace(body.Name) ? "Web clipper" : body.Name.Trim();
    if (name.Length > 60) name = name[..60];
    var (key, token) = await IssueApiKeyAsync(uid, name, ApiKeyScopes.Capture, db, email, http, ct);
    if (!pairing.Put(challenge!, uid, token))
    {
        db.ApiKeys.Remove(key);
        await db.SaveChangesAsync(ct);
        return Results.Json(new { error = "Too many extensions are connecting. Try again in a few minutes.", code = "busy" }, statusCode: StatusCodes.Status429TooManyRequests);
    }
    return Results.Ok(new { key.Id, key.Name });
})
    .WithSummary("Allow a web clipper to connect")
    .WithDescription("{ challenge, name?, code }: makes a save-only key for the extension that holds the matching secret. The key itself is only ever handed to that extension.");

app.MapPost("/api/clip/pair", (ClipClaimWrite body, ClipPairingStore pairing) =>
{
    if (body.Verifier is not { Length: >= 32 and <= 200 } verifier)
        return Results.UnprocessableEntity(new { error = "Say which connection.", code = "invalid" });
    return pairing.Take(verifier) is { } token
        ? Results.Ok(new { status = "ok", token = (string?)token })
        : Results.Ok(new { status = "pending", token = (string?)null });
})
    .AllowAnonymous()
    .RequireRateLimiting(ClipPairRateLimit)
    .WithTags("Clip")
    .WithSummary("Collect a web clipper's key")
    .WithDescription("{ verifier }: answers with the key once the signed-in owner has allowed it, and only once.");

async Task<IResult?> ConfirmKeyOwnerAsync(int uid, string? code, AppDbContext db, StepUpService stepUp, LoginThrottle throttle, CancellationToken ct)
{
    // A key reads and writes everything, for as long as it lives: confirm it's you.
    var me = await db.Users.FindAsync([uid], ct);
    if (me is null) return Results.NotFound();
    var throttleKey = $"apikey:{uid}";
    if (throttle.IsLockedOut(throttleKey))
        return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: StatusCodes.Status429TooManyRequests);
    if (!await stepUp.VerifyAsync(db, me, code, ct))
    {
        throttle.RecordFailure(throttleKey);
        return Results.Json(new { error = "That code didn’t match. Try the newest one.", field = "code" }, statusCode: StatusCodes.Status401Unauthorized);
    }
    return null;
}

async Task<(ApiKey Key, string Token)> IssueApiKeyAsync(
    int uid, string name, string scope, AppDbContext db, EmailSender email, HttpContext http, CancellationToken ct)
{
    // 32 bytes of entropy → high enough that a plain SHA-256 (no per-row bcrypt) is
    // a safe, fast lookup key.
    var raw = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    var secret = Convert.ToBase64String(raw).Replace("+", "").Replace("/", "").Replace("=", "");
    // A journal key's token announces itself, so a pasted one is recognisable.
    var token = scope switch
    {
        ApiKeyScopes.Journal => $"{ApiKeyScopes.JournalTokenPrefix}_{secret}",
        ApiKeyScopes.Capture => $"{ApiKeyScopes.CaptureTokenPrefix}_{secret}",
        _ => $"papyra_{secret}",
    };
    var prefix = token[..14];

    var key = new ApiKey
    {
        UserId = uid,
        Name = name,
        Prefix = prefix,
        TokenHash = Sha256Hex(ApiKeyScopes.HashedForm(token)),
        CreatedUtc = DateTime.UtcNow,
        Scope = scope,
    };
    db.ApiKeys.Add(key);
    await db.SaveChangesAsync(ct);

    if (await db.Users.FindAsync([uid], ct) is { } owner)
        email.NotifyInBackground(owner, NotificationCatalog.ApiKeyCreated,
            "A new API key was created on your Papyra account",
            (scope switch
            {
                ApiKeyScopes.Journal => "A key that can read and append to your journal from scripts and other apps was just created.\n\n",
                ApiKeyScopes.Capture => "A key that can save new clips into your notes, and nothing else, was just created.\n\n",
                _ => "A key that can read and change your notes from scripts and other apps was just created.\n\n",
            })
            + "If that wasn't you, delete it under Settings → API Keys and change your password.",
            [new("Key name", name), new("Reach", scope switch { ApiKeyScopes.Journal => "Journal only", ApiKeyScopes.Capture => "Save clips only", _ => "Notes" }), new("Starts with", prefix), .. RequestDetails(owner, http)]);
    return (key, token);
}

keys.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var key = await db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == uid, ct);
    if (key is null) return Results.NotFound();
    db.ApiKeys.Remove(key);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

keys.MapPut("/{id:int}", async (int id, RenameRequest body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var key = await db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == uid, ct);
    if (key is null) return Results.NotFound();
    if (RenameProblem(body.Name) is { } bad) return Results.BadRequest(new { error = bad, field = "name" });
    key.Name = string.IsNullOrWhiteSpace(body.Name) ? "Untitled key" : body.Name.Trim();
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { key.Id, key.Name });
});

// ── Smart collections (saved searches) ────────────────────────────────────────────
// A collection is a named AND/OR rule set evaluated live against the vault. Notes are
// never moved — they stay on the main feed; a collection is just a view.
// Rules arrive as camelCase JSON from the rule builder.
var JsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var collections = app.MapGroup("/api/collections").RequireAuthorization().WithTags("Collections");

collections.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    return Results.Ok(await db.SmartCollections
        .Where(c => c.UserId == uid)
        .OrderBy(c => c.Name)
        .Select(c => new { c.Id, c.Name, c.RulesJson, c.CreatedUtc })
        .ToListAsync(ct));
});

// Validate the rules round-trip before persisting so a collection can't be saved broken.
// Null when the write is good; otherwise the 400 to send back.
IResult? CollectionWriteError(SmartCollectionWrite body)
{
    if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "Name is required." });
    SmartRules? rules;
    try { rules = JsonSerializer.Deserialize<SmartRules>(body.RulesJson ?? "", JsonOpts); }
    catch (JsonException) { return Results.BadRequest(new { error = "rulesJson is not valid JSON." }); }
    if (rules?.Conditions is null || rules.Conditions.Count == 0)
        return Results.BadRequest(new { error = "At least one condition is required." });
    return null;
}

collections.MapPost("/", async (SmartCollectionWrite body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (CollectionWriteError(body) is { } bad) return bad;

    var collection = new SmartCollection
    {
        UserId = int.Parse(Uid(user)),
        Name = body.Name!.Trim(),
        RulesJson = body.RulesJson!,
        CreatedUtc = DateTime.UtcNow,
    };
    db.SmartCollections.Add(collection);
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { collection.Id, collection.Name, collection.RulesJson, collection.CreatedUtc });
});

// Rename it or change its rules — the id (and so any ?collection= link) stays.
collections.MapPut("/{id:int}", async (int id, SmartCollectionWrite body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (CollectionWriteError(body) is { } bad) return bad;

    var uid = int.Parse(Uid(user));
    var collection = await db.SmartCollections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (collection is null) return Results.NotFound();
    collection.Name = body.Name!.Trim();
    collection.RulesJson = body.RulesJson!;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { collection.Id, collection.Name, collection.RulesJson, collection.CreatedUtc });
});

collections.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var collection = await db.SmartCollections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (collection is null) return Results.NotFound();
    db.SmartCollections.Remove(collection);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

// Run a saved collection: evaluate its rules over the live vault.
collections.MapGet("/{id:int}/notes", async (
    int id, ClaimsPrincipal user, AppDbContext db, VaultState state, CancellationToken ct) =>
{
    var uid = Uid(user);
    var collection = await db.SmartCollections
        .FirstOrDefaultAsync(c => c.Id == id && c.UserId == int.Parse(uid), ct);
    if (collection is null) return Results.NotFound();

    SmartRules? rules;
    try { rules = JsonSerializer.Deserialize<SmartRules>(collection.RulesJson, JsonOpts); }
    catch (JsonException) { return Results.BadRequest(new { error = "Stored rules are invalid." }); }
    if (rules is null) return Results.Ok(Array.Empty<Note>());

    // Same rule as the note list: a secure note rides as metadata, body withheld.
    return Results.Ok(state.SnapshotDesk(uid)
        .Where(n => !n.Trashed && SmartCollectionEvaluator.Matches(n, rules))
        .Select(RedactSecure));
});

// ── Sharing a collection ─────────────────────────────────────────────────────────
// A collection travels as its name and rules (SmartCollectionShare), never its notes:
// copied as JSON and pasted into any account, or sent to someone here, who gets a
// collection_offer in their tray and adds it with one click.

// Make a collection in the caller's account from shared JSON, renamed if the name
// is taken. Shared by import and by accepting an offer.
async Task<SmartCollection> AddSharedCollection(AppDbContext db, int uid, string name, string rulesJson, CancellationToken ct)
{
    var taken = await db.SmartCollections.Where(c => c.UserId == uid).Select(c => c.Name).ToListAsync(ct);
    var collection = new SmartCollection
    {
        UserId = uid,
        Name = SmartCollectionShare.UniqueName(name, taken),
        RulesJson = rulesJson,
        CreatedUtc = DateTime.UtcNow,
    };
    db.SmartCollections.Add(collection);
    await db.SaveChangesAsync(ct);
    return collection;
}

collections.MapGet("/{id:int}/export", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var collection = await db.SmartCollections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (collection is null) return Results.NotFound();
    try { return Results.Content(SmartCollectionShare.Write(collection.Name, collection.RulesJson), "application/json"); }
    catch (JsonException) { return Results.BadRequest(new { error = "Stored rules are invalid." }); }
})
.WithSummary("A collection as shareable JSON")
.WithDescription("Returns `{papyraCollection: 1, name, rules}` — the name and rules only, never notes. Paste it into `POST /api/collections/import` in any account.");

collections.MapPost("/import", async (JsonElement body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (!SmartCollectionShare.TryRead(body.GetRawText(), out var name, out var rulesJson, out var error))
        return Results.BadRequest(new { error });
    var collection = await AddSharedCollection(db, int.Parse(Uid(user)), name, rulesJson, ct);
    return Results.Ok(new { collection.Id, collection.Name, collection.RulesJson, collection.CreatedUtc });
})
.WithSummary("Add a collection from shared JSON")
.WithDescription("Takes the `{papyraCollection, name, rules}` JSON from an export. Unknown rule fields are refused; a taken name gets a number.");

collections.MapPost("/{id:int}/send", async (
    int id, CollectionSendWrite body, ClaimsPrincipal user, AppDbContext db,
    IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var collection = await db.SmartCollections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == uid, ct);
    if (collection is null) return Results.NotFound();

    var uname = body.Username?.Trim().TrimStart('@');
    if (string.IsNullOrWhiteSpace(uname)) return Results.BadRequest(new { error = "Who should get it?" });
    var recipient = await db.Users.FirstOrDefaultAsync(u => u.Username == uname, ct);
    if (recipient is null) return Results.NotFound(new { error = $"There's no one called “{uname}” here." });
    if (recipient.Id == uid) return Results.BadRequest(new { error = "This collection is already yours." });

    string payload;
    try { payload = SmartCollectionShare.Write(collection.Name, collection.RulesJson); }
    catch (JsonException) { return Results.BadRequest(new { error = "Stored rules are invalid." }); }

    db.Notifications.Add(new Notification
    {
        UserId = recipient.Id, Kind = "collection_offer", ActorUserId = uid, OwnerId = uid,
        Payload = payload, CreatedUtc = DateTime.UtcNow,
    });
    await db.SaveChangesAsync(ct);
    await hub.Clients.User(recipient.Id.ToString()).SendAsync("NotificationsChanged", ct);
    return Results.Ok(new { recipient = recipient.Username });
})
.WithSummary("Send a collection to someone")
.WithDescription("The recipient gets a notification and adds a copy of the collection (name and rules, as they are now) with `POST /api/notifications/{id}/accept`.");

// ── Webhooks (event-driven outbound) ──────────────────────────────────────────────
// Register a URL to receive HMAC-signed JSON when NoteCreated/TagAdded/PinToggled
// fires for the caller's notes. The secret is returned once at creation (stored in
// the clear since HMAC needs the raw key); the list never re-exposes it.
var webhooksApi = app.MapGroup("/api/webhooks").RequireAuthorization().WithTags("Webhooks");

webhooksApi.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    return Results.Ok(await db.Webhooks
        .Where(w => w.UserId == uid)
        .OrderByDescending(w => w.CreatedUtc)
        .Select(w => new { w.Id, w.TriggerEvent, w.WebhookUrl, w.CreatedUtc })
        .ToListAsync(ct));
});

webhooksApi.MapPost("/", async (WebhookWrite body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Event) || !WebhookEvents.All.Contains(body.Event))
        return Results.BadRequest(new { error = $"event must be one of: {string.Join(", ", WebhookEvents.All)}." });
    if (!Uri.TryCreate(body.Url, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        return Results.BadRequest(new { error = "url must be an absolute http(s) URL." });

    // Use the caller's secret if supplied, else generate one and return it once.
    var secret = string.IsNullOrWhiteSpace(body.Secret)
        ? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant()
        : body.Secret.Trim();

    var hook = new Webhook
    {
        UserId = int.Parse(Uid(user)),
        TriggerEvent = body.Event,
        WebhookUrl = uri.ToString(),
        SecretKey = secret,
        CreatedUtc = DateTime.UtcNow,
    };
    db.Webhooks.Add(hook);
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { hook.Id, hook.TriggerEvent, hook.WebhookUrl, hook.CreatedUtc, secret });
});

webhooksApi.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var hook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id && w.UserId == uid, ct);
    if (hook is null) return Results.NotFound();
    db.Webhooks.Remove(hook);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

// ── Git sync (per user) ───────────────────────────────────────────────
// Back up your own vault to your own git remote. Not an admin setting: where a
// person's notes are mirrored, and which credentials do it, is their decision
// about their own data. Every route below is scoped to the caller, so there is
// no path through Papyra for one account to read or configure another's.
// The token is stored in the clear (git auth needs the raw PAT) and never
// returned; the read shows only whether one is set, plus last-sync status.
var gitApi = app.MapGroup("/api/git").RequireAuthorization().WithTags("Git");

gitApi.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = Uid(user);
    var prefix = GitKeys.Prefix(uid);
    var settings = await db.Settings
        .Where(s => s.Key.StartsWith(prefix))
        .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
    string? Get(string k) => settings.GetValueOrDefault(k);
    return Results.Ok(new
    {
        remoteUrl = Get(GitKeys.RemoteUrl(uid)) ?? string.Empty,
        branch = string.IsNullOrWhiteSpace(Get(GitKeys.Branch(uid))) ? "main" : Get(GitKeys.Branch(uid)),
        hasToken = !string.IsNullOrEmpty(Get(GitKeys.Token(uid))),
        conflict = Get(GitKeys.Conflict(uid)) == "true",
        lastSyncUtc = string.IsNullOrEmpty(Get(GitKeys.LastSyncUtc(uid))) ? null : Get(GitKeys.LastSyncUtc(uid)),
        lastError = string.IsNullOrEmpty(Get(GitKeys.LastError(uid))) ? null : Get(GitKeys.LastError(uid)),
        mode = Get(GitKeys.Mode(uid)) == "encrypted" ? "encrypted" : "plain",
    });
});

gitApi.MapPut("/", async (
    GitConfigWrite body, ClaimsPrincipal user, AppDbContext db, GitSyncService git,
    IConfiguration config, IHostEnvironment env, LoginThrottle throttle, CancellationToken ct) =>
{
    var uid = Uid(user);
    var remote = body.RemoteUrl?.Trim() ?? string.Empty;
    if (remote.Length > 0 && !Uri.TryCreate(remote, UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "The remote must be a full URL, for example https://github.com/you/notes.git" });
    var branchName = string.IsNullOrWhiteSpace(body.Branch) ? "main" : body.Branch.Trim();
    var current = await db.Settings.Where(s => s.Key.StartsWith(GitKeys.Prefix(uid))).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
    var wasEncrypted = current.GetValueOrDefault(GitKeys.Mode(uid)) == "encrypted" && !string.IsNullOrEmpty(current.GetValueOrDefault(GitKeys.DataKey(uid)));
    var wantEncrypted = body.Mode is null ? wasEncrypted : body.Mode == "encrypted";
    if (body.Mode is not (null or "plain" or "encrypted"))
        return Results.BadRequest(new { error = "Backup mode is plain or encrypted." });

    // Turning encryption on seals a fresh data key under the account password,
    // so that password is what a restore will ask for.
    string? newKey = null, newHeader = null;
    if (wantEncrypted && !wasEncrypted)
    {
        var me = await db.Users.FindAsync([int.Parse(uid)], ct);
        if (me is null) return Results.NotFound();
        var lockKey = $"git-encrypt:{uid}";
        if (throttle.IsLockedOut(lockKey)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);
        if (string.IsNullOrEmpty(body.Password) || !BCrypt.Net.BCrypt.Verify(body.Password, me.PasswordHash))
        {
            if (!string.IsNullOrEmpty(body.Password)) throttle.RecordFailure(lockKey);
            return Results.Json(new { error = "Enter your account password to turn on encryption — it is what unlocks the backup.", field = "password" },
                statusCode: StatusCodes.Status401Unauthorized);
        }
        throttle.Reset(lockKey);
        var dataKey = EncryptedGitCodec.NewDataKey();
        try
        {
            newKey = git.ProtectKey(dataKey);
            newHeader = System.Text.Json.JsonSerializer.Serialize(EncryptedGitCodec.Wrap(dataKey, body.Password), GitSyncService.JsonOpts);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(dataKey); }
    }

    // A different repository (or branch) starts a new local mirror, or the old
    // one's history would be pushed somewhere it never belonged.
    if (!string.Equals(current.GetValueOrDefault(GitKeys.RemoteUrl(uid)) ?? string.Empty, remote, StringComparison.Ordinal)
        || !string.Equals(current.GetValueOrDefault(GitKeys.Branch(uid)) ?? "main", branchName, StringComparison.Ordinal))
    {
        var mirror = PapyraPaths.UserGitMirrorDir(config, env.ContentRootPath, uid);
        if (Directory.Exists(mirror)) DeleteDirectoryForce(mirror);
    }

    async Task Set(string key, string value)
    {
        var row = await db.Settings.FindAsync([key], ct);
        if (row is null) db.Settings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }

    await Set(GitKeys.RemoteUrl(uid), remote);
    await Set(GitKeys.Branch(uid), branchName);
    // Only overwrite the token when one is supplied, so saving config doesn't wipe it.
    if (body.Token is not null) await Set(GitKeys.Token(uid), git.SealToken(body.Token.Trim())!);
    await Set(GitKeys.Mode(uid), wantEncrypted ? "encrypted" : "plain");
    if (newKey is not null) { await Set(GitKeys.DataKey(uid), newKey); await Set(GitKeys.Crypto(uid), newHeader!); }
    if (!wantEncrypted) { await Set(GitKeys.DataKey(uid), string.Empty); await Set(GitKeys.Crypto(uid), string.Empty); }
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
    .WithSummary("Configure git backup of your own vault")
    .WithDescription(
        "Sets the remote for a mirror of the caller's vault only. Papyra's own state "
        + "(.papyra/, .trash/) is gitignored. Each account has its own repository and "
        + "its own credentials; no account can configure or trigger another's.");

// The guided setup's "Check the connection" step: try the address and token
// before anything is saved, and say in plain words what's wrong. A stored token
// is used when none is typed, so re-checking an existing setup needs no retyping.
gitApi.MapPost("/test", async (GitConfigWrite body, ClaimsPrincipal user, AppDbContext db, GitSyncService git, CancellationToken ct) =>
{
    var remote = body.RemoteUrl?.Trim() ?? string.Empty;
    if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        return Results.BadRequest(new { error = "Paste the repository's https address, e.g. https://github.com/you/papyra-notes.git" });
    var tokenKey = GitKeys.Token(Uid(user));
    var token = string.IsNullOrWhiteSpace(body.Token)
        ? git.OpenToken((await db.Settings.FirstOrDefaultAsync(s => s.Key == tokenKey, ct))?.Value)
        : body.Token.Trim();
    var (problem, branches) = await Task.Run(() => GitSyncService.Probe(remote, token), ct);
    return problem is null
        ? Results.Ok(new { ok = true, empty = branches.Count == 0, branches })
        : Results.Ok(new { ok = false, error = problem });
})
    .RequireRateLimiting(AuthRateLimit)
    .WithSummary("Check a git remote and token without saving them");

gitApi.MapPost("/sync", async (ClaimsPrincipal user, GitSyncService git, CancellationToken ct) =>
{
    var result = await git.SyncOnceAsync(Uid(user), ct);
    return Results.Ok(new { result.Status, result.Detail });
})
    .WithSummary("Back up your vault now")
    .WithDescription(
        "Stages, commits and pushes the caller's vault. Returns status 'pushed', "
        + "'clean', or 'conflict' — a diverged remote is never force-pushed; the "
        + "conflict flag is raised instead and the remote is left untouched.");

// ── Settings (trash retention) ───────────────────────────────────────────────────
// Single global key for now: how long trashed notes survive before the sweep
// purges them. -1 = keep forever, 0 = purge immediately, else N days.
var settings = app.MapGroup("/api/settings").RequireAuthorization().WithTags("Settings");

settings.MapGet("/", async (AppDbContext db, CancellationToken ct) =>
    Results.Ok(new { trashRetentionDays = await TrashRetention.ReadDays(db, ct) }));

settings.MapPut("/", async (SettingsRequest body, AppDbContext db, CancellationToken ct) =>
{
    if (!TrashRetention.Allowed.Contains(body.TrashRetentionDays))
        return Results.BadRequest(new { error = "Invalid retention value." });

    var row = await db.Settings.FindAsync([TrashRetention.Key], ct);
    if (row is null) db.Settings.Add(new AppSetting { Key = TrashRetention.Key, Value = body.TrashRetentionDays.ToString() });
    else row.Value = body.TrashRetentionDays.ToString();
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { trashRetentionDays = body.TrashRetentionDays });
})
    .RequireAuthorization(p => p.RequireRole("Admin"));

// ── Snapshots (version history & recovery) ──────────────────────────────────────
// Throttled, age-pruned timestamped copies under the user's hidden .papyra dir.
// List is metadata-only; the single-snapshot GET returns the archived body so the
// editor can render a diff; restore atomically replaces the live .md.
notes.MapGet("/{id}/snapshots", async (
    string id,
    ClaimsPrincipal user,
    VaultState state,
    SnapshotService snapshots,
    VaultObserverOptions vault,
    AppDbContext db,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    var logger = loggerFactory.CreateLogger("PathGuard");
    var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
    var dir = PathGuard.ResolveAndVerify(snapRoot, id, logger);
    // Distinct versions only, and none identical to the live note (see List).
    var live = state.PathFor(uid, id)
        ?? PathGuard.ResolveAndVerify(vault.UserNotesDir(uid), $"{id}.md", logger);
    var versions = snapshots.List(dir, live);

    // Versions written by a live room carry who edited them ("edited by A, B",
    // or "A via key-name" for an API-key agent).
    var editors = versions.ToDictionary(v => v.Id, v => snapshots.ContributorsOf(dir, v.Id));
    var names = await LiveAgentEdits.NamesAsync(db, editors.Values.SelectMany(u => u).Distinct().ToList(), ct);
    return Results.Ok(versions.Select(v => new
    {
        id = v.Id,
        timestamp = v.TimestampUtc,
        editors = editors[v.Id].Where(names.ContainsKey).Select(u => names[u]).ToArray(),
        label = snapshots.LabelOf(dir, v.Id),
    }));
});

notes.MapGet("/{id}/snapshots/{snapshotId}", async (
    string id,
    string snapshotId,
    ClaimsPrincipal user,
    MarkdownStorageService storage,
    VaultState state,
    HttpContext http,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
    var logger = loggerFactory.CreateLogger("PathGuard");
    var snapPath = PathGuard.ResolveAndVerify(snapRoot, Path.Combine(id, $"{snapshotId}.md"), logger);

    var note = await storage.ReadAsync(snapPath, ct);
    if (note is null) return Results.NotFound();
    // An old revision of a secure note is the note: same gate as /secure. So is a
    // plain revision of a note that has since been locked — it holds what the
    // owner has since chosen to lock away.
    if ((note.Secure || IsSecureNow(state, uid, id)) && !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock required.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);
    return Results.Ok(note);
});

notes.MapPost("/{id}/restore/{snapshotId}", async (
    string id,
    string snapshotId,
    ClaimsPrincipal user,
    HttpContext http,
    VaultState state,
    MarkdownStorageService storage,
    SnapshotService snapshots,
    WriteRing writeRing,
    SearchIndexService search,
    VaultObserverOptions vault,
    ICollabEngine collab,
    CollabStateStore collabStates,
    NoteWriteLocks writeLocks,
    IHubContext<NotesHub> hub,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    var logger = loggerFactory.CreateLogger("PathGuard");
    var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
    var snapPath = PathGuard.ResolveAndVerify(snapRoot, Path.Combine(id, $"{snapshotId}.md"), logger);
    if (!File.Exists(snapPath)) return Results.NotFound();

    // Restoring can swap a secure note for an older, unlocked revision — taking the
    // lock off without the vault — and the response carries the body. Gate it.
    var snapshot = await storage.ReadAsync(snapPath, ct);
    if ((snapshot?.Secure == true || IsSecureNow(state, uid, id)) && !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock required.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);

    // Archive the current revision first so the restore itself is reversible, then
    // atomically swap the snapshot in. Log the self-write so the watcher ignores it.
    // Forced past the throttle: a restore minutes after the last snapshot used to
    // skip the archive, and the version it replaced was simply gone.
    var noteSnapDir = PathGuard.ResolveAndVerify(snapRoot, id, logger);

    // Someone editing this note live: save what they have typed first, so the
    // version this restore replaces (and its undo) holds it. The room itself
    // is then told to *replace* its text — a restore is never merged.
    var liveRoom = await collab.IsRoomActiveAsync(uid, id, ct);
    if (liveRoom) await collab.FlushAsync(uid, id, ct);

    Note? note;
    string? undoId;
    using (await writeLocks.AcquireAsync(uid, id, ct))
    {
        var path = state.PathFor(uid, id)
            ?? PathGuard.ResolveAndVerify(vault.UserNotesDir(uid), $"{id}.md", logger);
        undoId = await snapshots.CaptureAsync(noteSnapDir, path, ct, force: true);
        await collabStates.AttributeSnapshotAsync(snapshots, uid, id, noteSnapDir, undoId, ct);

        writeRing.Mark(path);
        await snapshots.RestoreAsync(snapPath, path, ct);

        note = await storage.ReadAsync(path, ct);
        if (note is null) return Results.NotFound();
        // The restored file is this note, whatever the archived copy's frontmatter
        // says. A copy without an `id` (a file last written by another editor) would
        // otherwise come back as an id-less note the vault ignores — the note would
        // simply vanish from the app after a restore.
        if (note.Id != id)
        {
            note.Id = id;
            writeRing.Mark(path);
            await storage.WriteAsync(path, note, ct);
            note = await storage.ReadAsync(path, ct) ?? note;
        }
        state.Upsert(uid, path, note);
        search.IndexNote(uid, note);
    }
    if (liveRoom) await collab.RestoreAsync(uid, id, note.Body, ct);
    // The version that holds what was just replaced — restoring it undoes this.
    if (undoId is not null) http.Response.Headers["Papyra-Undo-Snapshot"] = undoId;
    hub.TellOthers(http, uid, "NoteUpdated", NoteMetadata.From(note));
    return Results.Ok(note);
});

// Keep an editor's unsaved draft as a version without writing it to the note.
// The "modified externally" banner's Review adopts the outside revision in the
// editor's place; the person's own unsaved typing goes to History first, so it
// can be read and restored. The draft is the live note with its title and body
// swapped — frontmatter (tags, a lock, foreign keys) as on disk right now.
notes.MapPost("/{id}/snapshots", async (
    string id,
    DraftVersion draft,
    ClaimsPrincipal user,
    VaultState state,
    MarkdownStorageService storage,
    SnapshotService snapshots,
    NoteWriteLocks writeLocks,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    if (!PathGuard.IsValidNoteId(id))
        return Results.BadRequest(new { error = "Invalid note id." });
    var uid = Uid(user);
    if (state.PathFor(uid, id) is null) return Results.NotFound();

    var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
    var noteSnapDir = PathGuard.ResolveAndVerify(snapRoot, id, loggerFactory.CreateLogger("PathGuard"));
    using var writeLock = await writeLocks.AcquireAsync(uid, id, ct);
    if (state.PathFor(uid, id) is not { } path) return Results.NotFound();
    var live = await storage.ReadAsync(path, ct);
    if (live is null) return Results.NotFound();

    // Identical to the note itself: adopting it loses nothing, so nothing to keep.
    var title = draft.Title ?? live.Title;
    var body = draft.Body ?? string.Empty;
    if (SnapshotService.Fingerprint(title, body) == SnapshotService.Fingerprint(live.Title, live.Body))
        return Results.Ok(new { id = (string?)null });
    live.Title = title;
    live.Body = body;
    return Results.Ok(new { id = await snapshots.ArchiveAsync(noteSnapDir, live, ct) });
});

// ── Conflicts (sync-copy resolution) ────────────────────────────────────────────
// Sync tools (Syncthing/Dropbox/Nextcloud) drop a conflict copy next to a note
// when two devices edit it offline. The observer registers these instead of
// parsing them as notes. List is metadata-only; the detail GET returns both bodies
// for the split-pane resolver; resolve keeps left (parent), right (the copy), or
// both (the copy becomes a new note) and always deletes the rejected .md.
var conflicts = app.MapGroup("/api/conflicts").RequireAuthorization().WithTags("Conflicts");

conflicts.MapGet("/", (ClaimsPrincipal user, ConflictState conflictState, VaultState state) =>
{
    var uid = Uid(user);
    return Results.Ok(conflictState.Snapshot(uid).Select(c =>
    {
        var parent = state.PathFor(uid, c.ParentId) is { } p && state.TryGet(uid, p, out var pn) ? pn : null;
        return new
        {
            id = c.Id,
            parentId = c.ParentId,
            parentTitle = parent?.Title ?? string.Empty,
            conflictTitle = c.ConflictTitle,
            detected = c.DetectedUtc,
        };
    }));
});

conflicts.MapGet("/{id}", async (
    string id,
    ClaimsPrincipal user,
    HttpContext http,
    ConflictState conflictState,
    VaultState state,
    MarkdownStorageService storage,
    VaultObserverOptions vault,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    if (!conflictState.TryGet(uid, id, out var c) || c is null) return Results.NotFound();

    var notesDir = vault.UserNotesDir(uid);
    var logger = loggerFactory.CreateLogger("PathGuard");
    var conflictPath = PathGuard.ResolveAndVerify(notesDir, c.RelativePath, logger);
    var conflictNote = await storage.ReadAsync(conflictPath, ct);
    if (conflictNote is null) return Results.NotFound();

    var parentNote = state.PathFor(uid, c.ParentId) is { } p && state.TryGet(uid, p, out var pn)
        ? pn
        : await storage.ReadAsync(PathGuard.ResolveAndVerify(notesDir, c.ParentRelativePath, logger), ct);

    // A sync conflict of a secure note carries two copies of its body.
    if ((parentNote?.Secure == true || conflictNote.Secure) && !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock required.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);

    return Results.Ok(new
    {
        id = c.Id,
        parentId = c.ParentId,
        parentTitle = parentNote?.Title ?? string.Empty,
        parentBody = parentNote?.Body ?? string.Empty,
        conflictTitle = conflictNote.Title,
        conflictBody = conflictNote.Body,
    });
});

conflicts.MapPost("/{id}/resolve", async (
    string id,
    ResolveConflictRequest body,
    ClaimsPrincipal user,
    ConflictState conflictState,
    VaultState state,
    MarkdownStorageService storage,
    WriteRing writeRing,
    SearchIndexService search,
    SnapshotService snapshots,
    NoteWriteLocks writeLocks,
    VaultObserverOptions vault,
    IConfiguration config,
    IHostEnvironment env,
    IHubContext<NotesHub> hub,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    if (!conflictState.TryGet(uid, id, out var c) || c is null) return Results.NotFound();

    var keep = body.Keep?.Trim().ToLowerInvariant();
    if (keep is not ("left" or "right" or "both"))
        return Results.BadRequest(new { error = "keep must be left, right, or both." });

    var notesDir = vault.UserNotesDir(uid);
    var logger = loggerFactory.CreateLogger("PathGuard");
    var conflictPath = PathGuard.ResolveAndVerify(notesDir, c.RelativePath, logger);
    if (!File.Exists(conflictPath))
    {
        conflictState.Remove(uid, id, out _); // already gone — clear the stale entry
        return Results.NotFound();
    }

    // "right" overwrites the parent with the copy's content (parent id preserved);
    // "both" promotes the copy to a brand-new note. "left" keeps the parent as-is.
    if (keep is "right" or "both")
    {
        var copy = await storage.ReadAsync(conflictPath, ct);
        if (copy is not null)
        {
            using var writeLock = await writeLocks.AcquireAsync(uid, keep == "right" ? c.ParentId : id, ct);
            var targetPath = keep == "right"
                ? state.PathFor(uid, c.ParentId) ?? PathGuard.ResolveAndVerify(notesDir, c.ParentRelativePath, logger)
                : PathGuard.ResolveAndVerify(notesDir, $"{Guid.NewGuid()}.md", logger);
            copy.Id = keep == "right" ? c.ParentId : Path.GetFileNameWithoutExtension(targetPath);

            // "Keep Right" overwrites the parent with the other device's text. Snapshot
            // the revision being replaced first — otherwise the losing side of a
            // conflict is gone for good, which is the opposite of what a conflict
            // resolver is for. Forced past the throttle, like restore: a snapshot a few
            // minutes old would otherwise mean the replaced text is never archived.
            if (keep == "right")
            {
                var snapRoot = PapyraPaths.UserSnapshotsDir(config, env.ContentRootPath, uid);
                var noteSnapDir = PathGuard.ResolveAndVerify(snapRoot, c.ParentId, logger);
                await snapshots.CaptureAsync(noteSnapDir, targetPath, ct, force: true);
            }

            writeRing.Mark(targetPath); // our write — watcher ignores the echo
            await storage.WriteAsync(targetPath, copy, ct);
            state.Upsert(uid, targetPath, copy);
            search.IndexNote(uid, copy);
            await hub.Clients.User(uid).SendAsync(keep == "right" ? "NoteUpdated" : "NoteCreated", NoteMetadata.From(copy), ct);
        }
    }

    // Every resolution retires the rejected copy — but into the tenant's .trash,
    // never with a hard delete. It is another device's copy of the user's own
    // writing, and this is the only irreversible step in the whole flow.
    writeRing.Mark(conflictPath);
    if (File.Exists(conflictPath))
    {
        try
        {
            var trashDir = PapyraPaths.UserTrashDir(config, env.ContentRootPath, uid);
            Directory.CreateDirectory(trashDir);
            var retired = Path.Combine(trashDir, $"{DateTime.UtcNow.Ticks}-{Path.GetFileName(conflictPath)}");
            File.Move(conflictPath, retired, overwrite: true);
        }
        catch (IOException)
        {
            File.Delete(conflictPath); // trash unavailable — resolution still has to complete
        }
    }
    conflictState.Remove(uid, id, out _);

    await hub.Clients.User(uid).SendAsync("ConflictResolved", new { id, parentId = c.ParentId }, ct);
    return Results.NoContent();
});

// ── Sharing ─────────────────────────────────────────────────────────────────────
// Two kinds of grant: public tokenised links (optional expiry + view-count cap)
// and internal user-to-user shares. The note stays in the owner's vault; a Share
// row is just an authorisation pointer. Owners manage shares per note; the public
// link is anonymous; the grantee reaches incoming shares through their session.

// Owner: list a note's shares (with grantee usernames resolved).
notes.MapGet("/{id}/shares", async (string id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.Shares.Where(s => s.OwnerId == uid && s.NoteId == id)
        .OrderByDescending(s => s.CreatedUtc).ToListAsync(ct);
    var granteeIds = rows.Where(s => s.GranteeUserId != null).Select(s => s.GranteeUserId!.Value)
        .Concat(rows.Where(s => s.SharedByUserId != null).Select(s => s.SharedByUserId!.Value)).ToHashSet();
    var names = await db.Users.Where(u => granteeIds.Contains(u.Id))
        .ToDictionaryAsync(u => u.Id, u => u.Username, ct);
    var now = DateTime.UtcNow;
    return Results.Ok(rows.Select(s => new
    {
        s.Id, s.Kind, s.Access, s.Token, s.ExpiresUtc, s.MaxViews, s.ViewCount,
        // An expired person share is still on file (so the owner can renew or
        // revoke it) but it no longer lets anyone in.
        expired = s.IsExpired(now),
        grantee = s.GranteeUserId is { } g && names.TryGetValue(g, out var n) ? n : null,
        // An editor shared it onward: the owner sees who.
        sharedBy = s.SharedByUserId is { } by && names.TryGetValue(by, out var b) ? b : null,
    }));
});

// Owner: create a share for a note.
notes.MapPost("/{id}/shares", async (
    string id, ShareWrite body, ClaimsPrincipal user, AppDbContext db,
    VaultState state, MarkdownStorageService storage, VaultObserverOptions vault,
    IHubContext<NotesHub> hub, EmailSender email, HttpContext http,
    ILoggerFactory lf, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var kind = body.Kind?.Trim().ToLowerInvariant();
    var access = body.Access?.Trim().ToLowerInvariant() == "edit" ? "edit" : "view";
    if (kind is not ("link" or "user")) return Results.BadRequest(new { error = "kind must be link or user." });

    // A share that has already run out would grant nothing; saying so now beats
    // handing back a row that looks like it worked.
    var expires = ShareExpiry.AsUtc(body.ExpiresUtc);
    if (expires is { } endsAt && endsAt <= DateTime.UtcNow)
        return Results.BadRequest(new { error = "The expiry has to be in the future." });

    // A locked note's body is withheld from every other read path until a
    // biometric unlock. A share is another read path, so this is where that
    // promise would otherwise be worth nothing.
    var subject = await storage.ReadAsync(OwnerNotePath(state, vault, lf, uid.ToString(), id), ct);
    if (subject is not null && JournalPaths.IsJournal(subject)) return JournalGuards.NotHere();
    if (subject?.Secure == true)
        return Results.BadRequest(new { error = "This note is locked. Unlock it before sharing it." });

    var share = new Share
    {
        NoteId = id, OwnerId = uid, Kind = kind, Access = access,
        ExpiresUtc = expires,
        MaxViews = body.MaxViews is > 0 ? body.MaxViews : null,
        CreatedUtc = DateTime.UtcNow,
    };

    if (kind == "user")
    {
        var uname = body.GranteeUsername?.Trim();
        if (string.IsNullOrWhiteSpace(uname)) return Results.BadRequest(new { error = "granteeUsername is required." });
        var grantee = await db.Users.FirstOrDefaultAsync(u => u.Username == uname, ct);
        if (grantee is null) return Results.NotFound(new { error = "No such user." });
        if (grantee.Id == uid) return Results.BadRequest(new { error = "You already own this note." });
        share.GranteeUserId = grantee.Id;

        // Sharing with someone who already has this note is not an error, and it
        // must not pile up rows — mentioning the same person twice would
        // otherwise leave two grants for one piece of access, and revoking one
        // would look like it did nothing.
        var existing = await db.Shares.FirstOrDefaultAsync(
            x => x.OwnerId == uid && x.NoteId == id && x.Kind == "user" && x.GranteeUserId == grantee.Id, ct);
        if (existing is not null && existing.IsExpired(DateTime.UtcNow))
        {
            // Sharing again with someone whose share ran out is a fresh grant, on
            // the terms asked for now — not "already shared".
            existing.Access = access;
            existing.ExpiresUtc = expires;
            existing.CreatedUtc = DateTime.UtcNow;
            existing.SharedByUserId = null;
            await SettleAccessRequests(db, uid, id, grantee.Id, access, ct);
            await db.SaveChangesAsync(ct);
            await AnnounceShare(db, hub, email, http, grantee, user, uid, id, subject?.Title, access, "shared", ct);
            return Results.Ok(new { existing.Id, existing.Kind, existing.Access, existing.Token, existing.ExpiresUtc, existing.MaxViews });
        }
        if (existing is not null)
        {
            // Upgrade view to edit if that is what was asked for; never quietly
            // downgrade, since that would silently take access away.
            if (access == "edit" && existing.Access != "edit")
            {
                existing.Access = "edit";
                await SettleAccessRequests(db, uid, id, grantee.Id, "edit", ct);
                await db.SaveChangesAsync(ct);
                await AnnounceShare(db, hub, email, http, grantee, user, uid, id, subject?.Title, "edit", "access_upgraded", ct);
            }
            return Results.Ok(new { existing.Id, existing.Kind, existing.Access, existing.Token, existing.ExpiresUtc, existing.MaxViews });
        }
    }
    else
    {
        var raw = System.Security.Cryptography.RandomNumberGenerator.GetBytes(24);
        share.Token = Convert.ToBase64String(raw).Replace("+", "").Replace("/", "").Replace("=", "");
    }

    db.Shares.Add(share);
    if (share.GranteeUserId is { } gid) await SettleAccessRequests(db, uid, id, gid, access, ct);
    await db.SaveChangesAsync(ct);
    if (share.GranteeUserId is { } granteeId && await db.Users.FindAsync([granteeId], ct) is { } recipient)
        await AnnounceShare(db, hub, email, http, recipient, user, uid, id, subject?.Title, access, "shared", ct);
    return Results.Ok(new { share.Id, share.Kind, share.Access, share.Token, share.ExpiresUtc, share.MaxViews });
});

// Owner: revoke any of their own shares.
var shares = app.MapGroup("/api/shares").RequireAuthorization().WithTags("Sharing");

shares.MapDelete("/{shareId:int}", async (
    int shareId, ClaimsPrincipal user, AppDbContext db, IHubContext<NotesHub> hub, ICollabEngine collab,
    CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.OwnerId == uid, ct);
    if (share is null) return Results.NotFound();
    db.Shares.Remove(share);
    await db.SaveChangesAsync(ct);
    // The grantee's rail and any open copy of the note have to let go now, not
    // on their next reload.
    if (share.GranteeUserId is { } gone)
    {
        await hub.Clients.User(gone.ToString()).SendAsync("SharesChanged", ct);
        // ...and out of the live room, if they are in it (their open ticket is void too).
        await collab.KickAsync(share.OwnerId.ToString(), share.NoteId, gone, ct);
    }
    return Results.NoContent();
});

// Owner: share a selection of notes with one person. Same rules as the per-note
// share — locked notes refuse, an existing grant is reused (upgraded to edit if
// asked, never downgraded) — with a verdict per note: "shared", "upgraded",
// "alreadyShared", "locked", or "notFound" (not yours, gone, or in Trash).
shares.MapPost("/bulk", async (
    BulkShareWrite body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var access = body.Access?.Trim().ToLowerInvariant() == "edit" ? "edit" : "view";
    var ids = (body.NoteIds ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
    if (ids.Count == 0) return Results.BadRequest(new { error = "No notes selected." });
    if (ids.Count > BulkNoteAction.MaxIds)
        return Results.BadRequest(new { error = $"Select at most {BulkNoteAction.MaxIds} notes at a time." });

    var uname = body.GranteeUsername?.Trim();
    if (string.IsNullOrWhiteSpace(uname)) return Results.BadRequest(new { error = "Who should these be shared with?" });
    var grantee = await db.Users.FirstOrDefaultAsync(u => u.Username == uname, ct);
    if (grantee is null) return Results.NotFound(new { error = $"There's no one called “{uname}” here." });
    if (grantee.Id == uid) return Results.BadRequest(new { error = "These are already yours." });

    var existing = await db.Shares
        .Where(s => s.OwnerId == uid && s.Kind == "user" && s.GranteeUserId == grantee.Id && ids.Contains(s.NoteId))
        .ToDictionaryAsync(s => s.NoteId, ct);

    var results = new List<object>(ids.Count);
    var shared = 0;
    foreach (var id in ids)
    {
        var path = state.PathFor(uid.ToString(), id);
        if (path is null || !state.TryGet(uid.ToString(), path, out var note) || note is null || note.Trashed)
        {
            results.Add(new { id, status = "notFound" });
            continue;
        }
        if (JournalPaths.IsJournal(note))
        {
            results.Add(new { id, status = "journalEntry" });
            continue;
        }
        if (note.Secure)
        {
            results.Add(new { id, status = "locked" });
            continue;
        }
        if (existing.TryGetValue(id, out var have) && have.IsExpired(DateTime.UtcNow))
        {
            // Their earlier share ran out: this is a fresh grant, not "already shared".
            have.Access = access;
            have.ExpiresUtc = null;
            have.CreatedUtc = DateTime.UtcNow;
            have.SharedByUserId = null;
            await SettleAccessRequests(db, uid, id, grantee.Id, access, ct);
            db.Notifications.Add(new Notification
            {
                UserId = grantee.Id, Kind = "shared", ActorUserId = uid, OwnerId = uid,
                NoteId = id, Access = access, CreatedUtc = DateTime.UtcNow,
            });
            results.Add(new { id, status = "shared" });
            shared++;
            continue;
        }
        if (existing.TryGetValue(id, out have))
        {
            if (access == "edit" && have.Access != "edit")
            {
                have.Access = "edit";
                await SettleAccessRequests(db, uid, id, grantee.Id, "edit", ct);
                db.Notifications.Add(new Notification
                {
                    UserId = grantee.Id, Kind = "access_upgraded", ActorUserId = uid, OwnerId = uid,
                    NoteId = id, Access = "edit", CreatedUtc = DateTime.UtcNow,
                });
                results.Add(new { id, status = "upgraded" });
                shared++;
            }
            else results.Add(new { id, status = "alreadyShared" });
            continue;
        }

        db.Shares.Add(new Share
        {
            NoteId = id, OwnerId = uid, Kind = "user", Access = access,
            GranteeUserId = grantee.Id, CreatedUtc = DateTime.UtcNow,
        });
        await SettleAccessRequests(db, uid, id, grantee.Id, access, ct);
        db.Notifications.Add(new Notification
        {
            UserId = grantee.Id, Kind = "shared", ActorUserId = uid, OwnerId = uid,
            NoteId = id, Access = access, CreatedUtc = DateTime.UtcNow,
        });
        results.Add(new { id, status = "shared" });
        shared++;
    }

    await db.SaveChangesAsync(ct);
    if (shared > 0)
    {
        await hub.Clients.User(grantee.Id.ToString()).SendAsync("SharesChanged", ct);
        await hub.Clients.User(grantee.Id.ToString()).SendAsync("NotificationsChanged", ct);
    }
    return Results.Ok(new { grantee = grantee.Username, shared, results });
})
.WithSummary("Share many notes with one person");

// Owner: who can see what, across every note at once.
//
// A card in the grid has to be able to say "shared with 2 people" without asking
// per note — that is one request per card on a screen full of them. This is the
// whole picture in a single query, keyed by note id, and it carries names rather
// than only counts so the detail on hover needs no second trip.
shares.MapGet("/summary", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.Shares.Where(s => s.OwnerId == uid).ToListAsync(ct);
    if (rows.Count == 0) return Results.Ok(Array.Empty<object>());

    var granteeIds = rows.Where(s => s.GranteeUserId != null).Select(s => s.GranteeUserId!.Value).ToHashSet();
    var names = await db.Users.Where(u => granteeIds.Contains(u.Id))
        .ToDictionaryAsync(u => u.Id, u => u.Username, ct);

    var now = DateTime.UtcNow;
    var summary = rows
        .GroupBy(s => s.NoteId)
        .Select(g => new
        {
            noteId = g.Key,
            // Someone whose share has run out can no longer see the note.
            people = g.Where(s => s.Kind == "user" && s.GranteeUserId is not null && !s.IsExpired(now))
                .Select(s => names.GetValueOrDefault(s.GranteeUserId!.Value, "?"))
                .OrderBy(n => n)
                .ToArray(),
            // Link shares have no name to show, so they are counted. A live one is
            // a standing key to the note, which is worth saying out loud even
            // when nobody has been named.
            links = g.Count(s => s.Kind == "link"
                && (s.ExpiresUtc is null || s.ExpiresUtc > DateTime.UtcNow)
                && (s.MaxViews is null || s.ViewCount < s.MaxViews)),
        })
        .ToArray();

    return Results.Ok(summary);
});

// Grantee: notes shared *with me* by other users.
shares.MapGet("/incoming", async (
    ClaimsPrincipal user, AppDbContext db, VaultState state, MarkdownStorageService storage,
    VaultObserverOptions vault, ILoggerFactory lf, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.Shares.Where(s => s.GranteeUserId == uid && s.Kind == "user")
        .OrderByDescending(s => s.CreatedUtc).ToListAsync(ct);
    var peopleIds = rows.Select(r => r.OwnerId)
        .Concat(rows.Where(r => r.SharedByUserId != null).Select(r => r.SharedByUserId!.Value)).ToHashSet();
    var people = await db.Users.Where(u => peopleIds.Contains(u.Id))
        .ToDictionaryAsync(u => u.Id, u => new { u.Username, u.Name }, ct);
    // Asked-for-edit shares render "Requested" instead of the button again.
    var pending = (await db.AccessRequests
            .Where(r => r.RequesterUserId == uid && r.Status == "pending")
            .Select(r => new { r.OwnerId, r.NoteId })
            .ToListAsync(ct))
        .Select(r => (r.OwnerId, r.NoteId)).ToHashSet();

    var result = new List<object>();
    var now = DateTime.UtcNow;
    foreach (var s in rows)
    {
        if (s.IsExpired(now))
        {
            // Ended: the card stays so the recipient can see it did, but nothing of
            // the note goes with it — not its words, title, colour or even its id.
            result.Add(new
            {
                shareId = s.Id, noteId = string.Empty, access = s.Access,
                owner = people.GetValueOrDefault(s.OwnerId)?.Username ?? "?",
                ownerName = people.GetValueOrDefault(s.OwnerId)?.Name,
                sharedBy = s.SharedByUserId is { } passedOnBy ? people.GetValueOrDefault(passedOnBy)?.Username : null,
                title = string.Empty, excerpt = string.Empty, body = string.Empty,
                color = (string?)null, updatedUtc = (DateTime?)null,
                sharedUtc = DateTime.SpecifyKind(s.CreatedUtc, DateTimeKind.Utc),
                requestPending = false,
                pinned = false,
                tags = Array.Empty<string>(),
                expired = true,
                expiredUtc = DateTime.SpecifyKind(s.ExpiresUtc!.Value, DateTimeKind.Utc),
            });
            continue;
        }
        var note = await storage.ReadAsync(OwnerNotePath(state, vault, lf, s.OwnerId.ToString(), s.NoteId), ct);
        // Locking a note is a decision made after the share, and it has to win:
        // the owner's later "nobody sees this" outranks their earlier "you can".
        if (note?.Secure == true) continue;
        result.Add(new
        {
            shareId = s.Id, noteId = s.NoteId, access = s.Access,
            owner = people.GetValueOrDefault(s.OwnerId)?.Username ?? "?",
            // For their face's initials on the card.
            ownerName = people.GetValueOrDefault(s.OwnerId)?.Name,
            // An editor passed it on to you (the owner still owns it).
            sharedBy = s.SharedByUserId is { } by ? people.GetValueOrDefault(by)?.Username : null,
            title = note?.Title ?? string.Empty,
            // A short plain-text taste of the note so the card is recognisable
            // without opening it — the sharee may read all of it anyway.
            excerpt = note is null ? string.Empty : ShareExcerpt(note.Body),
            // The card previews the note exactly as the owner's own card does;
            // the sharee is entitled to all of it.
            body = note?.Body ?? string.Empty,
            color = note?.Color,
            updatedUtc = note?.Updated,
            // When it was shared with you — the Shared with me page says so.
            sharedUtc = DateTime.SpecifyKind(s.CreatedUtc, DateTimeKind.Utc),
            requestPending = pending.Contains((s.OwnerId, s.NoteId)),
            pinned = s.GranteePinned,
            // Your own tags for it — the owner's are theirs.
            tags = ShareTags.Read(s.GranteeTags),
        });
    }
    return Results.Ok(result);
});

// Grantee: pin or unpin a note shared with me, on my own desk only.
shares.MapPut("/incoming/{shareId:int}/pin", async (
    int shareId, SharedPinWrite body, ClaimsPrincipal user, AppDbContext db, IHubContext<NotesHub> hub,
    CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (share is null) return Results.NotFound();
    if (share.IsExpired(DateTime.UtcNow)) return ShareExpiry.Gone();
    if (share.GranteePinned != body.Pinned)
    {
        share.GranteePinned = body.Pinned;
        await db.SaveChangesAsync(ct);
        // The same desk open on another device follows.
        await hub.Clients.User(uid.ToString()).SendAsync("SharesChanged", ct);
    }
    return Results.Ok(new { pinned = share.GranteePinned });
});

// Grantee: read one incoming shared note.
shares.MapGet("/incoming/{shareId:int}", async (
    int shareId, ClaimsPrincipal user, AppDbContext db, VaultState state, MarkdownStorageService storage,
    VaultObserverOptions vault, ILoggerFactory lf, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (share is null) return Results.NotFound();
    if (share.IsExpired(DateTime.UtcNow)) return ShareExpiry.Gone();
    var note = await storage.ReadAsync(OwnerNotePath(state, vault, lf, share.OwnerId.ToString(), share.NoteId), ct);
    if (note is null) return Results.NotFound();
    // Locked since it was shared: the body stays in the owner's vault. Reported
    // as gone rather than forbidden — the sharee has no way to unlock it, so
    // "come back with credentials" would be advice they cannot take.
    if (note.Secure) return Results.Json(
        new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone);
    var requestPending = share.Access != "edit" && await db.AccessRequests.AnyAsync(
        r => r.RequesterUserId == uid && r.OwnerId == share.OwnerId && r.NoteId == share.NoteId
             && r.Status == "pending", ct);
    var owner = await db.Users.Where(u => u.Id == share.OwnerId).Select(u => new { u.Username, u.Name }).FirstOrDefaultAsync(ct);
    return Results.Ok(new
    {
        note.Title, note.Body, note.Color, access = share.Access,
        owner = owner?.Username, ownerName = owner?.Name,
        requestPending,
        tags = ShareTags.Read(share.GranteeTags),
    });
});

// Grantee: clear a share that has ended from their desk. Only an ended one — a
// share that still works is the owner's to take back, not the recipient's to drop.
shares.MapDelete("/incoming/{shareId:int}", async (
    int shareId, ClaimsPrincipal user, AppDbContext db, IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(
        s => s.Id == shareId && s.GranteeUserId == uid && s.Kind == "user", ct);
    if (share is null) return Results.NotFound();
    if (!share.IsExpired(DateTime.UtcNow))
        return Results.Conflict(new { error = "This note is still shared with you." });
    db.Shares.Remove(share);
    await db.SaveChangesAsync(ct);
    // The same desk open on another device follows.
    await hub.Clients.User(uid.ToString()).SendAsync("SharesChanged", ct);
    return Results.NoContent();
});

// Grantee: edit an incoming shared note (only when access == edit).
shares.MapPut("/incoming/{shareId:int}", async (
    int shareId, SharedBodyWrite body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    SnapshotService snapshots, IConfiguration config, IHostEnvironment env,
    IHubContext<NotesHub> hub, VaultObserverOptions vault, ILoggerFactory lf, ICollabEngine collab, NoteWriteLocks writeLocks,
    RenamePropagationService renames, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (share is null) return Results.NotFound();
    if (share.IsExpired(DateTime.UtcNow)) return ShareExpiry.Gone();
    if (share.Access != "edit") return Results.Forbid();
    return await ApplySharedEdit(share.OwnerId.ToString(), share.NoteId, body, db,
        state, storage, writeRing, search, snapshots, config, env, hub, vault, lf, collab, writeLocks, renames, ct);
});

// Grantee: your own tags for a note shared with you. They organise your desk
// (filters, search) and nobody else's — the owner's tags are untouched.
shares.MapPut("/incoming/{shareId:int}/tags", async (
    int shareId, SharedTagsWrite body, ClaimsPrincipal user, AppDbContext db, IHubContext<NotesHub> hub,
    CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (share is null) return Results.NotFound();
    if (share.IsExpired(DateTime.UtcNow)) return ShareExpiry.Gone();
    var tags = ShareTags.Normalize(body.Tags);
    if (tags is null) return Results.BadRequest(new { error = $"Use at most {ShareTags.MaxTags} tags of up to {ShareTags.MaxLength} characters." });
    share.GranteeTags = tags.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(tags);
    await db.SaveChangesAsync(ct);
    await hub.Clients.User(uid.ToString()).SendAsync("SharesChanged", ct);
    return Results.Ok(new { tags });
});

// Grantee (editor): the note's colour. Colour belongs to the note, as in Keep —
// everyone who has it sees the same one — so only someone who may edit it can
// change it. A live room is no obstacle: colour is front matter, not body.
shares.MapPut("/incoming/{shareId:int}/color", async (
    int shareId, SharedColorWrite body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    SnapshotService snapshots, IConfiguration config, IHostEnvironment env,
    IHubContext<NotesHub> hub, VaultObserverOptions vault, ILoggerFactory lf, ICollabEngine collab, NoteWriteLocks writeLocks,
    CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (share is null) return Results.NotFound();
    if (share.IsExpired(DateTime.UtcNow)) return ShareExpiry.Gone();
    if (share.Access != "edit") return Results.Forbid();
    var color = body.Color?.Trim() ?? string.Empty;
    if (color.Length > 0 && !NoteColorValue.IsValid(color))
        return Results.BadRequest(new { error = "That isn't a colour." });
    var writer = new NoteBodyWriter(state, storage, writeRing, search, snapshots, config, env, hub,
        collab, writeLocks, vault, lf);
    var (_, refusal) = await writer.ChangeAsync(share.OwnerId.ToString(), share.NoteId, note =>
        note.Secure
            ? NoteEdit.Refuse(Results.Json(new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone))
            : new NoteEdit(null, Color: color),
        LiveRoomPolicy.Refuse, ct);
    if (refusal is not null) return refusal;
    // Every other sharee's card repaints.
    var grantees = await db.Shares
        .Live(DateTime.UtcNow)
        .Where(s => s.OwnerId == share.OwnerId && s.NoteId == share.NoteId && s.Kind == "user" && s.GranteeUserId != null)
        .Select(s => s.GranteeUserId!.Value.ToString()).Distinct().ToListAsync(ct);
    await hub.Clients.Users(grantees).SendAsync("SharedNoteUpdated", new { ownerId = share.OwnerId, noteId = share.NoteId }, ct);
    return Results.Ok(new { color = color.Length == 0 ? null : color });
});

// Grantee (editor): share the note onward with someone else, as the owner could.
// It stays the owner's note — the new grant is the owner's to see and revoke —
// and remembers who passed it on. An editor can give view or edit access; an
// existing grant is reused (upgraded to edit if asked, never downgraded).
shares.MapPost("/incoming/{shareId:int}/share", async (
    int shareId, ReshareWrite body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    MarkdownStorageService storage, VaultObserverOptions vault, IHubContext<NotesHub> hub, EmailSender email,
    HttpContext http, ILoggerFactory lf, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var mine = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (mine is null) return Results.NotFound();
    var now = DateTime.UtcNow;
    if (mine.IsExpired(now)) return ShareExpiry.Gone();
    if (mine.Access != "edit") return Results.Json(new { error = "Only someone who can edit this note can share it." }, statusCode: StatusCodes.Status403Forbidden);
    var access = body.Access?.Trim().ToLowerInvariant() == "edit" ? "edit" : "view";

    var note = await storage.ReadAsync(OwnerNotePath(state, vault, lf, mine.OwnerId.ToString(), mine.NoteId), ct);
    if (note is null || note.Trashed) return Results.NotFound();
    if (note.Secure) return Results.Json(new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone);

    var uname = body.GranteeUsername?.Trim().TrimStart('@');
    if (string.IsNullOrWhiteSpace(uname)) return Results.BadRequest(new { error = "Who should it be shared with?" });
    var grantee = await db.Users.FirstOrDefaultAsync(u => u.Username == uname, ct);
    if (grantee is null) return Results.NotFound(new { error = $"There's no one called “{uname}” here." });
    if (grantee.Id == uid) return Results.BadRequest(new { error = "You already have this note." });
    if (grantee.Id == mine.OwnerId) return Results.BadRequest(new { error = $"@{grantee.Username} owns this note." });

    var existing = await db.Shares.FirstOrDefaultAsync(
        x => x.OwnerId == mine.OwnerId && x.NoteId == mine.NoteId && x.Kind == "user" && x.GranteeUserId == grantee.Id, ct);
    if (existing is not null && existing.IsExpired(now))
    {
        // Their earlier share ran out: this is a fresh grant, which can last no
        // longer than the one passing it on.
        existing.Access = access;
        existing.ExpiresUtc = mine.ExpiresUtc;
        existing.CreatedUtc = now;
        existing.SharedByUserId = uid;
        await SettleAccessRequests(db, mine.OwnerId, mine.NoteId, grantee.Id, access, ct);
        await db.SaveChangesAsync(ct);
        await AnnounceShare(db, hub, email, http, grantee, user, mine.OwnerId, mine.NoteId, note.Title, access, "shared", ct, actorId: uid);
        await hub.Clients.User(mine.OwnerId.ToString()).SendAsync("SharesChanged", ct);
        return Results.Ok(new { status = "shared", grantee = grantee.Username, access });
    }
    if (existing is not null)
    {
        if (access == "edit" && existing.Access != "edit")
        {
            existing.Access = "edit";
            await SettleAccessRequests(db, mine.OwnerId, mine.NoteId, grantee.Id, "edit", ct);
            await db.SaveChangesAsync(ct);
            await AnnounceShare(db, hub, email, http, grantee, user, mine.OwnerId, mine.NoteId, note.Title, "edit", "access_upgraded", ct, actorId: uid);
            await hub.Clients.User(mine.OwnerId.ToString()).SendAsync("SharesChanged", ct);
            return Results.Ok(new { status = "upgraded", grantee = grantee.Username, access = "edit" });
        }
        return Results.Ok(new { status = "alreadyShared", grantee = grantee.Username, access = existing.Access });
    }

    var share = new Share
    {
        NoteId = mine.NoteId, OwnerId = mine.OwnerId, Kind = "user", Access = access,
        GranteeUserId = grantee.Id, SharedByUserId = uid, CreatedUtc = DateTime.UtcNow,
        // Passing a note on cannot outlast the access doing the passing: an editor
        // whose share ends tomorrow cannot hand someone a share that never does.
        ExpiresUtc = mine.ExpiresUtc,
    };
    db.Shares.Add(share);
    await SettleAccessRequests(db, mine.OwnerId, mine.NoteId, grantee.Id, access, ct);
    await db.SaveChangesAsync(ct);
    await AnnounceShare(db, hub, email, http, grantee, user, mine.OwnerId, mine.NoteId, note.Title, access, "shared", ct, actorId: uid);
    // The owner's card ("shared with …") follows.
    await hub.Clients.User(mine.OwnerId.ToString()).SendAsync("SharesChanged", ct);
    return Results.Ok(new { status = "shared", grantee = grantee.Username, access });
});

// Grantee: follow a [[link]] in a note shared with you. It opens the linked note
// only if its owner shared that one with you too (at whatever access they
// chose). Not found and not shared answer alike — a link names a title the
// reader can already see, nothing more.
shares.MapGet("/incoming/{shareId:int}/link", async (
    int shareId, string? target, ClaimsPrincipal user, AppDbContext db, VaultState state, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var from = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
    if (from is null) return Results.NotFound();
    var now = DateTime.UtcNow;
    if (from.IsExpired(now)) return ShareExpiry.Gone();
    var wanted = target?.Trim();
    if (string.IsNullOrEmpty(wanted)) return Results.BadRequest(new { error = "Which note?" });
    var ownerUid = from.OwnerId.ToString();
    var linked = state.SnapshotDesk(ownerUid)
        .Where(n => !n.Trashed && !n.Secure)
        .FirstOrDefault(n => string.Equals(n.Title.Trim(), wanted, StringComparison.OrdinalIgnoreCase) || n.Id == wanted);
    if (linked is null) return Results.NotFound(new { error = "not_shared" });
    if (linked.Id == from.NoteId) return Results.Ok(new { shareId = from.Id, access = from.Access });
    var to = await db.Shares.FirstOrDefaultAsync(
        s => s.OwnerId == from.OwnerId && s.NoteId == linked.Id && s.Kind == "user" && s.GranteeUserId == uid, ct);
    return to is null || to.IsExpired(now)
        ? Results.NotFound(new { error = "not_shared" })
        : Results.Ok(new { shareId = to.Id, access = to.Access });
});

// Anyone signed in: where a copied link to a note leads for *them* — their own
// note, or their share of someone else's. One link works for the owner and for
// everyone it is shared with; anyone else gets nothing.
shares.MapGet("/open", async (string? owner, string? noteId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(noteId)) return Results.BadRequest();
    var ownerId = await db.Users.Where(u => u.Username == owner).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct);
    if (ownerId is null) return Results.NotFound();
    if (ownerId == uid) return Results.Ok(new { mine = true, noteId });
    var share = await db.Shares.FirstOrDefaultAsync(
        s => s.OwnerId == ownerId && s.NoteId == noteId && s.Kind == "user" && s.GranteeUserId == uid, ct);
    return share is null ? Results.NotFound() : Results.Ok(new { mine = false, shareId = share.Id });
});

// ── Notifications (the bell) ─────────────────────────────────────────────────
// Everything that happened to the caller involving someone else: mentions,
// shares, edit-access upgrades, access requests on their notes and the answers
// to their own requests. Each entry is resolved against live state on read — a
// note's title or mentioning line is shown only to its owner or a sharee, and a
// request's actions only while it is still pending.
var notifications = app.MapGroup("/api/notifications").RequireAuthorization().WithTags("Notifications");

notifications.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, VaultState state, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.Notifications
        .Where(n => n.UserId == uid && n.DismissedUtc == null)
        .OrderByDescending(n => n.CreatedUtc).ThenByDescending(n => n.Id)
        .Take(100)
        .ToListAsync(ct);
    if (rows.Count == 0) return Results.Ok(Array.Empty<object>());

    var actorIds = rows.Select(n => n.ActorUserId).ToHashSet();
    var actors = await db.Users.Where(u => actorIds.Contains(u.Id))
        .ToDictionaryAsync(u => u.Id, u => new { u.Username, u.Name }, ct);
    var myShares = (await db.Shares.Where(s => s.GranteeUserId == uid && s.Kind == "user")
            .Select(s => new { s.Id, s.OwnerId, s.NoteId, s.Access }).ToListAsync(ct))
        .ToDictionary(s => (s.OwnerId, s.NoteId));
    var requestIds = rows.Where(n => n.AccessRequestId != null).Select(n => n.AccessRequestId!.Value).ToHashSet();
    var requests = await db.AccessRequests.Where(r => requestIds.Contains(r.Id))
        .ToDictionaryAsync(r => r.Id, ct);
    var myPending = (await db.AccessRequests.Where(r => r.RequesterUserId == uid && r.Status == "pending")
            .Select(r => new { r.OwnerId, r.NoteId }).ToListAsync(ct))
        .Select(r => (r.OwnerId, r.NoteId)).ToHashSet();
    var grantIds = rows.Where(n => n.BlockGrantId != null).Select(n => n.BlockGrantId!.Value).ToHashSet();
    var grants = await db.BlockGrants.Where(g => grantIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, ct);
    var commentIds = rows.Where(n => n.CommentId != null).Select(n => n.CommentId!.Value).ToHashSet();
    var comments = await db.NoteComments.Where(c => commentIds.Contains(c.Id))
        .ToDictionaryAsync(c => c.Id, c => new { c.Body, Thread = c.ThreadId ?? c.Id }, ct);

    var result = rows.Select(n =>
    {
        var ownerUid = n.OwnerId.ToString();
        var path = state.PathFor(ownerUid, n.NoteId);
        Note? note = null;
        if (path is not null) state.TryGet(ownerUid, path, out note);
        var available = note is not null && !note.Secure && !note.Trashed;
        myShares.TryGetValue((n.OwnerId, n.NoteId), out var share);
        var mine = n.OwnerId == uid;
        var visible = available && (mine || share is not null);

        string? text = null;
        if (visible && n.Kind == "mention" && n.BlockGrantId is { } gid && grants.TryGetValue(gid, out var g))
            text = g.BlockId.Length > 0
                ? BlockResolver.Resolve(note!.Body, g.BlockId)
                : BlockResolver.ResolveLine(note!.Body, g.BlockText);

        // A comment's words are shown only to someone who can still see the note.
        var comment = n.CommentId is { } cid ? comments.GetValueOrDefault(cid) : null;
        if (visible && comment is not null)
            text = comment.Body.Length <= 280 ? comment.Body : comment.Body[..277].TrimEnd() + "…";

        var request = n.AccessRequestId is { } rid ? requests.GetValueOrDefault(rid) : null;
        var actor = actors.GetValueOrDefault(n.ActorUserId);
        // An offered collection carries itself; there is no note behind it.
        string? collectionName = null, collectionRules = null;
        var offer = n.Kind == "collection_offer"
            && SmartCollectionShare.TryRead(n.Payload, out collectionName, out collectionRules, out _);
        return new
        {
            n.Id, n.Kind, n.CreatedUtc, n.ReadUtc, n.NoteId, n.Access,
            actor = actor?.Username ?? "someone",
            actorName = actor?.Name,
            title = visible ? note!.Title : null,
            text,
            available = n.Kind == "collection_offer" ? offer : available,
            collectionName = offer ? collectionName : null,
            collectionRules = offer ? collectionRules : null,
            mine,
            shareId = share?.Id,
            shareAccess = share?.Access,
            requestId = n.AccessRequestId,
            requestStatus = request?.Status,
            requestPending = myPending.Contains((n.OwnerId, n.NoteId)),
            // Opens the note with this thread in view.
            threadId = visible ? comment?.Thread : null,
        };
    });
    return Results.Ok(result);
})
.WithSummary("List my notifications");

notifications.MapPost("/read", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var now = DateTime.UtcNow;
    var marked = await db.Notifications
        .Where(n => n.UserId == uid && n.DismissedUtc == null && n.ReadUtc == null)
        .ExecuteUpdateAsync(x => x.SetProperty(n => n.ReadUtc, now), ct);
    // Opening the tray is also looking at the mentions the old inbox badge counted.
    await db.BlockGrants
        .Where(g => g.GranteeUserId == uid && g.DismissedUtc == null && g.ReadUtc == null)
        .ExecuteUpdateAsync(x => x.SetProperty(g => g.ReadUtc, now), ct);
    return Results.Ok(new { marked });
})
.WithSummary("Mark all notifications read");

// Take what a notification offers. Today that is a collection: a copy of it is
// added to the caller's account (renamed if the name is taken) and the entry goes.
notifications.MapPost("/{id:int}/accept", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var n = await db.Notifications.FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid && x.DismissedUtc == null, ct);
    if (n is null) return Results.NotFound();
    if (n.Kind != "collection_offer") return Results.BadRequest(new { error = "There's nothing to accept here." });
    if (!SmartCollectionShare.TryRead(n.Payload, out var name, out var rulesJson, out var error))
        return Results.BadRequest(new { error });

    n.DismissedUtc = DateTime.UtcNow;
    n.ReadUtc ??= n.DismissedUtc;
    var collection = await AddSharedCollection(db, uid, name, rulesJson, ct);
    return Results.Ok(new { collection.Id, collection.Name, collection.RulesJson, collection.CreatedUtc });
})
.WithSummary("Accept an offered collection");

notifications.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var n = await db.Notifications.FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid, ct);
    if (n is null) return Results.NotFound();
    n.DismissedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
})
.WithSummary("Dismiss a notification");

// ── Access requests ────────────────────────────────────────────────────────────
// "Request access" / "Request edit access", as in Google Docs: someone who can
// see that a note exists — through a read-only share, or because they were
// mentioned in it — asks its owner for access; the owner approves (as viewer or
// editor) or declines from their inbox. A request is never a way to discover a
// note: it must be anchored to a share or mention the requester already holds.
var accessRequests = app.MapGroup("/api/access-requests").RequireAuthorization().WithTags("Sharing");

accessRequests.MapPost("/", async (
    AccessRequestWrite body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    IHubContext<NotesHub> hub, EmailSender email, HttpContext http, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var access = body.Access?.Trim().ToLowerInvariant() == "view" ? "view" : "edit";

    int ownerId; string noteId;
    if (body.ShareId is { } shareId)
    {
        var share = await db.Shares.FirstOrDefaultAsync(s => s.Id == shareId && s.GranteeUserId == uid, ct);
        if (share is null) return Results.NotFound();
        (ownerId, noteId) = (share.OwnerId, share.NoteId);
    }
    else if (body.InboxId is { } inboxId)
    {
        var grant = await db.BlockGrants.FirstOrDefaultAsync(
            g => g.Id == inboxId && g.GranteeUserId == uid && g.DismissedUtc == null, ct);
        if (grant is null) return Results.NotFound();
        (ownerId, noteId) = (grant.SourceOwnerId, grant.SourceNoteId);
    }
    else if (body.NotificationId is { } notificationId)
    {
        // A notification the caller received (a mention, a declined request)
        // is proof they were told this note exists.
        var told = await db.Notifications.FirstOrDefaultAsync(
            n => n.Id == notificationId && n.UserId == uid && n.OwnerId != uid, ct);
        if (told is null) return Results.NotFound();
        (ownerId, noteId) = (told.OwnerId, told.NoteId);
    }
    else return Results.BadRequest(new { error = "Say which shared note or inbox entry this is about." });

    // Gone, or locked since: nothing to grant. Same 404 as "not yours", so this
    // cannot be used to tell the two apart.
    var ownerUid = ownerId.ToString();
    var path = state.PathFor(ownerUid, noteId);
    if (path is null || !state.TryGet(ownerUid, path, out var note) || note is null || note.Trashed)
        return Results.NotFound();
    if (note.Secure) return Results.Json(new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone);

    // Only a share that still works counts: someone whose access ended may ask again.
    var held = await db.Shares.Live(DateTime.UtcNow).FirstOrDefaultAsync(
        s => s.OwnerId == ownerId && s.NoteId == noteId && s.Kind == "user" && s.GranteeUserId == uid, ct);
    if (held is not null && (held.Access == "edit" || access == "view"))
        return Results.Conflict(new { error = "You already have that access." });

    // One open request per person per note. Asking again while one is pending
    // is not an error — it is the same request — and must not ping the owner twice.
    var open = await db.AccessRequests.FirstOrDefaultAsync(
        r => r.OwnerId == ownerId && r.NoteId == noteId && r.RequesterUserId == uid && r.Status == "pending", ct);
    if (open is not null)
    {
        if (access == "edit" && open.Access != "edit") { open.Access = "edit"; await db.SaveChangesAsync(ct); }
        return Results.Ok(new { open.Id, open.Access, open.Status });
    }

    var request = new AccessRequest
    {
        OwnerId = ownerId, NoteId = noteId, RequesterUserId = uid, Access = access,
        Status = "pending", CreatedUtc = DateTime.UtcNow,
    };
    db.AccessRequests.Add(request);
    await db.SaveChangesAsync(ct);
    db.Notifications.Add(new Notification
    {
        UserId = ownerId, Kind = "access_requested", ActorUserId = uid, OwnerId = ownerId,
        NoteId = noteId, Access = access, AccessRequestId = request.Id, CreatedUtc = request.CreatedUtc,
    });
    await db.SaveChangesAsync(ct);

    await hub.Clients.User(ownerUid).SendAsync("AccessRequested", new { request.Id }, ct);
    await hub.Clients.User(ownerUid).SendAsync("NotificationsChanged", ct);
    var owner = await db.Users.FindAsync([ownerId], ct);
    // Who gets this, and over which channel, is decided inside NotifyInBackground — not by whether
    // mail is set up, since a chat channel may be the only one this person has.
    if (owner is not null)
    {
        var who = await db.Users.Where(u => u.Id == uid).Select(u => u.Username).FirstOrDefaultAsync(ct);
        var url = email.LinkOrigin(http.PublicOrigin());
        var verb = access == "edit" ? "edit" : "view";
        var name = string.IsNullOrWhiteSpace(note.Title) ? "Untitled" : note.Title;
        email.NotifyInBackground(owner, NotificationCatalog.AccessRequested,
            $"@{who} is asking to {verb} a note",
            $"@{who} asked for {verb} access to “{name}”.\n\n"
            + $"Approve or decline it in Papyra: {url}/?notifications=1");
    }
    return Results.Ok(new { request.Id, request.Access, request.Status });
})
.WithSummary("Ask a note's owner for access");

// Owner: requests waiting on a decision, newest first.
accessRequests.MapGet("/incoming", async (ClaimsPrincipal user, AppDbContext db, VaultState state, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.AccessRequests.Where(r => r.OwnerId == uid && r.Status == "pending")
        .OrderByDescending(r => r.CreatedUtc).ToListAsync(ct);
    var ids = rows.Select(r => r.RequesterUserId).ToHashSet();
    var people = await db.Users.Where(u => ids.Contains(u.Id))
        .ToDictionaryAsync(u => u.Id, u => new { u.Username, u.Name }, ct);

    var result = new List<object>();
    foreach (var r in rows)
    {
        var path = state.PathFor(uid.ToString(), r.NoteId);
        Note? note = null;
        if (path is not null) state.TryGet(uid.ToString(), path, out note);
        // A request for a note since deleted is moot; leave it out rather than
        // offering to share something that isn't there.
        if (note is null || note.Trashed) continue;
        var who = people.GetValueOrDefault(r.RequesterUserId);
        var current = await db.Shares.Live(DateTime.UtcNow).Where(s => s.OwnerId == uid && s.NoteId == r.NoteId
                && s.Kind == "user" && s.GranteeUserId == r.RequesterUserId)
            .Select(s => s.Access).FirstOrDefaultAsync(ct);
        result.Add(new
        {
            r.Id, r.NoteId, r.Access, r.CreatedUtc,
            title = note.Title,
            requester = who?.Username ?? "?",
            requesterName = who?.Name,
            currentAccess = current,
        });
    }
    return Results.Ok(result);
})
.WithSummary("Access requests waiting on me");

// Owner: approve — creates or upgrades the share. `access` lets the owner grant
// less than was asked for (view instead of edit); never a downgrade of a share
// the requester already holds.
accessRequests.MapPost("/{id:int}/approve", async (
    int id, AccessDecision? body, ClaimsPrincipal user, AppDbContext db, VaultState state,
    IHubContext<NotesHub> hub, EmailSender email, HttpContext http, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var request = await db.AccessRequests.FirstOrDefaultAsync(r => r.Id == id && r.OwnerId == uid, ct);
    if (request is null) return Results.NotFound();
    if (request.Status != "pending") return Results.Conflict(new { error = "That request was already answered." });

    var path = state.PathFor(uid.ToString(), request.NoteId);
    if (path is null || !state.TryGet(uid.ToString(), path, out var note) || note is null || note.Trashed)
        return Results.NotFound(new { error = "That note no longer exists." });
    if (note.Secure) return Results.BadRequest(new { error = "This note is locked. Unlock it before sharing it." });

    var access = (body?.Access ?? request.Access).Trim().ToLowerInvariant() == "edit" ? "edit" : "view";
    var share = await db.Shares.FirstOrDefaultAsync(
        s => s.OwnerId == uid && s.NoteId == request.NoteId && s.Kind == "user" && s.GranteeUserId == request.RequesterUserId, ct);
    if (share is null)
    {
        share = new Share
        {
            NoteId = request.NoteId, OwnerId = uid, Kind = "user", Access = access,
            GranteeUserId = request.RequesterUserId, CreatedUtc = DateTime.UtcNow,
        };
        db.Shares.Add(share);
    }
    else if (share.IsExpired(DateTime.UtcNow))
    {
        // Their access had ended and the owner is saying yes to more: reinstate it.
        share.Access = access;
        share.ExpiresUtc = null;
        share.CreatedUtc = DateTime.UtcNow;
        share.SharedByUserId = null;
    }
    else if (access == "edit") share.Access = "edit";

    request.Status = "approved";
    request.ResolvedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);

    if (await db.Users.FindAsync([request.RequesterUserId], ct) is { } requester)
        await AnnounceShare(db, hub, email, http, requester, user, uid, request.NoteId, note.Title, share.Access, "access_approved", ct, request.Id);
    return Results.Ok(new { request.Id, request.Status, access = share.Access });
})
.WithSummary("Approve an access request");

accessRequests.MapPost("/{id:int}/deny", async (
    int id, ClaimsPrincipal user, AppDbContext db, IHubContext<NotesHub> hub, EmailSender email, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var request = await db.AccessRequests.FirstOrDefaultAsync(r => r.Id == id && r.OwnerId == uid, ct);
    if (request is null) return Results.NotFound();
    if (request.Status != "pending") return Results.Conflict(new { error = "That request was already answered." });
    request.Status = "denied";
    request.ResolvedUtc = DateTime.UtcNow;
    db.Notifications.Add(new Notification
    {
        UserId = request.RequesterUserId, Kind = "access_denied", ActorUserId = uid, OwnerId = uid,
        NoteId = request.NoteId, Access = request.Access, AccessRequestId = request.Id,
        CreatedUtc = DateTime.UtcNow,
    });
    await db.SaveChangesAsync(ct);
    // The requester's button goes back to "Request", and their tray says so.
    await hub.Clients.User(request.RequesterUserId.ToString()).SendAsync("SharesChanged", ct);
    await hub.Clients.User(request.RequesterUserId.ToString()).SendAsync("NotificationsChanged", ct);
    // No title: a declined requester was never let into the note.
    if (await db.Users.FindAsync([request.RequesterUserId], ct) is { } requester)
        email.NotifyInBackground(requester, NotificationCatalog.AccessAnswered,
            $"@{user.Identity?.Name} declined your request",
            $"@{user.Identity?.Name} declined your request to see one of their notes. You can ask again later from the mention.");
    return Results.NoContent();
})
.WithSummary("Decline an access request");

// Public: read a link-shared note (enforces expiry + view cap, counts the view).
//
// A view is a page load, not a request. The page sends a random id minted once
// per load (X-Papyra-View); the first read answered for it hands back a signed,
// HttpOnly cookie naming that id, and repeat requests from the SAME load (React
// remounts, a retry) don't count again. A reload mints a new id, so it is a new
// view — a "view once" link refuses it. (This used to be an hour-long grace
// cookie per browser, which let a view-once link be reloaded as often as the
// reader liked.) No header — curl, an old client — counts every request.
// The cookie is Data-Protection-signed, so it can't be minted to dodge a limit.
app.MapGet("/api/shared/{token}", async (
    string token, HttpContext http, IDataProtectionProvider dataProtection, AppDbContext db,
    VaultState state, MarkdownStorageService storage, EmailSender email,
    VaultObserverOptions vault, ILoggerFactory lf, IHubContext<NotesHub> hub, CancellationToken ct) =>
{
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Token == token && s.Kind == "link", ct);
    if (share is null) return Results.NotFound();
    if (share.ExpiresUtc is { } exp && exp < DateTime.UtcNow)
        return Results.Json(new { error = "This link has expired." }, statusCode: StatusCodes.Status410Gone);

    var viewer = dataProtection.CreateProtector("Papyra.SharedLinkView.v2").ToTimeLimitedDataProtector();
    var cookieName = $"papyra_view_{share.Id}";
    var viewId = http.Request.Headers["X-Papyra-View"].ToString();
    if (viewId.Length is 0 or > 64) viewId = string.Empty;
    var visit = $"{share.Id}:{token}:{viewId}";
    var counted = false;
    if (viewId.Length > 0 && http.Request.Cookies.TryGetValue(cookieName, out var cookie))
    {
        try { counted = viewer.Unprotect(cookie) == visit; }
        catch (System.Security.Cryptography.CryptographicException) { /* expired or forged: a new view */ }
    }

    if (!counted && share.MaxViews is { } mv && share.ViewCount >= mv)
        return Results.Json(new { error = "This link has reached its view limit." }, statusCode: StatusCodes.Status410Gone);

    var note = await storage.ReadAsync(OwnerNotePath(state, vault, lf, share.OwnerId.ToString(), share.NoteId), ct);
    if (note is null) return Results.NotFound();
    if (note.Secure) return Results.Json(
        new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone);

    // Counted only once the note is actually being handed over, so a refused
    // read doesn't burn one of a limited-view link's views.
    if (!counted)
    {
        share.ViewCount++;
        await db.SaveChangesAsync(ct);
        // The owner's share dialog shows "3/5": tell it, so the count moves as
        // the link is opened rather than on the dialog's next load.
        await hub.Clients.User(share.OwnerId.ToString()).SendAsync("ShareViewed",
            new { noteId = share.NoteId, shareId = share.Id, views = share.ViewCount }, ct);
        var lifetime = TimeSpan.FromMinutes(30);
        if (viewId.Length > 0) http.Response.Cookies.Append(cookieName, viewer.Protect(visit, lifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = $"{http.BasePath()}/api/shared/{token}",
            MaxAge = lifetime,
        });
    }
    // Who is sharing it, and how many times the link has been opened (this
    // visit included) — the page says both, so a reader knows whose words these
    // are and how many views a limited link has left.
    var sharer = await db.Users.Where(u => u.Id == share.OwnerId)
        .Select(u => new { u.Username, u.Name }).FirstOrDefaultAsync(ct);
    return Results.Ok(new
    {
        note.Title, note.Body, note.Color, access = share.Access,
        // An anonymous reader has no roster to tell "@bea" on this Papyra from
        // "@bea" on another, so the handle carries the instance's domain —
        // usernames are unique per installation, the pair is unique everywhere.
        sharedBy = sharer is null ? null : new
        {
            sharer.Username, sharer.Name,
            handle = $"{sharer.Username}@{InstanceDomain(email, http)}",
        },
        views = share.ViewCount,
        maxViews = share.MaxViews,
    });
});

// Public: edit a link-shared note (only when access == edit; doesn't count a view).
app.MapPut("/api/shared/{token}", async (
    string token, SharedBodyWrite body, AppDbContext db, VaultState state, MarkdownStorageService storage,
    WriteRing writeRing, SearchIndexService search, SnapshotService snapshots,
    IConfiguration config, IHostEnvironment env, IHubContext<NotesHub> hub,
    VaultObserverOptions vault, ILoggerFactory lf, ICollabEngine collab, NoteWriteLocks writeLocks,
    RenamePropagationService renames, CancellationToken ct) =>
{
    var share = await db.Shares.FirstOrDefaultAsync(s => s.Token == token && s.Kind == "link", ct);
    if (share is null) return Results.NotFound();
    if (share.ExpiresUtc is { } exp && exp < DateTime.UtcNow)
        return Results.Json(new { error = "This link has expired." }, statusCode: StatusCodes.Status410Gone);
    if (share.Access != "edit") return Results.Forbid();
    return await ApplySharedEdit(share.OwnerId.ToString(), share.NoteId, body, db,
        state, storage, writeRing, search, snapshots, config, env, hub, vault, lf, collab, writeLocks, renames, ct);
});

// ── Search ────────────────────────────────────────────────────────────────────
// Relevance-ranked full-text search over the Lucene index. The index stores only
// metadata; snippets are highlighted against the live body in VaultState.
app.MapGet("/api/search", (string? q, ClaimsPrincipal user, SearchIndexService search, VaultState state, JournalSettings journalPrefs) =>
{
    if (string.IsNullOrWhiteSpace(q)) return Results.Ok(Array.Empty<object>());

    var uid = Uid(user);
    // Locked titles aren't in the index (it's on disk; they're encrypted there),
    // so they're matched here, against the vault in memory, and merged in.
    var hideJournal = IsApiKey(user) || !journalPrefs.IsEnabled(uid);
    var hits = search.Search(uid, q, skip: hideJournal ? JournalPaths.IsJournalId : null)
        .ToDictionary(h => h.Id, StringComparer.Ordinal);
    foreach (var t in search.MatchTitles(q, state.SnapshotAll(uid).Where(n => n.Secure && !n.Trashed)))
        hits[t.Id] = hits.TryGetValue(t.Id, out var h) ? h with { Score = h.Score + t.Score } : t;
    // A script on a key never finds the journal through the notes search; neither does
    // anyone who switched their journal off (the index itself is left as it is).
    if (hideJournal)
        foreach (var hitId in hits.Keys.ToList())
            if (JournalPaths.IsJournalId(hitId)) hits.Remove(hitId);
    var results = hits.Values.OrderByDescending(h => h.Score).Select(hit =>
    {
        var note = state.PathFor(uid, hit.Id) is { } p && state.TryGet(uid, p, out var n) ? n : null;
        // A secure note stays findable by title, but its body must never leak
        // through a search snippet — that would defeat the unlock gate.
        var snippet = note is not null && !note.Secure ? search.BuildSnippet(q, note.Body) : string.Empty;
        var title = note?.Secure == true ? note.Title : hit.Title;
        return new { id = hit.Id, title, snippet, score = hit.Score, secure = note?.Secure ?? false, kind = note?.Kind ?? "note" };
    }).ToArray();

    return Results.Ok(results);
}).RequireAuthorization();

// ── Semantic search (local embeddings) ────────────────────────────────────────
// Meaning-based retrieval: the query is embedded and compared by cosine similarity
// against the note chunks, so "marketing spend" can surface an "Advertising budget"
// note that shares no keywords. Falls back to nothing when Ollama is absent —
// callers should keep using /api/search for keyword results.
app.MapGet("/api/search/semantic", async (
    string? q, int? take, ClaimsPrincipal user, EmbeddingService embeddings,
    VaultState state, JournalSettings journalPrefs, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(q)) return Results.Ok(Array.Empty<object>());

    var uid = Uid(user);
    var hits = await embeddings.SearchAsync(uid, q, Math.Clamp(take ?? 5, 1, 25), ct);
    if (!journalPrefs.IsEnabled(uid)) hits = hits.Where(h => !JournalPaths.IsJournalId(h.NoteId)).ToList();
    return Results.Ok(hits.Select(h =>
    {
        var note = state.PathFor(uid, h.NoteId) is { } p && state.TryGet(uid, p, out var n) ? n : null;
        return new { id = h.NoteId, title = note?.Title ?? string.Empty, snippet = h.Text, score = h.Score };
    }));
}).RequireAuthorization().RequireAiFeature(aiEnabled);

// ── Conversational RAG ────────────────────────────────────────────────────────
// Ask a question of your own notes. The prompt is embedded, the closest chunks are
// retrieved, and a local LLM answers grounded in them. Responds as newline-delimited
// JSON so the client can render citations immediately and stream the answer:
//   {"type":"citations", ...} → {"type":"token", ...}* → {"type":"done"}
// Secure notes are never embedded, so they can never be retrieved into an answer.
// Earlier turns handed to the model with a follow-up. Enough for "what about the
// second one?" to resolve, few enough that a long thread cannot crowd the notes
// out of the context window — the notes are what it is supposed to answer from.
const int AiChatHistoryTurns = 8;

app.MapPost("/api/ai/chat", async (
    AiChatRequest body, ClaimsPrincipal user, RagChatService rag, AiClient ai,
    AppDbContext db, HttpContext http, CancellationToken ct) =>
{
    var question = body.Question?.Trim();
    if (string.IsNullOrWhiteSpace(question))
        return Results.BadRequest(new { error = "A question is required." });

    var uid = int.Parse(Uid(user));

    // An existing thread must belong to the caller. Someone else's conversation
    // is a transcript of their notes, so this is the same boundary as the notes
    // themselves — a wrong id is "not found", never someone else's history.
    ChatSession? session = null;
    if (body.SessionId is { } sid)
    {
        session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == sid && s.UserId == uid, ct);
        if (session is null) return Results.NotFound(new { error = "That conversation no longer exists." });
    }

    // Earlier turns, so a follow-up can say "the second one" and mean something.
    // Capped: the whole thread would eventually outgrow the model's context, and
    // the recent turns are the ones a follow-up refers to.
    var history = session is null
        ? []
        : await db.ChatMessages
            .Where(m => m.SessionId == session.Id)
            .OrderByDescending(m => m.Id)
            .Take(AiChatHistoryTurns)
            .Select(m => new ChatTurn(m.Role, m.Content))
            .ToListAsync(ct);
    history.Reverse();

    var citations = await rag.RetrieveAsync(Uid(user), question, ct);

    // Started here rather than after the answer: a conversation that the model
    // fails to answer is still a conversation the person had, and losing the
    // question they typed would be worse than an empty reply.
    //
    // The probe costs a request to the backend, so it happens at most once: a new
    // thread needs it to record what answered, and a failed answer needs it to
    // explain itself. A follow-up that works asks nothing extra.
    AiStatus? status = null;
    if (session is null)
    {
        status = await ai.ProbeAsync(ct);
        session = new ChatSession
        {
            UserId = uid,
            Title = ChatTitle(question),
            Model = status.ChatModel,
            Provider = status.ChatProvider,
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(ct);
    }

    db.ChatMessages.Add(new ChatMessage { SessionId = session.Id, Role = "user", Content = question });
    session.UpdatedUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);

    http.Response.ContentType = "application/x-ndjson";
    var writer = new StreamWriter(http.Response.Body);

    // The session frame comes first so the panel can adopt a brand-new thread
    // before a single token arrives.
    await writer.WriteLineAsync(JsonSerializer.Serialize(new
    {
        type = "session",
        sessionId = session.Id,
        title = session.Title,
    }));
    await writer.WriteLineAsync(JsonSerializer.Serialize(new
    {
        type = "citations",
        citations = citations.Select(c => new { noteId = c.NoteId, title = c.Title, snippet = c.Snippet, score = c.Score }),
    }));
    await writer.FlushAsync(ct);

    var any = false;
    var answer = new System.Text.StringBuilder();
    await foreach (var token in rag.StreamAnswerAsync(question, citations, history, ct))
    {
        any = true;
        answer.Append(token);
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { type = "token", value = token }));
        await writer.FlushAsync(ct); // flush per token so the UI streams
    }

    if (any)
    {
        db.ChatMessages.Add(new ChatMessage
        {
            SessionId = session.Id,
            Role = "assistant",
            Content = answer.ToString(),
            // What the answer was based on at the time. The note may since have
            // changed or gone; the citation is a record, not a live link.
            CitationsJson = JsonSerializer.Serialize(citations.Select(c => new
            {
                noteId = c.NoteId, title = c.Title, snippet = c.Snippet, score = c.Score,
            })),
        });
        session.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    // No tokens at all means the backend wasn't reachable. Ask it *why* and pass
    // that on — "no model is installed" and "your API key was rejected" need
    // different things from the user, and a bare "unavailable" tells them neither.
    string? failure = null;
    if (!any)
    {
        status ??= await ai.ProbeAsync(ct);
        // A configured-looking provider that still returns nothing is almost
        // always a rejected key or a model name that doesn't exist — neither of
        // which the probe can see without spending a request.
        failure = status.Reason
            ?? $"The {status.ChatProvider} backend accepted the request but returned nothing. "
             + "Check the API key and the model name in Server settings → AI.";
    }

    await writer.WriteLineAsync(JsonSerializer.Serialize(new { type = "done", error = failure }));
    await writer.FlushAsync(ct);
    return Results.Empty;
}).RequireAuthorization().RequireAiFeature(aiEnabled);

// ── AI: conversations ─────────────────────────────────────────────────────────
// A person's conversations with the assistant are a transcript of their own
// notes, so every route here is scoped to the caller and a wrong id is "not
// found" rather than somebody else's thread.
var chats = app.MapGroup("/api/ai/sessions").RequireAuthorization().WithTags("AI").RequireAiFeature(aiEnabled);

chats.MapGet("/", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var rows = await db.ChatSessions
        .Where(s => s.UserId == uid)
        .OrderByDescending(s => s.UpdatedUtc)
        .Select(s => new
        {
            s.Id,
            s.Title,
            s.Model,
            s.Provider,
            s.CreatedUtc,
            s.UpdatedUtc,
            messageCount = db.ChatMessages.Count(m => m.SessionId == s.Id),
        })
        .ToListAsync(ct);
    return Results.Ok(rows);
});

chats.MapGet("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == uid, ct);
    if (session is null) return Results.NotFound();

    var messages = await db.ChatMessages
        .Where(m => m.SessionId == id)
        .OrderBy(m => m.Id)
        .Select(m => new { m.Id, m.Role, m.Content, m.CitationsJson, m.CreatedUtc })
        .ToListAsync(ct);

    return Results.Ok(new
    {
        session.Id, session.Title, session.Model, session.Provider, session.UpdatedUtc,
        messages = messages.Select(m => new
        {
            m.Id, m.Role, m.Content, m.CreatedUtc,
            // Parsed here so the client never has to know it was stored as text.
            citations = string.IsNullOrWhiteSpace(m.CitationsJson)
                ? (JsonElement?)null
                : JsonSerializer.Deserialize<JsonElement>(m.CitationsJson),
        }),
    });
});

chats.MapPatch("/{id:int}", async (
    int id, ChatSessionRename body, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == uid, ct);
    if (session is null) return Results.NotFound();

    var title = body.Title?.Trim();
    if (string.IsNullOrWhiteSpace(title)) return Results.BadRequest(new { error = "A name is required." });

    session.Title = title.Length > 120 ? title[..120] : title;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { session.Id, session.Title });
});

chats.MapDelete("/{id:int}", async (int id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
{
    var uid = int.Parse(Uid(user));
    var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == uid, ct);
    if (session is null) return Results.NotFound();

    // The messages go with it. A conversation is the unit a person deletes, and
    // orphaned turns would be a transcript nobody can reach but the disk keeps.
    await db.ChatMessages.Where(m => m.SessionId == id).ExecuteDeleteAsync(ct);
    db.ChatSessions.Remove(session);
    await db.SaveChangesAsync(ct);
    return Results.NoContent();
});

// ── AI: status, configuration and model download ──────────────────────────────
// The status probe is what lets the assistant explain itself instead of silently
// returning nothing: it reports whether the configured backend can actually answer
// and, when it can't, a sentence the user can act on.
app.MapGet("/api/ai/status", async (AiClient ai, CancellationToken ct) =>
    Results.Ok(await ai.ProbeAsync(ct)))
    .RequireAuthorization()
    .WithTags("AI")
    .WithSummary("Whether the assistant can answer, and why not")
    .RequireAiFeature(aiEnabled);

// The models a user may download when no local model is present. Static metadata,
// so any signed-in user can read it to render the picker; pulling is admin-only.
app.MapGet("/api/ai/models", () => Results.Ok(AiClient.ChatModelChoices))
    .RequireAuthorization()
    .WithTags("AI")
    .WithSummary("Downloadable local models")
    .RequireAiFeature(aiEnabled);

// Admin AI configuration. API keys are write-only over this API — the server says
// whether one is stored, never what it is — the same contract as SSO and SMTP.
var aiAdmin = app.MapGroup("/api/ai/config")
    .RequireAuthorization(p => p.RequireRole("Admin"))
    .WithTags("Admin")
    .RequireAiFeature(aiEnabled);

aiAdmin.MapGet("/", async (AiClient ai, CancellationToken ct) =>
{
    var s = await ai.SettingsAsync(ct);
    return Results.Ok(new
    {
        chatProvider = AiClient.ProviderName(s.ChatProvider),
        embedProvider = AiClient.ProviderName(s.EmbedProvider),
        ollamaBaseUrl = s.OllamaBaseUrl,
        ollamaChatModel = s.OllamaChatModel,
        ollamaEmbedModel = s.OllamaEmbedModel,
        openAiBaseUrl = s.OpenAiBaseUrl,
        openAiChatModel = s.OpenAiChatModel,
        openAiEmbedModel = s.OpenAiEmbedModel,
        anthropicChatModel = s.AnthropicChatModel,
        hasOpenAiKey = !string.IsNullOrWhiteSpace(s.OpenAiKey),
        hasAnthropicKey = !string.IsNullOrWhiteSpace(s.AnthropicKey),
    });
});

aiAdmin.MapPut("/", async (AiConfigWrite body, InstanceConfigStore config, CancellationToken ct) =>
{
    var chat = AiClient.ParseProvider(body.ChatProvider, AiProviderKind.Ollama);
    var embed = AiClient.ParseProvider(body.EmbedProvider, AiProviderKind.Ollama);

    // Anthropic publishes no embeddings endpoint, so it can never serve semantic
    // search. Refuse rather than accept a setting that would quietly stop indexing.
    if (embed == AiProviderKind.Anthropic)
        return Results.BadRequest(new { error = "Anthropic does not offer embeddings. Choose Ollama or OpenAI for semantic search." });

    // Refuse to switch to a provider that cannot work — otherwise the assistant
    // advertises itself as ready and dead-ends on the first question.
    var keyingOpenAi = body.OpenAiKey is { Length: > 0 };
    var keyingAnthropic = body.AnthropicKey is { Length: > 0 };
    if (chat == AiProviderKind.OpenAi && !keyingOpenAi && !config.Has(AiKeys.OpenAiKey))
        return Results.BadRequest(new { error = "An OpenAI API key is required to use OpenAI." });
    if (chat == AiProviderKind.Anthropic && !keyingAnthropic && !config.Has(AiKeys.AnthropicKey))
        return Results.BadRequest(new { error = "An Anthropic API key is required to use Anthropic." });
    if (embed == AiProviderKind.OpenAi && !keyingOpenAi && !config.Has(AiKeys.OpenAiKey))
        return Results.BadRequest(new { error = "An OpenAI API key is required to use OpenAI embeddings." });

    var ollamaUrl = body.OllamaBaseUrl?.Trim() ?? string.Empty;
    if (ollamaUrl.Length > 0 && !Uri.TryCreate(ollamaUrl, UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "Ollama base URL must be an absolute URL." });
    var openAiUrl = body.OpenAiBaseUrl?.Trim() ?? string.Empty;
    if (openAiUrl.Length > 0 && !Uri.TryCreate(openAiUrl, UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "OpenAI base URL must be an absolute URL." });

    var values = new Dictionary<string, string?>
    {
        [AiKeys.ChatProvider] = AiClient.ProviderName(chat),
        [AiKeys.EmbedProvider] = AiClient.ProviderName(embed),
        [AiKeys.OllamaBaseUrl] = ollamaUrl,
        [AiKeys.OllamaChatModel] = body.OllamaChatModel?.Trim() ?? string.Empty,
        [AiKeys.OllamaEmbedModel] = body.OllamaEmbedModel?.Trim() ?? string.Empty,
        [AiKeys.OpenAiBaseUrl] = openAiUrl,
        [AiKeys.OpenAiChatModel] = body.OpenAiChatModel?.Trim() ?? string.Empty,
        [AiKeys.OpenAiEmbedModel] = body.OpenAiEmbedModel?.Trim() ?? string.Empty,
        [AiKeys.AnthropicChatModel] = body.AnthropicChatModel?.Trim() ?? string.Empty,
    };
    // Only overwrite a key when one was supplied, so saving the form with the
    // field left blank keeps the stored value.
    if (body.OpenAiKey is not null) values[AiKeys.OpenAiKey] = body.OpenAiKey.Trim();
    if (body.AnthropicKey is not null) values[AiKeys.AnthropicKey] = body.AnthropicKey.Trim();

    await config.SetAsync(values, ct);
    return Results.NoContent();
})
    .WithSummary("Configure the AI provider (admin)")
    .WithDescription(
        "Selects the chat and embedding backends and stores their API keys. Takes " +
        "effect immediately — AiClient re-reads its settings when the config version bumps.");

// Download a model into Ollama, streaming progress as NDJSON so the UI can show a
// real bar. Admin-only: it writes gigabytes to the host's disk.
app.MapPost("/api/ai/pull", async (
    AiPullRequest body, AiClient ai, InstanceConfigStore config, HttpContext http, CancellationToken ct) =>
{
    var model = body.Model?.Trim();
    if (string.IsNullOrWhiteSpace(model))
        return Results.BadRequest(new { error = "A model name is required." });

    // Only the curated choices may be pulled: the model name reaches a local
    // daemon that will fetch and execute whatever it is told to.
    if (!AiClient.ChatModelChoices.Any(c => c.Model == model) && model != AiClient.DefaultEmbedModel)
        return Results.BadRequest(new { error = "That model isn't one of the offered downloads." });

    http.Response.ContentType = "application/x-ndjson";
    var writer = new StreamWriter(http.Response.Body);

    async Task<bool> PullAsync(string target, string phase)
    {
        await foreach (var frame in ai.PullModelAsync(target, ct))
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                phase,
                status = frame.Status,
                completed = frame.Completed,
                total = frame.Total,
                error = frame.Error,
            }));
            await writer.FlushAsync(ct); // flush per frame so the bar actually moves
            if (frame.Error is not null) return false;
        }
        return true;
    }

    // One click has to leave the user with a working assistant, not a downloaded
    // file they then have to go and switch on. So: fetch the model, fetch the
    // embedding model that search needs, then make it the active one.
    var ok = await PullAsync(model, "answering");
    if (ok) ok = await PullAsync(AiClient.DefaultEmbedModel, "search");

    if (ok)
    {
        await config.SetAsync(new Dictionary<string, string?>
        {
            [AiKeys.ChatProvider] = AiClient.ProviderName(AiProviderKind.Ollama),
            [AiKeys.EmbedProvider] = AiClient.ProviderName(AiProviderKind.Ollama),
            [AiKeys.OllamaChatModel] = model,
            [AiKeys.OllamaEmbedModel] = AiClient.DefaultEmbedModel,
        }, ct);

        await writer.WriteLineAsync(JsonSerializer.Serialize(new
        {
            phase = "ready", status = "ready", completed = 0L, total = 0L, error = (string?)null,
        }));
        await writer.FlushAsync(ct);
    }
    return Results.Empty;
})
    .RequireAuthorization(p => p.RequireRole("Admin"))
    .WithTags("Admin")
    .WithSummary("Download a local model (admin)")
    .RequireAiFeature(aiEnabled);

// Rebuild the whole semantic index from the vault (vectors are a disposable cache).
app.MapPost("/api/system/rebuild-embeddings", (
    ClaimsPrincipal user, VaultState state, EmbeddingService embeddings) =>
{
    var uid = Uid(user);
    var queued = 0;
    foreach (var note in state.SnapshotDesk(uid).Where(n => !n.Trashed && !n.Secure))
    {
        embeddings.Enqueue(uid, note.Id, note.Body);
        queued++;
    }
    return Results.Ok(new { queued });
}).RequireAuthorization().RequireAiFeature(aiEnabled);

// ── System: nuclear index rebuild ──────────────────────────────────────────────
// Wipe the disposable caches and rebuild them from the .md files (the authority).
// Broadcasts SystemRebuilding so clients can show a spinner while it runs.
// Run the nightly orphan sweep now: unreferenced media moves to the tenant's
// .trash (never a hard delete). Admin-only because the sweep spans every tenant.
app.MapPost("/api/system/prune-media", (OrphanPruneService prune) =>
    Results.Ok(new { moved = prune.PruneNow() }))
    .RequireAuthorization(p => p.RequireRole("Admin"))
    .WithTags("System")
    .WithSummary("Prune unreferenced media now (admin)")
    .WithDescription(
        "Moves media files that no live note references into the owning tenant's " +
        ".trash and reports how many moved. Same sweep the nightly background " +
        "service runs; nothing is deleted outright.");

app.MapPost("/api/system/rebuild-index", async (
    ClaimsPrincipal user,
    SearchRebuilder rebuilder,
    IHubContext<NotesHub> hub,
    CancellationToken ct) =>
{
    await hub.Clients.All.SendAsync("SystemRebuilding", ct);
    return Results.Ok(new { rebuilt = await rebuilder.RebuildUserAsync(Uid(user), ct) });
}).RequireAuthorization();

// ── Media ────────────────────────────────────────────────────────────────────
// Upload, originals, thumbnails and metadata — for the owner, for sharees and
// for share links — live in Features/MediaEndpoints.cs.
app.MapMedia();
app.MapTranscription();
var speechModels = app.Services.GetRequiredService<SpeechModelService>();
speechModels.Ready += atStart =>
{
    if (atStart) app.Services.GetRequiredService<MediaJobQueue>().ScanAll(app.Lifetime.ApplicationStopping);
};
app.MapNoteExport();
app.MapInstanceBackup();

// ── Import / Export ───────────────────────────────────────────────────────────
// Import parks the uploaded archive on disk and hands it to the background queue,
// answering 202 with a job id; the SPA tracks progress via SignalR "ImportProgress".
// Export streams a zip of the caller's notes dir (deleted on close).
app.MapPost("/api/import/{provider}", async (
    string provider,
    IFormFile file,
    ClaimsPrincipal user,
    ImportService import,
    CancellationToken ct) =>
{
    if (file is null || file.Length == 0) return Results.BadRequest(new { error = "No file." });

    provider = provider.Trim().ToLowerInvariant();
    if (provider is not ("obsidian" or "keep" or "dayone" or "journal"))
        return Results.BadRequest(new { error = "Unknown provider. Use 'obsidian', 'keep', 'dayone' or 'journal'." });

    // Park the upload so the worker (not this request) owns the long parse.
    var tmp = Path.Combine(Path.GetTempPath(), $"papyra-import-{Guid.NewGuid():N}.zip");
    await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        await file.CopyToAsync(fs, ct);
        await fs.FlushAsync(ct);
    }

    var status = import.Enqueue(Uid(user), provider, tmp);
    if (status is null)
    {
        File.Delete(tmp);
        return Results.Conflict(new { error = "An import is already running. Wait for it to finish." });
    }
    return Results.Accepted(value: status);
})
.RequireAuthorization()
.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(importMaxBytes))
.WithFormOptions(multipartBodyLengthLimit: importMaxBytes)
.DisableAntiforgery();

// The caller's running import (or the last one's summary) — lets the Settings page
// resume the progress bar after navigating away. 204 when there's never been one.
app.MapGet("/api/import/status", (ClaimsPrincipal user, ImportService import) =>
    import.StatusFor(Uid(user)) is { } status ? Results.Ok(status) : Results.NoContent())
.RequireAuthorization();

// Dashboard quick-import: drag one or more .md/.txt files onto the grid. Each becomes
// a new note immediately (synchronous, small files) — sanitized, titled from the
// first heading or filename, and written through the atomic markdown engine.
app.MapPost("/api/import/quick", async (
    HttpRequest request,
    ClaimsPrincipal user,
    VaultState state,
    MarkdownStorageService storage,
    WriteRing writeRing,
    SearchIndexService search,
    VaultObserverOptions vault,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart upload." });
    var form = await request.ReadFormAsync(ct);
    if (form.Files.Count == 0) return Results.BadRequest(new { error = "No files." });

    var uid = Uid(user);
    var notesDir = vault.UserNotesDir(uid);
    Directory.CreateDirectory(notesDir);
    var guard = loggerFactory.CreateLogger("PathGuard");
    const long maxBytes = 2 * 1024 * 1024;

    var imported = new List<object>();
    // Skipping silently left the UI saying "Imported 0 notes" with no reason —
    // report what was dropped and why so the drop-zone can say so.
    var skipped = new List<object>();
    foreach (var file in form.Files)
    {
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not (".md" or ".txt"))
        { skipped.Add(new { file = file.FileName, reason = "Only .md and .txt files can be imported." }); continue; }
        if (file.Length == 0)
        { skipped.Add(new { file = file.FileName, reason = "File is empty." }); continue; }
        if (file.Length > maxBytes)
        { skipped.Add(new { file = file.FileName, reason = $"Larger than the {maxBytes / (1024 * 1024)} MB limit." }); continue; }

        string raw;
        using (var reader = new StreamReader(file.OpenReadStream()))
            raw = await reader.ReadToEndAsync(ct);

        var body = QuickImport.Sanitize(raw);
        var id = Guid.NewGuid().ToString();
        var note = new Note
        {
            Id = id,
            Title = QuickImport.TitleFrom(body, file.FileName),
            Body = body,
            Updated = DateTime.UtcNow,
        };

        var path = PathGuard.ResolveAndVerify(notesDir, $"{id}.md", guard);
        writeRing.Mark(path);
        await storage.WriteAsync(path, note, ct);
        state.Upsert(uid, path, note);
        search.IndexNote(uid, note);
        imported.Add(new { id, note.Title });
    }

    return Results.Ok(new { imported, skipped });
})
.RequireAuthorization()
.DisableAntiforgery();

// ── Delete my account ─────────────────────────────────────────────────────────
// The one irreversible thing a person can do here, so it asks for everything:
//   • the account password,
//   • an open vault (PIN or biometric, X-Unlock-Token),
//   • a 6-digit code emailed to the account (so a stolen session plus a guessed
//     password is still not enough),
//   • their username typed out, and
//   • a password that has not changed in the last 24 hours (so whoever just
//     took the account over can't immediately erase the evidence).
// Even then it only SCHEDULES deletion a week out (AccountDeletion). Until
// then the account can sign in to cancel, and is emailed daily.
var accountDelete = app.MapGroup("/api/account/delete").RequireAuthorization().WithTags("Account")
    .AddEndpointFilter(async (ctx, next) =>
        IsApiKey(ctx.HttpContext.User)
            ? Results.Json(new { error = "Account deletion needs you signed in, not an API key." },
                statusCode: StatusCodes.Status403Forbidden)
            : await next(ctx));

accountDelete.MapGet("/", async (ClaimsPrincipal principal, AppDbContext db, EmailSender email, TotpService totp, CancellationToken ct) =>
{
    var me = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (me is null) return Results.NotFound();
    var hasTotp = await totp.HasAnyAsync(me.Id, ct);
    var blockers = new List<string>();
    if (me.PasswordChangedUtc is { } changed && DateTime.UtcNow - DateTime.SpecifyKind(changed, DateTimeKind.Utc) < AccountDeletion.MinPasswordAge)
        blockers.Add($"Your password was changed less than 24 hours ago. You can delete the account after {DateTime.SpecifyKind(changed, DateTimeKind.Utc).Add(AccountDeletion.MinPasswordAge):u}.");
    if (string.IsNullOrEmpty(me.VaultPinHash)) blockers.Add("Set a vault PIN first (Settings → Security) — it is one of the checks.");
    // A code confirms it: the authenticator's, or one emailed to the account.
    if (!hasTotp)
    {
        if (string.IsNullOrWhiteSpace(me.Email)) blockers.Add("Set up an authenticator app (Settings → Security) or add an email address — a code confirms it.");
        else if (!email.IsConfigured) blockers.Add("Set up an authenticator app (Settings → Security) — this Papyra can't email you a code.");
    }
    if (me.Role == "Admin" && await db.Users.CountAsync(u => u.Role == "Admin" && u.Id != me.Id && u.DeletionScheduledUtc == null, ct) == 0)
        blockers.Add("You're the only administrator. Make someone else an admin first.");
    return Results.Ok(new
    {
        scheduledUtc = me.DeletionScheduledUtc is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : (DateTime?)null,
        blockers,
        graceDays = (int)AccountDeletion.GracePeriod.TotalDays,
        totp = hasTotp,
        canEmail = email.IsConfigured && !string.IsNullOrWhiteSpace(me.Email),
    });
});

accountDelete.MapPost("/code", async (
    AccountDeletePassword body, ClaimsPrincipal principal, HttpContext http, AppDbContext db, EmailSender email,
    LoginThrottle throttle, CancellationToken ct) =>
{
    var me = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (me is null) return Results.NotFound();
    var key = $"delete:{me.Username}";
    if (throttle.IsLockedOut(key)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);
    if (string.IsNullOrEmpty(body.Password) || !BCrypt.Net.BCrypt.Verify(body.Password, me.PasswordHash))
    {
        throttle.RecordFailure(key);
        return Results.Json(new { error = "That password isn't right.", field = "password" }, statusCode: 401);
    }
    if (string.IsNullOrWhiteSpace(me.Email) || !email.IsConfigured)
        return Results.BadRequest(new { error = "A confirmation code can't be emailed to this account." });

    var code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    db.AuthTokens.RemoveRange(db.AuthTokens.Where(t => t.UserId == me.Id && t.Kind == "account-delete"));
    db.AuthTokens.Add(new AuthToken
    {
        TokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{me.Id}:{code}"))),
        Kind = "account-delete",
        UserId = me.Id,
        Email = me.Email,
        Username = me.Username,
        ExpiresUtc = DateTime.UtcNow.AddMinutes(10),
    });
    await db.SaveChangesAsync(ct);

    var sent = await email.SendAsync(me.Email, $"{code} is your code to delete your Papyra account",
        $"Someone — hopefully you — started deleting the Papyra account @{me.Username}.\n\n"
        + $"Your confirmation code is {code}. It works once, for 10 minutes.\n\n"
        + "If this wasn't you, don't share the code: change your password and vault PIN now.",
        [
            new EmailDetail("Code", code),
            new EmailDetail("Requested from", http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
            new EmailDetail("Browser / device", http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : "unknown"),
        ], ct);
    return sent.Sent
        ? Results.Ok(new { sentTo = MaskEmail(me.Email) })
        : Results.BadRequest(new { error = "The code couldn't be emailed. Try again shortly." });
}).RequireRateLimiting(AuthRateLimit);

accountDelete.MapPost("/", async (
    AccountDeleteRequest body, ClaimsPrincipal principal, HttpContext http, AppDbContext db, EmailSender email,
    LoginThrottle throttle, UnlockTokenStore unlockTokens, TotpService totp, CancellationToken ct) =>
{
    var uid = Uid(principal);
    var me = await db.Users.FindAsync([int.Parse(uid)], ct);
    if (me is null) return Results.NotFound();
    if (me.DeletionScheduledUtc is not null) return Results.Conflict(new { error = "Deletion is already scheduled." });
    var key = $"delete:{me.Username}";
    if (throttle.IsLockedOut(key)) return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: 429);

    if (!string.Equals(body.ConfirmUsername?.Trim(), me.Username, StringComparison.Ordinal))
        return Results.BadRequest(new { error = "Type your username exactly to confirm.", field = "confirm" });
    if (string.IsNullOrEmpty(body.Password) || !BCrypt.Net.BCrypt.Verify(body.Password, me.PasswordHash))
    {
        throttle.RecordFailure(key);
        return Results.Json(new { error = "That password isn't right.", field = "password" }, statusCode: 401);
    }
    if (string.IsNullOrEmpty(me.VaultPinHash) || !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock your vault with your PIN first.", code = "locked" }, statusCode: 401);
    if (me.PasswordChangedUtc is { } changed && DateTime.UtcNow - DateTime.SpecifyKind(changed, DateTimeKind.Utc) < AccountDeletion.MinPasswordAge)
        return Results.BadRequest(new { error = "Your password changed in the last 24 hours. Try again once a day has passed." });
    if (me.Role == "Admin" && await db.Users.CountAsync(u => u.Role == "Admin" && u.Id != me.Id && u.DeletionScheduledUtc == null, ct) == 0)
        return Results.BadRequest(new { error = "You're the only administrator. Make someone else an admin first." });

    // Either code will do: the authenticator's, or the one emailed by /code.
    if (!await totp.VerifyAsync(me, body.Code, ct))
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{me.Id}:{body.Code?.Trim()}")));
        var token = await db.AuthTokens.FirstOrDefaultAsync(t => t.UserId == me.Id && t.Kind == "account-delete" && t.TokenHash == hash, ct);
        if (token is null || token.UsedUtc is not null || token.ExpiresUtc < DateTime.UtcNow)
        {
            throttle.RecordFailure(key);
            return Results.BadRequest(new { error = "That code is wrong or has expired.", field = "code" });
        }
        token.UsedUtc = DateTime.UtcNow;
    }

    var due = DateTime.UtcNow.Add(AccountDeletion.GracePeriod);
    me.DeletionScheduledUtc = due;
    me.DeletionReminderUtc = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    throttle.Reset(key);
    unlockTokens.RevokeUser(uid);

    await email.SendAsync(me.Email, "Your Papyra account is scheduled for deletion",
        $"The account @{me.Username} will be permanently deleted in {(int)AccountDeletion.GracePeriod.TotalDays} days, "
        + "along with every note, attachment and version in it.\n\n"
        + "Until then you can sign in and choose “Keep my account” to cancel. You'll get a reminder each day.",
        [
            new EmailDetail("Deletion date", $"{due:dddd d MMMM yyyy, HH:mm} UTC"),
            new EmailDetail("Requested from", http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
            new EmailDetail("Browser / device", http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : "unknown"),
        ], ct);
    return Results.Ok(new { scheduledUtc = due });
}).RequireRateLimiting(AuthRateLimit);

accountDelete.MapPost("/cancel", async (
    AccountDeletePassword body, ClaimsPrincipal principal, AppDbContext db, EmailSender email, CancellationToken ct) =>
{
    var me = await db.Users.FindAsync([int.Parse(Uid(principal))], ct);
    if (me is null) return Results.NotFound();
    if (me.DeletionScheduledUtc is null) return Results.NoContent();
    if (string.IsNullOrEmpty(body.Password) || !BCrypt.Net.BCrypt.Verify(body.Password, me.PasswordHash))
        return Results.Json(new { error = "That password isn't right.", field = "password" }, statusCode: 401);
    me.DeletionScheduledUtc = null;
    me.DeletionReminderUtc = null;
    await db.SaveChangesAsync(ct);
    await email.SendAsync(me.Email, "Your Papyra account is staying",
        $"Deletion of the account @{me.Username} was cancelled. Everything is exactly as you left it.", ct);
    return Results.NoContent();
}).RequireRateLimiting(AuthRateLimit);

// The installation's public host (the configured public URL, else the host this
// request arrived on) — the "domain" half of a user@domain handle.
static string InstanceDomain(EmailSender email, HttpContext http)
{
    var origin = email.PublicUrl(http.PublicOrigin());
    return Uri.TryCreate(origin, UriKind.Absolute, out var uri) ? uri.Host : http.Request.Host.Host;
}

static string MaskEmail(string address)
{
    var at = address.IndexOf('@');
    if (at <= 1) return address;
    return address[0] + new string('•', Math.Min(6, at - 1)) + address[at..];
}

// ── Link previews ─────────────────────────────────────────────────────────────
// Title / summary / picture for a URL in a note, for the Keep-style link cards
// under a note and the hover card on a link. Server-fetched and SSRF-guarded
// (see LinkPreviewService); signed-in only, and rate-limited so the endpoint
// can't be turned into a free crawler.
app.MapGet("/api/link-preview", async (string? url, LinkPreviewService previews, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return Results.BadRequest();
    var preview = await previews.GetAsync(url.Trim(), ct);
    return preview is null ? Results.NoContent() : Results.Ok(preview);
})
.RequireAuthorization()
.RequireRateLimiting(PreviewRateLimit);

// The same, for a share link's reader (anonymous): the link cards in the note
// they were given show their icon and picture as they do for the owner. Only
// links that note holds, so a share link is no open door to the fetcher, and
// only while the link itself still opens (expiry, spent views, locked note).
app.MapGet("/api/shared/{token}/link-preview", async (
    string token, string? url, HttpContext http, SharedMedia shared, LinkPreviewService previews, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return Results.BadRequest();
    var (note, refused) = await shared.LinkNoteAsync(token, http, ct);
    if (refused is not null) return refused;
    var wanted = url.Trim();
    if (!note!.Body.Contains(wanted, StringComparison.Ordinal)) return Results.NotFound();
    var preview = await previews.GetAsync(wanted, ct);
    return preview is null ? Results.NoContent() : Results.Ok(preview);
})
.RequireRateLimiting(PreviewRateLimit);

// ── Embed a link ──────────────────────────────────────────────────────────────
// "Embed a link" with whatever link someone has: where a short link lands,
// whether the site allows being framed, and its oEmbed player if it has one
// (see EmbedResolverService). The browser maps the well-known services itself;
// this is for the rest. Server-fetched, SSRF-guarded, signed-in, rate-limited.
app.MapGet("/api/embed/resolve", async (string? url, EmbedResolverService embeds, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return Results.BadRequest();
    var resolution = await embeds.ResolveAsync(url.Trim(), ct);
    return resolution is null ? Results.NoContent() : Results.Ok(resolution);
})
.RequireAuthorization()
.RequireRateLimiting(EmbedRateLimit);

// ── Export all notes ──────────────────────────────────────────────────────────
// Everything a person owns, as plain files — so it is guarded like the keys to
// the account. Two steps:
//   1. POST /api/export/authorize — a code (authenticator or emailed) AND an open vault (the
//      vault PIN or a biometric device, via X-Unlock-Token) earn a one-time
//      ticket, good for two minutes. An API key can't: this is a person's act.
//   2. GET /api/export?ticket=… — the download itself (a plain link, so the
//      browser saves the file natively), then an email to the account saying
//      exactly what happened: who, when, from where, how much.
// Locked (vault) notes travel too, in a separate `vault/` folder.
app.MapPost("/api/export/authorize", async (
    ExportAuthorizeRequest body, ClaimsPrincipal user, HttpContext http, AppDbContext db,
    ExportTicketStore tickets, LoginThrottle throttle, StepUpService stepUp, CancellationToken ct) =>
{
    if (IsApiKey(user)) return Results.Json(new { error = "Exports need you signed in, not an API key." }, statusCode: StatusCodes.Status403Forbidden);
    var uid = Uid(user);
    var me = await db.Users.FindAsync([int.Parse(uid)], ct);
    if (me is null) return Results.NotFound();

    var throttleKey = $"export:{me.Username}";
    if (throttle.IsLockedOut(throttleKey))
        return Results.Json(new { error = "Too many attempts. Try again later." }, statusCode: StatusCodes.Status429TooManyRequests);
    // The vault must be open right now. Every account has a PIN before it can
    // lock anything; without one there is simply no vault to prove. Checked
    // before the code, so a closed vault doesn't use a code up.
    if (!string.IsNullOrEmpty(me.VaultPinHash) && !UnlockedNow(http, uid))
        return Results.Json(new { error = "Unlock your vault to export.", code = "locked" }, statusCode: StatusCodes.Status401Unauthorized);
    if (!await stepUp.VerifyAsync(db, me, body.Code, ct))
    {
        throttle.RecordFailure(throttleKey);
        return Results.Json(new { error = "That code didn’t match. Try the newest one.", code = "code" }, statusCode: StatusCodes.Status401Unauthorized);
    }
    await db.SaveChangesAsync(ct);

    throttle.Reset(throttleKey);
    return Results.Ok(new { ticket = tickets.Issue(uid) });
})
.RequireAuthorization()
.RequireRateLimiting(AuthRateLimit);

app.MapGet("/api/export", async (
    string? ticket,
    ClaimsPrincipal user,
    HttpContext http,
    VaultState state,
    MarkdownStorageService storage,
    AppDbContext db,
    ExportTicketStore tickets,
    BlockAnchorCleanup anchors,
    EmailSender email,
    IConfiguration config,
    IHostEnvironment env,
    ILoggerFactory lf,
    CancellationToken ct) =>
{
    var uid = Uid(user);
    if (!tickets.Redeem(ticket, uid))
        return Results.Json(new { error = "Confirm with your password and vault first.", code = "ticket" },
            statusCode: StatusCodes.Status403Forbidden);

    // Zip entries carry a bare local clock time (no zone), which an unzipper
    // reads as its own local time. Write each file's real last-modified moment
    // in the person's zone (Settings → Profile, else the server's), so a note
    // edited at 9:14 unpacks as 9:14 on their machine — and every file keeps
    // its own date rather than the moment of export.
    var me = await db.Users.FindAsync([int.Parse(uid)], ct);
    var zone = TimeZoneInfo.Local;
    if (me?.TimeZone is { Length: > 0 } tzId && TimeZoneInfo.TryFindSystemTimeZoneById(tzId, out var chosen)) zone = chosen;
    DateTimeOffset InZone(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        // The zip format can't store dates before 1980; clamp rather than throw.
        if (local.Year < 1980) local = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(local));
    }

    // Unused block markers (`^k2x9…`) are left out of exported notes: they are
    // editor bookkeeping, not writing. Anchors something links to are kept.
    var keepAnchors = await anchors.InUseAsync(ct);

    // Built by hand rather than CreateEntryFromFile: in Create mode an entry is
    // sealed once written, so its time has to be set before the bytes go in.
    // Notes compress fast; attachments are stored as they are — pictures, video
    // and PDFs are already compressed, and squeezing gigabytes again only burns
    // CPU while the download waits.
    void AddFile(ZipArchive zip, string file, string entryName, bool locked)
    {
        var isNote = file.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
        var entry = zip.CreateEntry(entryName, isNote ? CompressionLevel.Fastest : CompressionLevel.NoCompression);
        entry.LastWriteTime = InZone(File.GetLastWriteTimeUtc(file));
        using var target = entry.Open();
        if (file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            var raw = File.ReadAllText(file);
            // Locked notes are encrypted on disk. The vault was opened to authorize
            // this export, and a file only this server can read is no export at
            // all — they leave readable, title and all.
            if (locked) raw = storage.Serialize(storage.Deserialize(raw, file));
            var text = BlockResolver.StripAnchors(raw, keepAnchors);
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            target.Write(bytes, 0, bytes.Length);
        }
        else
        {
            using var source = File.OpenRead(file);
            source.CopyTo(target);
        }
    }

    var secureFiles = state.SnapshotAll(uid).Where(n => n.Secure)
        .Select(n => state.PathFor(uid, n.Id))
        .Where(p => p is not null)
        .Select(p => Path.GetFullPath(p!))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var notesDir = PapyraPaths.UserNotesDir(config, env.ContentRootPath, uid);
    var mediaDir = PapyraPaths.UserMediaDir(config, env.ContentRootPath, uid);
    Directory.CreateDirectory(notesDir);

    // What goes in, decided up front: the counts and size for the notice below.
    var entries = new List<(string File, string Name)>();
    int notesCount = 0, vaultCount = 0, mediaCount = 0;
    long size = 0;
    foreach (var file in Directory.EnumerateFiles(notesDir, "*", SearchOption.AllDirectories))
    {
        var rel = Path.GetRelativePath(notesDir, file).Replace('\\', '/');
        // Locked notes go in their own folder, so it is obvious which files
        // hold what the vault was protecting.
        if (secureFiles.Contains(Path.GetFullPath(file)))
        {
            entries.Add((file, "vault/" + rel));
            vaultCount++;
        }
        else
        {
            entries.Add((file, rel));
            if (rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) notesCount++;
        }
    }
    // Attachments too. Exporting notes without the images they embed leaves
    // every ![[file]] dangling the moment the archive is opened somewhere
    // else — the paths stay relative to `media/`, exactly as on disk.
    if (Directory.Exists(mediaDir))
    {
        foreach (var file in Directory.EnumerateFiles(mediaDir, "*", SearchOption.AllDirectories))
        {
            entries.Add((file, "media/" + Path.GetRelativePath(mediaDir, file).Replace('\\', '/')));
            mediaCount++;
        }
    }
    foreach (var (file, _) in entries)
    {
        try { size += new FileInfo(file).Length; } catch (IOException) { }
    }
    var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);

    // Tell the account owner. Security mail: always sent (when there's an
    // address and mail is set up), never blocks the download — and sent as it
    // starts, so a download cut short (a partial zip is still largely readable)
    // is reported all the same.
    if (me is not null && !string.IsNullOrWhiteSpace(me.Email))
    {
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var agent = http.Request.Headers.UserAgent.ToString();
        var details = new List<EmailDetail>
        {
            new("Account", $"@{me.Username}{(string.IsNullOrWhiteSpace(me.Name) || me.Name == me.Username ? "" : $" ({me.Name})")}"),
            new("When", $"{nowLocal:dddd d MMMM yyyy, HH:mm:ss} ({zone.Id})"),
            new("From IP address", ip),
            new("Browser / device", string.IsNullOrWhiteSpace(agent) ? "unknown" : agent),
            new("Confirmed with", "Password + vault unlock"),
            new("Notes", notesCount.ToString()),
            new("Vault (locked) notes", vaultCount.ToString()),
            new("Attachments", mediaCount.ToString()),
            new("Size", size >= 1_048_576 ? $"about {size / 1_048_576.0:0.0} MB" : $"about {Math.Max(1, size / 1024)} KB"),
            new("Server", email.PublicUrl(http.PublicOrigin())),
        };
        email.NotifyInBackground(me, NotificationCatalog.ExportReady, "Your notes were exported",
            "A full export of your Papyra notes — including your vault — was just downloaded.\n\n"
            + "If that was you, there's nothing to do. If it wasn't, change your password and vault PIN "
            + "straight away, and tell your Papyra administrator.",
            details);
    }

    // Streamed: the zip is written straight into the response as it is built —
    // no temp copy of the whole vault on the server's disk, and the download
    // starts at once instead of after minutes of silence on a large library.
    // Dated, so a folder of exports sorts itself and one never overwrites another.
    return Results.Stream(body =>
    {
        // ZipArchive writes synchronously; allow it for this response only.
        var bodyControl = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>();
        if (bodyControl is not null) bodyControl.AllowSynchronousIO = true;
        using (var archive = new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (file, name) in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(file)) AddFile(archive, file, name, locked: name.StartsWith("vault/", StringComparison.Ordinal)); // gone since the count: skipped
            }
        }
        return body.FlushAsync(ct);
    }, "application/zip", $"papyra-export-{nowLocal:yyyy-MM-dd-HHmm}.zip");
})
.RequireAuthorization();

// ── Encrypted backups (cryptographic vaults) ────────────────────────────────
// AES-GCM, password-derived backups of the caller's own notes+media. The account
// password gates both directions. Generate streams a .papyra-vault file; restore
// decrypts into staging first (so a wrong password never touches the live vault),
// then swaps the vault contents in place and forces a per-tenant cache rebuild.
var backups = app.MapGroup("/api/backups").RequireAuthorization().WithTags("Backups");

backups.MapPost("/generate", async (
    BackupRequest body,
    ClaimsPrincipal principal,
    AppDbContext db,
    EncryptedBackupService backup,
    BackupLayout layout,
    HttpContext http,
    CancellationToken ct) =>
{
    if (string.IsNullOrEmpty(body.Password))
        return Results.BadRequest(new { error = "Account password is required." });

    var uid = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([uid], ct);
    if (user is null) return Results.NotFound();
    if (!BCrypt.Net.BCrypt.Verify(body.Password, user.PasswordHash))
        return Results.Json(new { error = "Password is incorrect." }, statusCode: StatusCodes.Status401Unauthorized);

    // Notes, to-dos, locked notes, media by kind and the account's settings, laid
    // out as BackupLayout describes — the same tree a git backup holds.
    var stage = Path.Combine(Path.GetTempPath(), $"papyra-backup-{Guid.NewGuid():N}");
    try
    {
        await layout.BuildAsync(user, db, stage, ct);
        http.Response.ContentType = "application/octet-stream";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"papyra-backup.papyra-vault\"";
        await backup.BackupAsync([(string.Empty, stage)], body.Password, http.Response.Body, ct);
        return Results.Empty;
    }
    finally
    {
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
    }
})
    .WithSummary("Generate encrypted backup")
    .WithDescription("Verifies the account password, then streams an AES-GCM encrypted .papyra-vault of the caller's notes + media.");

backups.MapPost("/restore", async (
    HttpRequest request,
    ClaimsPrincipal principal,
    AppDbContext db,
    EncryptedBackupService backup,
    BackupLayout layout,
    VaultState state,
    SearchIndexService search,
    MarkdownStorageService storage,
    VaultObserver observer,
    IHubContext<NotesHub> hub,
    IConfiguration config,
    IHostEnvironment env,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart upload." });
    var form = await request.ReadFormAsync(ct);
    var password = form["password"].ToString();
    var file = form.Files["file"];
    if (string.IsNullOrEmpty(password) || file is null || file.Length == 0)
        return Results.BadRequest(new { error = "Password and backup file are required." });

    var uid = int.Parse(Uid(principal));
    var user = await db.Users.FindAsync([uid], ct);
    if (user is null) return Results.NotFound();
    if (!BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
        return Results.Json(new { error = "Password is incorrect." }, statusCode: StatusCodes.Status401Unauthorized);

    var root = env.ContentRootPath;
    var uidStr = uid.ToString();
    var dotPapyra = PapyraPaths.UserDotPapyra(config, root, uidStr);
    Directory.CreateDirectory(dotPapyra);
    var staging = Path.Combine(dotPapyra, $"restore-{Guid.NewGuid():N}");

    try
    {
        // Decrypt + extract fully into staging first — a wrong password or corrupt
        // file fails here, before the live vault is touched.
        Directory.CreateDirectory(staging);
        await using (var upload = file.OpenReadStream())
        {
            try { await backup.RestoreAsync(upload, password, staging, ct); }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return Results.Json(new { error = "Wrong password or corrupt backup." }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidDataException)
            {
                return Results.Json(new { error = "Not a valid Papyra backup file." }, statusCode: StatusCodes.Status400BadRequest);
            }
        }

        // Notes, media and settings back into the live shape (either backup
        // version), then a per-tenant cache rebuild from the restored files.
        await layout.ApplyAsync(staging, user, db, restoreProfile: true, ct);
        var restored = await RescanUserAsync(uidStr, config, env, state, storage, search, observer, hub, ct);
        return Results.Ok(new { restored });
    }
    finally
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }
})
    .DisableAntiforgery()
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(importMaxBytes))
    .WithFormOptions(multipartBodyLengthLimit: importMaxBytes)
    .WithSummary("Restore from encrypted backup")
    .WithDescription("Decrypts an uploaded .papyra-vault (multipart: password + file) and replaces the caller's notes + media, then rebuilds the cache.");

// Restore the signed-in account from a git backup — plain or encrypted, current
// layout or the older whole-directory mirror — and (by default) keep backing up
// to the same repository afterwards, continuing its history.
backups.MapPost("/restore-git", async (
    GitRestoreRequest body,
    ClaimsPrincipal principal,
    AppDbContext db,
    BackupLayout layout,
    GitSyncService git,
    VaultState state,
    SearchIndexService search,
    MarkdownStorageService storage,
    VaultObserver observer,
    IHubContext<NotesHub> hub,
    IConfiguration config,
    IHostEnvironment env,
    CancellationToken ct) =>
{
    var remote = body.RemoteUrl?.Trim() ?? string.Empty;
    if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        return Results.BadRequest(new { error = "Paste the repository's https address, e.g. https://github.com/you/papyra-notes.git" });
    var branch = string.IsNullOrWhiteSpace(body.Branch) ? "main" : body.Branch.Trim();

    var uidStr = Uid(principal);
    var user = await db.Users.FindAsync([int.Parse(uidStr)], ct);
    if (user is null) return Results.NotFound();

    // A token left blank reuses the one saved for backups, like the connection test.
    var token = body.Token?.Trim();
    if (string.IsNullOrEmpty(token))
    {
        var tokenKey = GitKeys.Token(uidStr);
        token = git.OpenToken((await db.Settings.FirstOrDefaultAsync(s => s.Key == tokenKey, ct))?.Value);
    }

    var staging = Path.Combine(PapyraPaths.UserDotPapyra(config, env.ContentRootPath, uidStr), $"restore-git-{Guid.NewGuid():N}");
    try
    {
        var staged = await StageGitBackupAsync(remote, branch, token, body.Password, Path.Combine(staging, "plain"), git, ct);
        if (staged.Error is not null) return Results.BadRequest(new { error = staged.Error, code = staged.Code });
        var summary = BackupLayout.Summarize(Path.Combine(staging, "plain"));

        await layout.ApplyAsync(Path.Combine(staging, "plain"), user, db, restoreProfile: true, ct);
        var restored = await RescanUserAsync(uidStr, config, env, state, storage, search, observer, hub, ct);

        if (body.KeepSyncing)
        {
            // Re-seal an encrypted backup under this account's password when it
            // was given and is right; otherwise the password it was made with
            // keeps unlocking it.
            var rewrap = !string.IsNullOrEmpty(body.AccountPassword) && BCrypt.Net.BCrypt.Verify(body.AccountPassword, user.PasswordHash)
                ? body.AccountPassword : null;
            await SaveGitBackupConfigAsync(db, git, uidStr, remote, branch, token, staged.Source!, rewrap, config, env, ct);
        }
        return Results.Ok(new { restored, summary });
    }
    finally
    {
        if (Directory.Exists(staging)) DeleteDirectoryForce(staging);
    }
})
    .RequireRateLimiting(AuthRateLimit)
    .WithSummary("Restore from a git backup")
    .WithDescription("Downloads the caller's git backup (decrypting it with the given password when it is encrypted), replaces their notes, media and settings with it, and optionally keeps backing up there.");

// Signed-in only, and events go to the owning user (Clients.User keys on the
// NameIdentifier claim, i.e. the user id). Anonymous and cross-tenant listeners
// used to receive every note title and tag in real time.
app.MapHub<NotesHub>("/hubs/notes").RequireAuthorization();

// An unmatched /api route must NOT fall through to the SPA: a client asking for
// `/api/shared/` (or any typo'd endpoint) was handed 200 text/html, so `res.ok`
// was true and the JSON parse blew up somewhere far from the cause. Answer in the
// shape the caller asked for.
app.MapFallback("/api/{**rest}", (HttpContext http) =>
    Results.Json(new { error = "No such endpoint.", path = http.Request.Path.Value }, statusCode: StatusCodes.Status404NotFound))
    .ExcludeFromDescription();

app.MapCollab();
app.MapComments();
app.MapChannelDestinations();
app.MapNtfy();
app.MapDiscord();
app.MapTelegram();
app.MapJournal();
app.MapJournalExport();
app.MapUpdates();
app.MapChecklist();
app.MapTodos();
app.MapClip();
app.MapCapture();
app.MapFallback("{*path:nonfile}", async (HttpContext context) =>
{
    if (!await appShell.TryServeIndexAsync(context)) context.Response.StatusCode = StatusCodes.Status404NotFound;
});

app.Run();

// True when anything in the exception chain is a network/transport failure.
// Scoped to the SSO paths by its only caller, so a genuine bug elsewhere is
// never swallowed as "the IdP was unreachable".
// A share just granted or upgraded closes any request it answers — the grantee
// asked for edit, the owner shared as editor from the dialog instead: that is a yes.
static async Task SettleAccessRequests(AppDbContext db, int ownerId, string noteId, int granteeId, string access, CancellationToken ct)
{
    var open = await db.AccessRequests.Where(r => r.OwnerId == ownerId && r.NoteId == noteId
        && r.RequesterUserId == granteeId && r.Status == "pending").ToListAsync(ct);
    foreach (var r in open.Where(r => access == "edit" || r.Access == "view"))
    {
        r.Status = "approved";
        r.ResolvedUtc = DateTime.UtcNow;
    }
}

// Tell someone a note was shared with them, their access went up, or their
// request was approved: a tray entry, a live push so their screens update in
// place, and an email when they asked for share mail. The body is never quoted —
// email is outside the share.
static async Task AnnounceShare(
    AppDbContext db, IHubContext<NotesHub> hub, EmailSender email, HttpContext http, User recipient,
    ClaimsPrincipal sharer, int ownerId, string noteId, string? title, string access, string kind,
    CancellationToken ct, int? requestId = null, int? actorId = null)
{
    db.Notifications.Add(new Notification
    {
        UserId = recipient.Id, Kind = kind, ActorUserId = actorId ?? ownerId, OwnerId = ownerId, NoteId = noteId,
        Access = access, AccessRequestId = requestId, CreatedUtc = DateTime.UtcNow,
    });
    await db.SaveChangesAsync(ct);
    await hub.Clients.User(recipient.Id.ToString()).SendAsync("SharesChanged", ct);
    await hub.Clients.User(recipient.Id.ToString()).SendAsync("NotificationsChanged", ct);

    var eventId = kind == "access_approved" ? NotificationCatalog.AccessAnswered : NotificationCatalog.Shared;
    var who = sharer.FindFirstValue(ClaimTypes.Name) ?? "Someone";
    var name = string.IsNullOrWhiteSpace(title) ? "Untitled" : title;
    var url = email.LinkOrigin(http.PublicOrigin());
    var role = access == "edit" ? "can edit" : "can view";
    var (subject, lead) = kind switch
    {
        "access_upgraded" => ($"You can now edit “{name}”", $"@{who} gave you edit access to “{name}”."),
        "access_approved" => ($"@{who} approved your request", $"@{who} approved your request — you {role} “{name}”."),
        _ => ($"@{who} shared “{name}” with you", $"@{who} shared “{name}” with you ({role})."),
    };
    email.NotifyInBackground(recipient, eventId, subject, $"{lead}\n\nOpen it in Papyra: {url}/shared-with-me");
}

// A card-sized plain-text taste of a note body.
static string ShareExcerpt(string? body)
{
    var flat = PlainText.Flatten(body).Replace('\n', ' ');
    return flat.Length <= 160 ? flat : flat[..157].TrimEnd() + "…";
}

static bool IsNetworkFailure(Exception? ex)
{
    for (var e = ex; e is not null; e = e.InnerException)
    {
        if (e is HttpRequestException or IOException or System.Net.Sockets.SocketException) return true;
    }
    return false;
}

// SSO is usable only when an admin has switched it on AND supplied the two
// fields the protocol cannot work without. Checked per request against the live
// store, never cached from startup, so enabling SSO takes effect immediately.
// Who may set X-Forwarded-For. Named entries (IPs or CIDRs) win; `none` or an
// unset list in Development trusts nobody; otherwise the private + loopback ranges.
static List<System.Net.IPNetwork> ForwardedNetworks(string[] configured, bool development)
{
    if (configured.Any(c => c.Equals("none", StringComparison.OrdinalIgnoreCase))) return [];
    if (configured.Length == 0)
        return development
            ? []
            : new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8", "::1/128", "fc00::/7", "::ffff:10.0.0.0/104", "::ffff:172.16.0.0/108", "::ffff:192.168.0.0/112", "::ffff:127.0.0.0/104" }
                .Select(System.Net.IPNetwork.Parse).ToList();
    var networks = new List<System.Net.IPNetwork>();
    foreach (var entry in configured)
    {
        if (System.Net.IPNetwork.TryParse(entry, out var network)) networks.Add(network);
        else if (IPAddress.TryParse(entry, out var ip)) networks.Add(new System.Net.IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
    }
    return networks;
}

// Labels people give their devices, authenticators, passkeys and keys.
static string? RenameProblem(string? name) =>
    name is not null && name.Trim().Length > 60 ? "Keep it under 60 characters." : null;


// The release this server is running, from the version.json the web build
// writes beside index.html ("dev" when there isn't one).
static string ReadServerVersion(string? webRoot)
{
    try
    {
        var path = Path.Combine(webRoot ?? "wwwroot", "version.json");
        if (!File.Exists(path)) return "dev";
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("version", out var v) && v.GetString() is { Length: > 0 } s ? s : "dev";
    }
    catch (Exception) { return "dev"; }
}

// The OIDC callback the IdP must whitelist — same derivation as the value shown
// in Settings → SSO, so what the admin registered is what gets sent.
static async Task<string> PublicRedirectUri(HttpContext http, string scheme)
{
    await http.RequestServices.GetRequiredService<InstanceConfigStore>().EnsureLoadedAsync(http.RequestAborted);
    var email = http.RequestServices.GetRequiredService<EmailSender>();
    var id = SsoProviders.IdFromScheme(scheme) ?? SsoProviders.LegacyId;
    return $"{email.PublicUrl(http.PublicOrigin())}{SsoProviders.CallbackPath(id)}";
}

// The authenticated tenant id, lifted from the NameIdentifier claim minted at
// sign-in. Every per-user storage path keys off this.
// The vault is open on this request: a live unlock token for this user, from the
// browser session (never an API key).
static bool UnlockedNow(HttpContext http, string uid) =>
    !IsApiKey(http.User)
    && http.RequestServices.GetRequiredService<UnlockTokenStore>()
        .IsValid(http.Request.Headers["X-Unlock-Token"].ToString(), uid);

// Whether the live note with this id is currently secure.
static bool IsSecureNow(VaultState state, string uid, string id) =>
    state.PathFor(uid, id) is { } path && state.TryGet(uid, path, out var live) && live?.Secure == true;

// A principal signed in with an API key rather than the browser session.
static bool IsApiKey(ClaimsPrincipal user) => user.Identity?.AuthenticationType == "ApiKey";

// Changing what can open the vault needs the vault PIN to exist and to be open
// right now on this session. Null when allowed.
static IResult? VaultGuard(User user, HttpRequest request, UnlockTokenStore unlockTokens)
{
    if (string.IsNullOrEmpty(user.VaultPinHash))
        return Results.Json(new { error = "Set a vault PIN first.", code = "pin_not_set" },
            statusCode: StatusCodes.Status409Conflict);
    if (!unlockTokens.IsValid(request.Headers["X-Unlock-Token"].ToString(), user.Id.ToString()))
        return Results.Json(new { error = "Unlock the vault first.", code = "locked" },
            statusCode: StatusCodes.Status401Unauthorized);
    return null;
}

// The response for a PIN that did not open the vault.
static IResult PinFailure(PinVerdict verdict) => verdict.Result switch
{
    PinCheck.Locked => Results.Json(new
    {
        error = "Too many wrong PINs. Wait before trying again.", code = "pin_locked",
        lockedUntilUtc = verdict.LockedUntilUtc, attemptsLeft = verdict.AttemptsLeft,
    }, statusCode: StatusCodes.Status429TooManyRequests),
    PinCheck.Disabled => Results.Json(new
    {
        error = "Your PIN is disabled after too many wrong tries. Reset it with your account password.",
        code = "pin_disabled",
    }, statusCode: StatusCodes.Status423Locked),
    PinCheck.NotSet => Results.Json(new { error = "Set a vault PIN first.", code = "pin_not_set" },
        statusCode: StatusCodes.Status409Conflict),
    _ => Results.Json(new
    {
        error = "Wrong PIN.", code = "pin_wrong",
        attemptsLeft = verdict.AttemptsLeft, lockedUntilUtc = verdict.LockedUntilUtc,
    }, statusCode: StatusCodes.Status401Unauthorized),
};

static string Uid(ClaimsPrincipal user) =>
    user.FindFirstValue(ClaimTypes.NameIdentifier)
    ?? throw new SecurityException("Authenticated principal carries no user id.");

// The character set a username is allowed to draw on, and therefore the only
// characters a typeahead prefix can meaningfully contain. Mirrors the mention
// token class in MentionDeliveryService.
static bool IsUsernameChar(char c) =>
    char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';

// Mint a reset/invite token: a URL-safe random string for the email, and the
// SHA-256 that is all the database ever holds. A stolen database backup
// therefore yields no usable links.
// A first password an admin can read out over the phone without spelling half of
// it. Ambiguous characters (0/O, 1/l/I) are left out, and the alphabet is sampled
// without modulo bias, so the entropy is the ~62 bits the length implies.
static string GeneratePassword()
{
    const string alphabet = "abcdefghijkmnopqrstuvwxyzACDEFGHJKLMNPQRSTUVWXYZ23456789";
    var chars = new char[16];
    for (var i = 0; i < chars.Length; i++)
        chars[i] = alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)];
    // Grouped for reading aloud: xxxx-xxxx-xxxx-xxxx.
    return string.Join('-', Enumerable.Range(0, 4).Select(g => new string(chars, g * 4, 4)));
}

// A conversation's name, taken from its first question. Truncated on a word
// boundary where possible: "How do I..." beats "How do I export everyth".
static string ChatTitle(string question)
{
    var flat = question.Replace('\n', ' ').Trim();
    if (flat.Length <= 60) return flat;
    var cut = flat[..60];
    var space = cut.LastIndexOf(' ');
    return (space > 30 ? cut[..space] : cut).TrimEnd() + "…";
}

static (string Token, string Hash) NewAuthToken()
{
    var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    var token = Convert.ToBase64String(bytes)
        .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    return (token, Sha256Hex(token));
}

// Look up a token that is still redeemable: right hash, unused, unexpired.
static async Task<AuthToken?> FindLiveToken(AppDbContext db, string token, CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(token)) return null;
    var hash = Sha256Hex(token);
    var now = DateTime.UtcNow;
    return await db.AuthTokens.FirstOrDefaultAsync(
        t => t.TokenHash == hash && t.UsedUtc == null && t.ExpiresUtc > now, ct);
}

// Hex SHA-256 — the at-rest form of an API token (lookup key on each request).
static string Sha256Hex(string input) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(input)));

// Resolve a note's .md path inside an arbitrary owner's vault (used by shares to
// reach across tenants — authorised by the Share row, jailed by PathGuard).
static string OwnerNotePath(VaultState state, VaultObserverOptions vault, ILoggerFactory lf, string ownerUid, string noteId) =>
    state.PathFor(ownerUid, noteId)
    ?? PathGuard.ResolveAndVerify(vault.UserNotesDir(ownerUid), $"{noteId}.md", lf.CreateLogger("PathGuard"));

// Identify an image by its magic bytes rather than by what the upload claims to
// be. Only these three: each is a raster format that cannot carry script, which
// is the whole reason for the check.
static (string Extension, string ContentType)? SniffImage(ReadOnlySpan<byte> bytes)
{
    if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
        && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        return (".png", "image/png");
    if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        return (".jpg", "image/jpeg");
    if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
        && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
        return (".webp", "image/webp");
    return null;
}

// Serve a stored avatar. The content type comes from the extension the upload
// path chose, never from anything a caller supplied, and the response says
// nosniff so a browser cannot decide it is something more exciting.
static IResult AvatarFile(string uid, IConfiguration config, IHostEnvironment env, HttpResponse response)
{
    var dir = PapyraPaths.UserDotPapyra(config, env.ContentRootPath, uid);
    var file = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "avatar.*").FirstOrDefault() : null;
    if (file is null) return Results.NotFound();
    var contentType = Path.GetExtension(file) switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        // Written before the upload path validated anything. Refuse rather than
        // guess: whatever it is, it is not something this endpoint promised.
        _ => null,
    };
    if (contentType is null) return Results.NotFound();
    // The URL stays the same across uploads, so the browser must revalidate
    // every time (a cheap 304 when nothing changed). With no caching headers it
    // guessed a freshness from Last-Modified and kept showing an old picture —
    // "View photo" opened the previous face.
    response.Headers.CacheControl = "private, no-cache";
    var modified = File.GetLastWriteTimeUtc(file);
    return Results.File(file, contentType,
        lastModified: modified,
        entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{modified.Ticks:x}\""));
}

// Apply a body-only edit to a note in the owner's vault on behalf of a sharee,
// keeping the caches + watchers consistent (mirrors the notes PUT write path).
static async Task<IResult> ApplySharedEdit(
    string ownerUid, string noteId, SharedBodyWrite edit, AppDbContext db,
    VaultState state, MarkdownStorageService storage, WriteRing writeRing, SearchIndexService search,
    SnapshotService snapshots, IConfiguration config, IHostEnvironment env,
    IHubContext<NotesHub> hub, VaultObserverOptions vault, ILoggerFactory lf,
    ICollabEngine collab, NoteWriteLocks writeLocks, RenamePropagationService renames, CancellationToken ct)
{
    // Someone who is not the owner is about to replace the owner's text: the
    // shared writer snapshots the prior revision first (recoverable), refuses
    // while the note is open live (the room would be overwritten), and tells
    // the owner's open editors. A title-only edit (no body) works while live.
    if (edit.Body is null && edit.Title is null)
        return Results.BadRequest(new { error = "Nothing to change." });
    var title = edit.Title?.Trim();
    if (title is { Length: > 300 })
        return Results.BadRequest(new { error = "That title is too long." });
    var writer = new NoteBodyWriter(state, storage, writeRing, search, snapshots, config, env, hub,
        collab, writeLocks, vault, lf);
    string? oldTitle = null;
    var (_, refusal) = await writer.ChangeAsync(ownerUid, noteId, note =>
    {
        oldTitle = note.Title;
        // A locked note is not writable from outside the vault either: the editor on
        // the other end was handed an empty body, so saving it would erase the note.
        return note.Secure
            ? NoteEdit.Refuse(Results.Json(new { error = "The owner locked this note." }, statusCode: StatusCodes.Status410Gone))
            : new NoteEdit(edit.Body, Title: title);
    }, LiveRoomPolicy.Refuse, ct);
    if (refusal is not null) return refusal;
    // Retitled by a sharee: the owner's links to it follow, as for the owner's own rename.
    if (title is not null)
        renames.TitleChanged(ownerUid, noteId, oldTitle, title);
    // Everyone else it's shared with sees the new title on their card.
    if (title is not null)
    {
        var owner = int.Parse(ownerUid);
        var grantees = await db.Shares
            .Live(DateTime.UtcNow)
            .Where(s => s.OwnerId == owner && s.NoteId == noteId && s.Kind == "user" && s.GranteeUserId != null)
            .Select(s => s.GranteeUserId!.Value.ToString()).Distinct().ToListAsync(ct);
        if (grantees.Count > 0)
            await hub.Clients.Users(grantees).SendAsync("SharedNoteUpdated", new { ownerId = owner, noteId }, ct);
    }
    return Results.NoContent();
}

// Replace targetDir's contents with sourceDir's, keeping targetDir itself (so a
// live FileSystemWatcher on it stays valid). Clears the target first, then mirrors
// the source tree in. A missing source tree just leaves the target empty.
// Delete a directory tree even when it holds read-only files — git marks its
// object files read-only, and Directory.Delete refuses those on Windows.
static void DeleteDirectoryForce(string dir)
{
    if (!Directory.Exists(dir)) return;
    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        File.SetAttributes(file, FileAttributes.Normal);
    Directory.Delete(dir, recursive: true);
}

// Rebuild one tenant's cache and index from the .md files after a restore (the
// files are the authority). Notes the restore removed fall out when the watcher
// fires their deletes; this makes the restored set visible immediately.
static async Task<int> RescanUserAsync(
    string uid, IConfiguration config, IHostEnvironment env, VaultState state, MarkdownStorageService storage,
    SearchIndexService search, VaultObserver observer, IHubContext<NotesHub> hub, CancellationToken ct)
{
    await hub.Clients.All.SendAsync("SystemRebuilding", ct);
    observer.WatchUser(uid); // ensures the dir exists + is watched (no-op if so)
    var notesDir = PapyraPaths.UserNotesDir(config, env.ContentRootPath, uid);
    var scanned = new List<Note>();
    foreach (var path in Directory.EnumerateFiles(notesDir, "*.md", SearchOption.AllDirectories))
    {
        if (ConflictDetector.IsConflict(Path.GetFileName(path))) continue;
        var note = await storage.ReadAsync(path, ct);
        if (note is null || string.IsNullOrEmpty(note.Id)) continue;
        state.Upsert(uid, path, note);
        scanned.Add(note);
    }
    search.RebuildUser(uid, scanned);
    return scanned.Count;
}

// Validate an SMTP form into setting rows. Shared by the admin page and setup.
static (Dictionary<string, string?>? Values, string? Problem) SmtpValues(SmtpConfigWrite body)
{
    var enabled = body.Enabled == true;
    var host = body.Host?.Trim() ?? string.Empty;
    var from = body.FromAddress?.Trim() ?? string.Empty;

    if (enabled && (host.Length == 0 || from.Length == 0))
        return (null, "Host and From address are required to enable email.");
    if (from.Length > 0 && !MailAddress.TryCreate(from, out _))
        return (null, "From address is not a valid email address.");
    var port = body.Port ?? 587;
    if (port is < 1 or > 65535)
        return (null, "Port must be between 1 and 65535.");
    if (body.PublicUrl is { Length: > 0 } url && !Uri.TryCreate(url, UriKind.Absolute, out _))
        return (null, "Public URL must be an absolute URL.");

    var values = new Dictionary<string, string?>
    {
        [SmtpKeys.Enabled] = enabled ? "true" : "false",
        [SmtpKeys.Host] = host,
        [SmtpKeys.Port] = port.ToString(),
        [SmtpKeys.UseSsl] = body.UseSsl == true ? "true" : "false",
        [SmtpKeys.Username] = body.Username?.Trim() ?? string.Empty,
        [SmtpKeys.FromAddress] = from,
        [SmtpKeys.FromName] = body.FromName?.Trim() ?? string.Empty,
        [SmtpKeys.PublicUrl] = body.PublicUrl?.Trim() ?? string.Empty,
    };
    if (body.Password is not null) values[SmtpKeys.Password] = body.Password;
    return (values, null);
}

// Only hashes of one-time codes are stored. The email-change code is bound to the
// address being moved to, so a code for one address can't confirm another.
static string EmailChangeCodeHash(int userId, string newEmail, string code) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"email-change:{userId}:{newEmail.Trim().ToLowerInvariant()}:{code.Trim()}")));

static string SetupCodeHash(string email, string code) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"setup-email:{email.Trim().ToLowerInvariant()}:{code.Trim()}")));

static string SetupTotpHash(string secret) =>
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"setup-totp:{secret.Trim().ToUpperInvariant()}")));

static async Task<AuthToken?> LiveSetupCodeAsync(AppDbContext db, string? email, string? code, CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code)) return null;
    var hash = SetupCodeHash(email, code);
    var row = await db.AuthTokens.FirstOrDefaultAsync(t => t.Kind == "setup-email" && t.TokenHash == hash, ct);
    return row is null || row.UsedUtc is not null || row.ExpiresUtc < DateTime.UtcNow ? null : row;
}

// Where a backup waits between /setup/restore and /setup. Instance-level Papyra
// state, never inside a vault.
static string SetupStagingRoot(IConfiguration config, IHostEnvironment env) =>
    Path.Combine(PapyraPaths.DotPapyra(config, env.ContentRootPath), "setup-restore");

// A new account password re-seals an encrypted git backup's data key, so the
// password that unlocks the backup is always the one the person uses today.
// The repository picks up the new header on the next sync. Caller saves.
static async Task RewrapGitBackupKeyAsync(AppDbContext db, GitSyncService git, string uid, string newPassword, CancellationToken ct)
{
    var keys = new[] { GitKeys.Mode(uid), GitKeys.DataKey(uid), GitKeys.Crypto(uid) };
    var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
    if (rows.GetValueOrDefault(GitKeys.Mode(uid))?.Value != "encrypted") return;
    if (rows.GetValueOrDefault(GitKeys.DataKey(uid)) is not { Value: { Length: > 0 } sealedKey }) return;
    var key = git.UnprotectKey(sealedKey);
    try
    {
        var header = System.Text.Json.JsonSerializer.Serialize(EncryptedGitCodec.Wrap(key, newPassword), GitSyncService.JsonOpts);
        if (rows.GetValueOrDefault(GitKeys.Crypto(uid)) is { } row) row.Value = header;
        else db.Settings.Add(new AppSetting { Key = GitKeys.Crypto(uid), Value = header });
    }
    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
}

// Download a git backup and leave it, readable, at destPlain: cloned, located
// (current layout or the older whole-directory mirror), and decrypted when it is
// an encrypted one. Returns a plain-language error (and a code the SPA can act
// on: password_required / password_wrong), or how it was stored.
static async Task<(string? Error, string? Code, GitRestoreSource? Source)> StageGitBackupAsync(
    string remote, string branch, string? token, string? password, string destPlain, GitSyncService git, CancellationToken ct)
{
    var checkout = destPlain + "-checkout";
    try
    {
        var problem = await Task.Run(() => GitSyncService.CloneForRestore(remote, branch, token, checkout), ct);
        if (problem is not null) return (problem, "git_failed", null);
        if (BackupLayout.LocateRoot(checkout) is not { } root)
            return ("That repository doesn't hold a Papyra backup.", "not_a_backup", null);

        var manifest = BackupLayout.ReadManifest(root);
        if (manifest?.Encrypted == true)
        {
            if (manifest.Crypto is null) return ("That backup is encrypted but its key header is missing.", "not_a_backup", null);
            if (string.IsNullOrEmpty(password))
                return ("This backup is encrypted. Enter the Papyra password it was made with.", "password_required", null);
            byte[] key;
            try { key = EncryptedGitCodec.Unwrap(manifest.Crypto, password); }
            catch (System.Security.Cryptography.CryptographicException)
            { return ("That password doesn't unlock this backup.", "password_wrong", null); }
            catch (FormatException)
            { return ("That backup's key header is damaged.", "not_a_backup", null); }
            try
            {
                Directory.CreateDirectory(destPlain);
                EncryptedGitCodec.DecryptTree(root, destPlain, key);
                await File.WriteAllTextAsync(Path.Combine(destPlain, BackupManifest.FileName), System.Text.Json.JsonSerializer.Serialize(
                    manifest with { Encrypted = false, Crypto = null }, GitSyncService.JsonOpts), ct);
                return (null, null, new GitRestoreSource("encrypted", git.ProtectKey(key),
                    System.Text.Json.JsonSerializer.Serialize(manifest.Crypto, GitSyncService.JsonOpts)));
            }
            catch (System.Security.Cryptography.CryptographicException)
            { return ("Part of that backup is damaged or was changed outside Papyra.", "damaged", null); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            if (rel.StartsWith(".git", StringComparison.Ordinal)) continue;
            var target = Path.Combine(destPlain, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        // A plain backup keeps locked notes encrypted, their keys sealed under the
        // password the backup was made with.
        switch (BackupLayout.OpenSealedVault(destPlain, password))
        {
            case "password_required":
                return ("This backup holds locked notes. Enter the Papyra password it was made with.", "password_required", null);
            case "password_wrong":
                return ("That password doesn't unlock this backup's locked notes.", "password_wrong", null);
            case "damaged":
                return ("That backup's locked-note keys are damaged.", "not_a_backup", null);
        }
        return (null, null, new GitRestoreSource("plain", null, null));
    }
    finally
    {
        DeleteDirectoryForce(checkout);
    }
}

// Point an account's git backup at a repository it was just restored from, in the
// same mode, with a fresh local mirror (which adopts the repository's history on
// its first pass). An encrypted backup keeps its data key; when the account's
// password is given the key is re-sealed under it.
static async Task SaveGitBackupConfigAsync(
    AppDbContext db, GitSyncService git, string uid, string remote, string branch, string? token,
    GitRestoreSource source, string? rewrapPassword, IConfiguration config, IHostEnvironment env, CancellationToken ct)
{
    async Task Set(string key, string value)
    {
        var row = await db.Settings.FindAsync([key], ct);
        if (row is null) db.Settings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }

    await Set(GitKeys.RemoteUrl(uid), remote);
    await Set(GitKeys.Branch(uid), branch);
    if (!string.IsNullOrEmpty(token)) await Set(GitKeys.Token(uid), git.SealToken(token)!);
    await Set(GitKeys.Mode(uid), source.Mode);
    await Set(GitKeys.DataKey(uid), source.SealedKey ?? string.Empty);
    await Set(GitKeys.Crypto(uid), source.HeaderJson ?? string.Empty);
    await Set(GitKeys.Conflict(uid), string.Empty);
    await Set(GitKeys.LastError(uid), string.Empty);
    if (source.Mode == "encrypted" && !string.IsNullOrEmpty(rewrapPassword)) await db.SaveChangesAsync(ct);
    if (source.Mode == "encrypted" && !string.IsNullOrEmpty(rewrapPassword))
        await RewrapGitBackupKeyAsync(db, git, uid, rewrapPassword, ct);
    await db.SaveChangesAsync(ct);

    var mirror = PapyraPaths.UserGitMirrorDir(config, env.ContentRootPath, uid);
    if (Directory.Exists(mirror)) DeleteDirectoryForce(mirror);
}

// Withhold a secure note's body. Returns a COPY (never mutates the live vault
// object) with Body blanked, so `secure: true` notes travel as metadata only until
// the caller proves a biometric unlock. Non-secure notes pass through untouched.
static Note RedactSecure(Note note)
{
    if (!note.Secure) return note;
    return new Note
    {
        Id = note.Id,
        Title = note.Title,
        Tags = note.Tags,
        Color = note.Color,
        Pinned = note.Pinned,
        Archived = note.Archived,
        Kind = note.Kind,
        Trashed = note.Trashed,
        TrashedAt = note.TrashedAt,
        Secure = true,
        Body = string.Empty, // withheld — see /api/notes/{id}/secure
        Updated = note.Updated,
    };
}

// The refusal for a disabled account. Only ever given after the credential
// checked out, so it never tells a stranger whether an account exists.
static IResult AccountDisabled() => Results.Json(
    new { error = "This account has been disabled. Ask your Papyra administrator.", code = "account_disabled" },
    statusCode: StatusCodes.Status403Forbidden);

// SQLite hands DateTime back unmarked; the API always means UTC.
static DateTime? AsUtc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

static async Task RememberAdminOriginAsync(HttpContext http, string role, CancellationToken ct)
{
    if (role != "Admin" || IsApiKey(http.User) || http.User.Identity?.IsAuthenticated != true) return;
    var config = http.RequestServices.GetRequiredService<InstanceConfigStore>();
    var origin = http.PublicOrigin();
    if (config.GetOrEmpty(ServerKeys.KnownOrigin) != origin)
        await config.SetAsync(new Dictionary<string, string?> { [ServerKeys.KnownOrigin] = origin }, ct);
}

// When/browser/address rows for a security email about something done in a request.
static EmailDetail[] RequestDetails(User user, HttpContext http) =>
[
    new("When", SignInNotices.When(user, DateTime.UtcNow)),
    new("Browser", SignInNotices.Describe(http.Request.Headers.UserAgent.ToString())),
    new("Address", http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
];

// Admins who could still run the instance if this one stopped being one.
static Task<int> ActiveAdminsOtherThan(AppDbContext db, int userId, CancellationToken ct) =>
    db.Users.CountAsync(u => u.Role == "Admin" && u.Id != userId && u.DisabledUtc == null && u.DeletionScheduledUtc == null, ct);

// Account changes are told to the admins who didn't make them — two people
// running one server should each know when the other locks someone out.
static async Task TellOtherAdmins(
    AppDbContext db, EmailSender email, int actorId, string subject, string body, CancellationToken ct, int? exceptUserId = null)
{
    var admins = await db.Users
        .Where(u => u.Role == "Admin" && u.Id != actorId && u.Id != exceptUserId && u.DisabledUtc == null)
        .ToListAsync(ct);
    foreach (var a in admins)
        email.NotifyInBackground(a, NotificationCatalog.AdminAccountChanges, subject, body);
}

// The JSON body delivered to webhooks for a note event.
static object WebhookPayload(string eventName, Note note) => new
{
    @event = eventName,
    noteId = note.Id,
    title = note.Title,
    tags = note.Tags,
    pinned = note.Pinned,
    occurredAt = note.Updated,
};

// Mint the session cookie for a user. UserId rides as NameIdentifier so the
// services scope per-user storage (the Sprint 6.3 path jail keys off it).
// The server's own zone as an IANA id — what a Docker container's TZ sets. On
// Windows (development) the local zone has a Windows id; browsers want IANA.
static string ServerTimeZoneId()
{
    var local = TimeZoneInfo.Local;
    if (local.HasIanaId) return local.Id;
    return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var iana) ? iana : "UTC";
}

// Two-step sign-in applies: an authenticator exists, and it's an admin (always)
// or someone who left the switch on.
static bool NeedsSecondStep(User user, bool hasAuthenticator) =>
    hasAuthenticator && (user.Role == "Admin" || user.TwoFactorLogin);

static async Task ResetTwoFactorAsync(TotpService totp, User user, CancellationToken ct)
{
    await totp.ClearAsync(user.Id, ct);
    user.TwoFactorLogin = true;
}

// Sign an account out everywhere and forget the browsers it trusted.
static async Task ForgetSignInsAsync(AppDbContext db, int userId, CancellationToken ct)
{
    await Sessions.RevokeAllAsync(db, userId, ct: ct);
    await db.KnownDevices.Where(d => d.UserId == userId)
        .ExecuteUpdateAsync(u => u.SetProperty(d => d.TrustedUntilUtc, (DateTime?)null), ct);
}

// PUT payload for an upsert. Id comes from the route; the body carries metadata +
// markdown. Foreign frontmatter on an existing file is preserved by the engine.
public sealed record NoteWrite(
    string? Title,
    List<string>? Tags,
    string? Color,
    bool Pinned,
    bool Archived,
    string? Body,
    string? Kind = null,
    // Nullable on purpose: omitted means "leave the existing lock state alone".
    bool? Secure = null,
    NoteBase? Base = null);

public sealed record LogRetentionWrite(int Hours);
public sealed record ClientLogReport(string? Message, string? Type, string? Stack, string? ComponentStack, string? Route);

// An editor's unsaved draft, kept as a version (POST /api/notes/{id}/snapshots).
public sealed record DraftVersion(string? Title, string? Body);

// Manual ordering payload: the full desired map of note id → fractional sort key
// plus the note's mtime at drag time. Replaces the stored order wholesale.
public sealed record OrderWrite(List<OrderEntryDto>? Entries);
public sealed record OrderEntryDto(string Id, double Key, long SetAt);

// Category registry upsert: a curated tag name + optional colour.
public sealed record CategoryWrite(string? Name, string? Color);

// First-admin bootstrap payload. Username + password required; the rest is the
// guided setup: a verified email (the code from POST /setup/email/code), the
// vault PIN, time zone, theme, and a staged backup to restore into the account.
public sealed record SetupRequest(
    string? Username,
    string? Name,
    string? Email,
    string? Password,
    string? EmailCode = null,
    string? Pin = null,
    string? TimeZone = null,
    string? Theme = null,
    string? RestoreId = null,
    string? TotpSecret = null,
    string? TotpCode = null);

public sealed record SetupEmailCodeRequest(string? Email);
public sealed record SetupEmailVerifyRequest(string? Email, string? Code);
public sealed record SetupTotpRequest(string? Account);
public sealed record TotpVerifyRequest(string? Secret, string? Code);
public sealed record TotpEnableRequest(string? Secret, string? Code, string? Password, string? Name = null, string? ConfirmCode = null);
public sealed record StepUpCodeRequest(string? Code);

// A backup staged by POST /api/auth/setup/restore, waiting for POST /setup.
public sealed record SetupRestoreMeta(
    string? RemoteUrl, string? Branch, string? Token, string? Mode, string? SealedKey, string? HeaderJson);

// How a git backup being restored is stored: "plain", or "encrypted" with its data
// key (sealed for this server) and the repository key header (JSON).
public sealed record GitRestoreSource(string Mode, string? SealedKey, string? HeaderJson);
/// <param name="ViaEmail">Send the code by email even though an authenticator is set up.</param>
public sealed record EmailCodeRequest(string? Email, bool ViaEmail = false);

// Restore from a git backup: where it is, how to read it (the password it was
// sealed with, when encrypted), and whether to keep backing up there afterwards.
public sealed record GitRestoreRequest(
    string? RemoteUrl, string? Branch, string? Token, string? Password,
    bool KeepSyncing = true, string? AccountPassword = null);

// Login payload. Both required; failures answer with a generic 401.
public sealed record LoginRequest(
    string? Username,
    string? Password,
    bool? Remember = null);
public sealed record LoginCodeRequest(string? Ticket, string? Code = null);
public sealed record TwoFactorLoginRequest(bool Enabled, string? Code = null);

// Admin-provisioned user. Username is required; a blank Password means "generate
// one". Role defaults to "User". SendEmail mails the sign-in details, which needs
// an address and configured SMTP.
public sealed record ProvisionRequest(
    string? Username,
    string? Name,
    string? Email,
    string? Password,
    string? Role,
    bool? SendEmail = null);

// Admin password reset payload. A blank Password means "generate one".
public sealed record ResetRequest(
    string? Password,
    bool? SendEmail = null,
    bool? ResetTwoFactor = null);

// Admin request for a one-time reset link on someone else's account.
public sealed record RecoveryLinkRequest(bool? SendEmail = null);

// Self-service profile update (display name + email).
// Every field optional: null = leave it as it is (older clients send no username).
public sealed record ProfileRequest(
    string? Name, string? Email, string? Username = null, string? TimeZone = null,
    string? Theme = null, string? EmailCode = null, string? CurrentPassword = null, string? TotpCode = null);

// Self-service password change: verify Current, set Next.
public sealed record PasswordRequest(string? Current, string? Next);

// Admin SSO configuration payload. ClientSecret is null when the admin left the
// field blank, which means "keep whatever is stored".
public sealed record OidcTestRequest(string? Authority);
public sealed record SsoProviderWrite(
    string? Kind, string? DisplayName, string? Authority, string? ClientId, string? ClientSecret, bool? Enabled,
    string? Icon = null, string? IconData = null, string? HoverText = null);
public sealed record SsoDisplayWrite(string? Display);

// Admin SMTP configuration. Password is null when left blank (keep the stored one).
public sealed record SmtpConfigWrite(
    bool? Enabled, string? Host, int? Port, bool? UseSsl, string? Username, string? Password,
    string? FromAddress, string? FromName, string? PublicUrl);

// Optional override for the test-send recipient; defaults to the admin's own address.
public sealed record SmtpTestRequest(string? To);

// Admin AI configuration. A null key means "leave the stored one alone"; an empty
// string clears it. Same write-only contract as the SSO and SMTP secrets.
public sealed record AiConfigWrite(
    string? ChatProvider, string? EmbedProvider,
    string? OllamaBaseUrl, string? OllamaChatModel, string? OllamaEmbedModel,
    string? OpenAiBaseUrl, string? OpenAiChatModel, string? OpenAiEmbedModel, string? OpenAiKey,
    string? AnthropicChatModel, string? AnthropicKey);

// Which model to pull into Ollama. Validated against the curated download list.
public sealed record AiPullRequest(string? Model);

// Admin invitation: reserve a username for an address until the invitee sets a password.
public sealed record InviteRequest(string? Username, string? Email, string? Role);

// "I forgot my password" — accepts either the username or the email address.
public sealed record ForgotPasswordRequest(string? UsernameOrEmail);

// Redeem a reset or invite token by setting a password.
public sealed record ResetPasswordRequest(string? Token, string? Password);

// Which courtesy emails a user wants. Security mail is not listed: it is not optional.
public sealed record RoleChangeRequest(string? Role);
public sealed record DisableRequest(string? Reason);
public sealed record NotificationSwitch(string? Id, bool Enabled, string? Channel = null);
public sealed record NotificationPrefsWrite(bool? Mention, bool? Share, NotificationSwitch[]? Events = null);

// One mention-typeahead row. Deliberately just these two fields: the handle you
// have to type to ping someone, and enough to tell two similar handles apart.
public sealed record UserSuggestion(string Username, string Name);

// API key creation payload (just a human label).
public sealed record ApiKeyWrite(string? Name, string? Code = null, string? Scope = null);
public sealed record ClipPairWrite(string? Challenge, string? Name, string? Code);
public sealed record ClipClaimWrite(string? Verifier);
public sealed record RenameRequest(string? Name);
public sealed record AdminProfileRequest(string? Username, string? Name, string? Email);

// Webhook registration: which event, the target URL, and an optional shared secret
// (one is generated + returned once if omitted).
public sealed record WebhookWrite(string? Event, string? Url, string? Secret);

// Git-sync config. Token is write-only (null leaves the stored one untouched).
// Mode: "plain" | "encrypted" (null keeps the current one). Turning encryption on
// needs the account password, which becomes the backup's unlock.
public sealed record GitConfigWrite(string? RemoteUrl, string? Branch, string? Token, string? Mode = null, string? Password = null);

// Smart-collection creation: a display name + the serialized AND/OR rule set.
public sealed record SmartCollectionWrite(string? Name, string? RulesJson);
public sealed record CollectionSendWrite(string? Username);

// Set/change the vault PIN, with one proof of ownership (see POST /api/auth/vault/pin).
public sealed record VaultPinSetRequest(string? Pin, string? CurrentPin = null, string? Password = null);
public sealed record VaultUnlockRequest(string? Pin);

// WebAuthn enrolment: the browser's attestation response + a friendly device label.
public sealed record WebAuthnRegisterRequest(
    Fido2NetLib.AuthenticatorAttestationRawResponse? Response, string? Name);

// A question asked of the vault via retrieval-augmented chat.
/// <summary>
/// A question, optionally continuing an existing conversation. A null SessionId
/// starts a new one, which is what the panel sends on its first question.
/// </summary>
public sealed record AiChatRequest(string? Question, int? SessionId = null);

/// <summary>Rename a conversation.</summary>
public sealed record ChatSessionRename(string? Title);

// WebAuthn unlock: the browser's assertion response.
public sealed record WebAuthnAssertRequest(Fido2NetLib.AuthenticatorAssertionRawResponse? Response);
public sealed record PasskeyOptionsRequest(string? Username);
public sealed record ExportAuthorizeRequest(string? Code);
public sealed record AccountDeletePassword(string? Password);
public sealed record AccountDeleteRequest(string? Password, string? Code, string? ConfirmUsername);
public sealed record PasskeyVerifyRequest(string? Username, Fido2NetLib.AuthenticatorAssertionRawResponse? Response, bool? Remember = null);

// Encrypted-backup generation payload: the account password (verified, then reused
// as the vault encryption secret).
public sealed record BackupRequest(string? Password);

// OIDC SSO configuration (appsettings "Oidc"). SSO is enabled only when Authority
// and ClientId are both set; ClientSecret is needed for confidential clients.
public sealed class OidcSettings
{
    public string? Authority { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? DisplayName { get; set; }
}

// Share creation: kind (link|user) + access (view|edit). Link shares accept an
// optional expiry + max view count; user shares require a grantee username.
public sealed record ShareWrite(
    string? Kind, string? Access, string? GranteeUsername, DateTime? ExpiresUtc, int? MaxViews);

// Body-only edit payload for a shared note (sharees can't touch frontmatter).
public sealed record SharedBodyWrite(string? Body, string? Title = null);
public sealed record SharedPinWrite(bool Pinned);
public sealed record SharedTagsWrite(List<string>? Tags);
public sealed record SharedColorWrite(string? Color);
public sealed record ReshareWrite(string? GranteeUsername, string? Access);
public sealed record AccessRequestWrite(int? ShareId, int? InboxId, string? Access, int? NotificationId = null);
public sealed record AccessDecision(string? Access);

// Trash retention update: how many days a trashed note survives (-1/0/3/7/30/60).
public sealed record SettingsRequest(int TrashRetentionDays);

// Conflict resolution choice: "left" (keep parent), "right" (keep the copy),
// or "both" (promote the copy to a new note). The rejected .md is deleted either way.
public sealed record ResolveConflictRequest(
    string? Keep);

// Makes the implicit top-level Program class visible to WebApplicationFactory in integration tests.
public partial class Program { }

// Multi-select: a flag change applied to many notes at once.
public sealed record BulkNoteAction(List<string>? Ids, string? Action)
{
    // Generous for a person selecting cards; a guard against a runaway client.
    public const int MaxIds = 1000;
}

// Multi-select: share many notes with one user.
public sealed record BulkShareWrite(List<string>? NoteIds, string? GranteeUsername, string? Access);
