using System.Buffers.Binary;
using System.Text;
using Concentus;

namespace Papyra.Api.Storage.Speech;

public static class OggOpus
{
    private const int Rate = 16000;
    private const int MaxFrame = Rate * 120 / 1000;
    private const int MaxSamples = Rate * 60 * 30;
    private const int MaxPacket = 128 * 1024;

    public static MemoryStream? ToWav(Stream source)
    {
        try
        {
            using var packets = Packets(source).GetEnumerator();
            if (!packets.MoveNext() || packets.Current is not { Length: >= 19 } head
                || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8) || head[9] is < 1 or > 2 || head[18] != 0) return null;
            var skip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10)) / (48000 / Rate);
            if (!packets.MoveNext()) return null;

            using var decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
            var pcm = new short[MaxFrame];
            var samples = new MemoryStream();
            while (packets.MoveNext() && samples.Length < MaxSamples * 2L)
            {
                var count = decoder.Decode(packets.Current, pcm, MaxFrame, false);
                var from = Math.Min(skip, count);
                skip -= from;
                for (var i = from; i < count; i++)
                {
                    samples.WriteByte((byte)pcm[i]);
                    samples.WriteByte((byte)(pcm[i] >> 8));
                }
            }
            return samples.Length == 0 ? null : Wrap(samples);
        }
        catch (Exception ex) when (ex is OpusException or IOException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private static IEnumerable<byte[]> Packets(Stream source)
    {
        var header = new byte[27];
        var packet = new MemoryStream();
        int? stream = null;
        while (source.ReadAtLeast(header, header.Length, false) == header.Length)
        {
            if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0) throw new InvalidDataException("Not an Ogg page.");
            var serial = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(14));
            var table = new byte[header[26]];
            source.ReadExactly(table);
            var body = new byte[table.Sum(b => (int)b)];
            source.ReadExactly(body);
            stream ??= serial;
            if (serial != stream) continue;

            var at = 0;
            foreach (var length in table)
            {
                packet.Write(body, at, length);
                at += length;
                if (packet.Length > MaxPacket) throw new InvalidDataException("Packet too large.");
                if (length == 255) continue;
                yield return packet.ToArray();
                packet.SetLength(0);
            }
        }
    }

    private static MemoryStream Wrap(MemoryStream samples)
    {
        var data = (int)samples.Length;
        var wav = new MemoryStream(44 + data);
        using (var writer = new BinaryWriter(wav, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + data);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(Rate);
            writer.Write(Rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(data);
            writer.Write(samples.GetBuffer(), 0, data);
        }
        wav.Position = 0;
        return wav;
    }
}
