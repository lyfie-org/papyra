using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Papyra.Api.Storage.Speech;

public static class SpeechRefusals
{
    public const string Limit = "limit";
    public const string Key = "key";
    public const string TooLarge = "too_large";
    public const string Refused = "refused";
    public const string Blocked = "blocked";
}

public sealed record Transcribed(string Text, double? Seconds);

public sealed class ExternalTranscriber(OutboundPolicy outbound)
{
    private const int MaxReply = 2 * 1024 * 1024;

    internal TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    public async Task<Transcribed> SendAsync(ExternalEndpoint endpoint, Stream audio, string fileName, CancellationToken ct)
    {
        using var client = outbound.CreateClient(Timeout);
        client.MaxResponseContentBufferSize = MaxReply;
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue(ContentType(fileName));
        form.Add(file, "file", fileName);
        form.Add(new StringContent(endpoint.Model), "model");
        form.Add(new StringContent("json"), "response_format");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Target) { Content = form };
        if (endpoint.Key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Key);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (HttpRequestException ex) when (OutboundPolicy.IsBlocked(ex))
        {
            throw new MediaJobRefused(SpeechRefusals.Blocked);
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 401 or 403) throw new MediaJobRefused(SpeechRefusals.Key);
            if (status == 413) throw new MediaJobRefused(SpeechRefusals.TooLarge);
            if (status == 429 || status >= 500 || status == (int)HttpStatusCode.RequestTimeout)
                throw new HttpRequestException($"The transcription service answered {status}.");
            if (!response.IsSuccessStatusCode) throw new MediaJobRefused(SpeechRefusals.Refused);
            return Read(await response.Content.ReadAsStringAsync(ct));
        }
    }

    private static Transcribed Read(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                throw new MediaJobRefused(SpeechRefusals.Refused);
            double? seconds = root.TryGetProperty("duration", out var d) && d.TryGetDouble(out var duration) ? duration
                : root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
                    && usage.TryGetProperty("seconds", out var s) && s.TryGetDouble(out var billed) ? billed
                : null;
            return new Transcribed(text.GetString()!.Trim(), seconds);
        }
        catch (JsonException)
        {
            throw new MediaJobRefused(SpeechRefusals.Refused);
        }
    }

    private static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".weba" or ".webm" => "audio/webm",
        ".m4a" => "audio/mp4",
        ".mp3" => "audio/mpeg",
        ".ogg" or ".opus" => "audio/ogg",
        ".flac" => "audio/flac",
        _ => "application/octet-stream",
    };
}
