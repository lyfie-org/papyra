using Papyra.Api.Storage;
using Papyra.Api.Storage.Speech;

namespace Papyra.Tests;

public sealed class SpeechVoiceTests
{
    private static (int Channels, int Rate, double Seconds, double Loud) Describe(MemoryStream wav)
    {
        var bytes = wav.ToArray();
        var samples = Enumerable.Range(0, (bytes.Length - 44) / 2).Select(i => Math.Abs((int)BitConverter.ToInt16(bytes, 44 + i * 2))).ToList();
        return (BitConverter.ToInt16(bytes, 22), BitConverter.ToInt32(bytes, 24), samples.Count / 16000d, samples.Max());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVoiceMessage_BecomesTheWavTheEngineReads(bool stereo)
    {
        using var wav = OggOpus.ToWav(new MemoryStream(stereo ? AudioSamples.Stereo : AudioSamples.Tone));
        var (channels, rate, seconds, loud) = Describe(wav!);
        Assert.Equal((1, 16000), (channels, rate));
        Assert.InRange(seconds, 0.98, 1.03);
        Assert.InRange(loud, 1000, 32767);
    }

    [Fact]
    public void AnythingElse_IsRefused_WithoutThrowing()
    {
        Assert.Null(OggOpus.ToWav(new MemoryStream(AudioSamples.Vorbis)));
        Assert.Null(OggOpus.ToWav(new MemoryStream([1, 2, 3, 4])));
        Assert.Null(OggOpus.ToWav(new MemoryStream("OggS but not really, not at all, no"u8.ToArray())));
        Assert.Null(OggOpus.ToWav(new MemoryStream(AudioSamples.Tone[..60])));
        var broken = AudioSamples.Tone.ToArray();
        Array.Fill(broken, (byte)0xFF, broken.Length / 2, broken.Length / 4);
        OggOpus.ToWav(new MemoryStream(broken))?.Dispose();
    }

    [Theory]
    [InlineData("![[a.opus]]\n", "![[a.opus]]\n\nL\n")]
    [InlineData("x\n\n![[a.opus]]\n\ny\n", "x\n\n![[a.opus]]\n\nL\n\ny\n")]
    [InlineData("![[a.opus]]\nrest\n", "![[a.opus]]\n\nL\n\nrest\n")]
    [InlineData("x\r\n![[a.opus]]", "x\r\n![[a.opus]]\r\n\r\nL")]
    public void TheWords_GoRightUnderTheRecording(string body, string expected)
        => Assert.Equal(expected, AudioTranscriptionService.InsertUnder(body, "a.opus", "L"));

    [Fact]
    public void WithoutTheRecording_NothingIsWritten()
        => Assert.Null(AudioTranscriptionService.InsertUnder("text", "a.opus", "L"));

    [Fact]
    public void TheLines_StayOnOneLine()
    {
        Assert.Equal("> [Transcription]: one two", AudioTranscriptionService.NoteQuote(" one\ntwo "));
        Assert.Equal("*Transcript: one two*", AudioTranscriptionService.DayLine("one\r\n\r\ntwo"));
    }
}
