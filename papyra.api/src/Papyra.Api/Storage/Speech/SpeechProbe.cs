using System.Diagnostics;
using System.Text;
using Whisper.net;

namespace Papyra.Api.Storage.Speech;

public interface ISpeechProbe
{
    Task<bool> WorksAsync(string modelPath, CancellationToken ct);
}

public sealed class SpeechProbe(ILogger<SpeechProbe> logger) : ISpeechProbe
{
    public const string Argument = "--speech-probe";
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    public async Task<bool> WorksAsync(string modelPath, CancellationToken ct)
    {
        var host = Environment.ProcessPath;
        if (host is null) return false;
        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(SpeechProbe).Assembly.Location);
        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(modelPath);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        using var process = Process.Start(start);
        if (process is null) return false;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            await Task.WhenAll(output, errors);
            if (process.ExitCode != 0) logger.LogWarning("The speech engine did not start (exit {Code}).", process.ExitCode);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("The speech engine did not answer in time.");
            return false;
        }
    }

    public static async Task<int> RunAsync(string modelPath)
    {
        try
        {
            using var factory = WhisperFactory.FromPath(modelPath);
            using var processor = factory.CreateBuilder().Build();
            using var silence = Silence(seconds: 1);
            await foreach (var _ in processor.ProcessAsync(silence)) { }
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    internal static MemoryStream Silence(int seconds)
    {
        const int rate = 16000;
        var data = rate * seconds * 2;
        var stream = new MemoryStream();
        using (var wav = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
        {
            wav.Write("RIFF"u8);
            wav.Write(36 + data);
            wav.Write("WAVEfmt "u8);
            wav.Write(16);
            wav.Write((short)1);
            wav.Write((short)1);
            wav.Write(rate);
            wav.Write(rate * 2);
            wav.Write((short)2);
            wav.Write((short)16);
            wav.Write("data"u8);
            wav.Write(data);
            wav.Write(new byte[data]);
        }
        stream.Position = 0;
        return stream;
    }
}
