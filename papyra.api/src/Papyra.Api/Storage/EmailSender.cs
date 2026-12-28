using System.Net;
using System.Net.Mail;
using System.Threading.Channels;

namespace Papyra.Api.Storage;

/// <summary>Outcome of an attempted send, so callers can report a real reason.</summary>
public sealed record EmailResult(bool Sent, string? Error = null)
{
    public static readonly EmailResult NotConfigured = new(false, "Email is not configured.");
    public static readonly EmailResult OptedOut = new(false, "The recipient switched this email off.");
    public static EmailResult Ok() => new(true);
    public static EmailResult Fail(string error) => new(false, error);
}

/// <summary>
/// Outbound mail over SMTP, configured from the admin UI (see
/// <see cref="InstanceConfigStore"/> and <see cref="SmtpKeys"/>).
///
/// Deliberately built on <see cref="SmtpClient"/> from the BCL rather than a
/// mail library: Papyra sends a handful of short transactional messages, and the
/// project's rule is that a new dependency has to earn its place. If Papyra ever
/// needs modern OAuth2 SMTP or DKIM signing, that is the moment to reach for
/// MailKit — not before.
///
/// Every send is best-effort and never throws at the caller: mail failing must
/// not fail the action that triggered it. Nobody should lose a mention because
/// the SMTP host was briefly unreachable.
/// </summary>
public sealed class EmailSender
{
    private readonly InstanceConfigStore _config;
    private readonly ILogger<EmailSender> _logger;
    private readonly Channels.ChannelDeliveryService? _channels;

    public EmailSender(InstanceConfigStore config, ILogger<EmailSender> logger, Channels.ChannelDeliveryService? channels = null)
    {
        _config = config;
        _logger = logger;
        _channels = channels;
    }

    /// <summary>True when an admin has switched mail on and given it a host and sender.</summary>
    public bool IsConfigured =>
        _config.GetBool(SmtpKeys.Enabled)
        && _config.Has(SmtpKeys.Host)
        && _config.Has(SmtpKeys.FromAddress);

    /// <summary>
    /// The instance's public base URL, used to build links inside emails. Falls
    /// back to the request's own origin when the admin hasn't set one, because a
    /// reset link pointing at `localhost` is worse than useless in an inbox.
    /// </summary>
    public string PublicUrl(string requestOrigin) =>
        _config.Has(SmtpKeys.PublicUrl)
            ? _config.GetOrEmpty(SmtpKeys.PublicUrl).TrimEnd('/')
            : requestOrigin.TrimEnd('/');

    public string? TrustedOrigin =>
        _config.Has(SmtpKeys.PublicUrl) ? _config.GetOrEmpty(SmtpKeys.PublicUrl).TrimEnd('/')
        : _config.Has(ServerKeys.KnownOrigin) ? _config.GetOrEmpty(ServerKeys.KnownOrigin).TrimEnd('/')
        : null;

    public string LinkOrigin(string requestOrigin) => TrustedOrigin ?? requestOrigin.TrimEnd('/');

    /// <summary>
    /// Send a notification to a person, if they want it (see
    /// <see cref="NotificationCatalog"/> and <see cref="NotificationPrefs"/>).
    /// The one door every notification goes through, so a preference can't be
    /// forgotten at a call site — and the door push will go through later.
    /// </summary>
    public Task<EmailResult> NotifyAsync(
        Models.User user, string eventId, string subject, string body,
        IReadOnlyList<EmailDetail>? details = null, CancellationToken ct = default) =>
        NotifyAsync(user, user.Email, eventId, subject, body, details, ct);

    /// <summary>As above, to an explicit address (e.g. the old one, after a change).</summary>
    public async Task<EmailResult> NotifyAsync(
        Models.User user, string? toAddress, string eventId, string subject, string body,
        IReadOnlyList<EmailDetail>? details = null, CancellationToken ct = default)
    {
        // Chat channels first, and on their own terms: whether mail is set up, or wanted, says nothing
        // about whether this person has Discord, Telegram or ntfy connected.
        _channels?.Enqueue(user.Id, eventId, subject);
        if (!NotificationPrefs.Wants(user, eventId)) return EmailResult.OptedOut;
        if (string.IsNullOrWhiteSpace(toAddress)) return EmailResult.Fail("No recipient address.");
        return await SendAsync(toAddress, subject, body, details, ct);
    }

    public Task<EmailResult> SendAsync(
        string toAddress, string subject, string body, CancellationToken ct = default) =>
        SendAsync(toAddress, subject, body, details: null, ct);

    /// <summary>
    /// Send one message as plain text plus a matching HTML part (see
    /// <see cref="EmailTemplate"/>), optionally with a details table.
    /// </summary>
    public async Task<EmailResult> SendAsync(
        string toAddress, string subject, string body, IReadOnlyList<EmailDetail>? details, CancellationToken ct = default)
    {
        await _config.EnsureLoadedAsync(ct);
        if (!IsConfigured) return EmailResult.NotConfigured;
        if (string.IsNullOrWhiteSpace(toAddress)) return EmailResult.Fail("No recipient address.");

        try
        {
            using var message = new MailMessage
            {
                From = new MailAddress(
                    _config.GetOrEmpty(SmtpKeys.FromAddress),
                    _config.GetOrEmpty(SmtpKeys.FromName) is { Length: > 0 } n ? n : "Papyra"),
                Subject = subject,
                // The text part is the message as written; the HTML part is the
                // same words framed in Papyra's (light) paper design. Both come
                // from one string, so they can't drift apart.
                Body = EmailTemplate.PlainText(body, details),
                IsBodyHtml = false,
                BodyEncoding = System.Text.Encoding.UTF8,
                SubjectEncoding = System.Text.Encoding.UTF8,
            };
            var html = AlternateView.CreateAlternateViewFromString(
                EmailTemplate.Render(subject, body, details), System.Text.Encoding.UTF8, "text/html");
            // The logo travels inside the message (cid:), so it shows without
            // the mail client fetching anything from this server.
            if (EmailTemplate.LogoPng is { } logo)
                html.LinkedResources.Add(new LinkedResource(new MemoryStream(logo), "image/png")
                {
                    ContentId = EmailTemplate.LogoContentId,
                    TransferEncoding = System.Net.Mime.TransferEncoding.Base64,
                });
            message.AlternateViews.Add(html);
            message.To.Add(toAddress);

            using var client = new SmtpClient(_config.GetOrEmpty(SmtpKeys.Host))
            {
                Port = _config.GetInt(SmtpKeys.Port, 587),
                EnableSsl = _config.GetBool(SmtpKeys.UseSsl),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15_000,
            };

            // An empty username means an unauthenticated relay (common on a LAN
            // mail host); sending default network credentials there would be
            // wrong, so only attach credentials when they were actually given.
            if (_config.Has(SmtpKeys.Username))
            {
                client.UseDefaultCredentials = false;
                client.Credentials = new NetworkCredential(
                    _config.GetOrEmpty(SmtpKeys.Username),
                    _config.GetOrEmpty(SmtpKeys.Password));
            }

            await client.SendMailAsync(message, ct);
            return EmailResult.Ok();
        }
        catch (Exception ex)
        {
            // Logged, not thrown: see the class remarks.
            _logger.LogWarning(ex, "Email send failed to {Recipient}", toAddress);
            return EmailResult.Fail(ex.Message);
        }
    }

    // ── Outbox ───────────────────────────────────────────────────────────────
    // A notice about something the person just did ("a passkey was added", "new
    // sign-in") must not hold up the response: an SMTP round trip is a second or
    // more, up to the 15 s timeout, and the button that triggered it would look
    // frozen all that time. Those go through here and are sent by
    // EmailOutboxService. Bounded: a stuck mail host drops the oldest, never
    // grows memory.

    private sealed record OutboundMail(string To, string Subject, string Body, IReadOnlyList<EmailDetail>? Details);

    /// <summary>How many notices are waiting to be mailed. For tests.</summary>
    internal int QueuedCount => _outbox.Reader.Count;

    private readonly Channel<OutboundMail> _outbox = Channel.CreateBounded<OutboundMail>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    /// <summary>
    /// <see cref="NotifyAsync(Models.User, string, string, string, IReadOnlyList{EmailDetail}?, CancellationToken)"/>
    /// without waiting for it: the preference is checked now, the mail is sent
    /// shortly after. For notices whose outcome the caller doesn't report.
    /// </summary>
    public void NotifyInBackground(
        Models.User user, string eventId, string subject, string body, IReadOnlyList<EmailDetail>? details = null) =>
        NotifyInBackground(user, user.Email, eventId, subject, body, details);

    /// <summary>As above, to an explicit address (e.g. the old one, after a change).</summary>
    public void NotifyInBackground(
        Models.User user, string? toAddress, string eventId, string subject, string body,
        IReadOnlyList<EmailDetail>? details = null)
    {
        _channels?.Enqueue(user.Id, eventId, subject);
        if (!NotificationPrefs.Wants(user, eventId) || string.IsNullOrWhiteSpace(toAddress)) return;
        _outbox.Writer.TryWrite(new OutboundMail(toAddress, subject, body, details));
    }

    /// <summary>Send queued notices until <paramref name="stop"/> (see <see cref="EmailOutboxService"/>).</summary>
    internal async Task DrainOutboxAsync(CancellationToken stop)
    {
        await foreach (var mail in _outbox.Reader.ReadAllAsync(stop))
            await SendAsync(mail.To, mail.Subject, mail.Body, mail.Details, stop);
    }
}

/// <summary>Sends the notices <see cref="EmailSender.NotifyInBackground(Models.User, string, string, string, IReadOnlyList{EmailDetail}?)"/> queued.</summary>
public sealed class EmailOutboxService(EmailSender sender) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => sender.DrainOutboxAsync(stoppingToken);
}
