using System.Net;
using System.Net.Http.Json;
using Papyra.Api.Storage;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class SpeechDictationTests
{
    private static ByteArrayContent Audio(int bytes, bool wav = true)
    {
        var data = new byte[bytes];
        if (wav && bytes >= 12)
        {
            "RIFF"u8.CopyTo(data);
            "WAVE"u8.CopyTo(data.AsSpan(8));
        }
        return new ByteArrayContent(data);
    }

    [Fact]
    public Task WithoutAModel_DictationIsRefused_AndLimitsSaySo() => WithAppAsync(async app =>
    {
        var res = await app.Client.PostAsync("/api/transcription/dictate", Audio(100));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);

        var limits = await Json(await app.Client.GetAsync("/api/media/limits"));
        Assert.False(limits.GetProperty("dictation").GetBoolean());
    });

    [Fact]
    public Task AnExternalService_IsSwitchedOff_UnlessTheServerAllowsIt() => WithAppAsync(async app =>
    {
        var admin = await Json(await app.Client.GetAsync("/api/admin/transcription"));
        Assert.False(admin.GetProperty("externalAvailable").GetBoolean());

        var put = await app.Client.PutAsJsonAsync("/api/admin/transcription",
            new { engine = "external", url = "https://api.example.com/v1", model = "whisper-1" });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);

        var test = await app.Client.PostAsJsonAsync("/api/admin/transcription/test",
            new { url = "https://api.example.com/v1", model = "whisper-1" });
        Assert.Equal(HttpStatusCode.NotFound, test.StatusCode);
    });

    [Theory]
    [InlineData("[BLANK_AUDIO]", "")]
    [InlineData("(upbeat music)", "")]
    [InlineData(" Walked home. [BLANK_AUDIO]", "Walked home.")]
    [InlineData("*coughs* It rained  today.", "It rained today.")]
    [InlineData("We met (finally) at noon.", "We met (finally) at noon.")]
    public void NoiseMarkersAreNotTypedIn(string heard, string typed) =>
        Assert.Equal(typed, AudioTranscriptionService.CleanDictation(heard));

    [Fact]
    public void OnlyWavIsAccepted()
    {
        Assert.True(AudioTranscriptionService.IsWav(new MemoryStream(Audio(64).ReadAsByteArrayAsync().Result)));
        Assert.False(AudioTranscriptionService.IsWav(new MemoryStream(Audio(64, wav: false).ReadAsByteArrayAsync().Result)));
        Assert.False(AudioTranscriptionService.IsWav(new MemoryStream(new byte[10])));
    }
}
