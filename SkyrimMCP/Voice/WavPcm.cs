using System.Buffers.Binary;

namespace SkyrimMCP.Voice;

/// <summary>
/// FEAT-293: voice audio in the form Skyrim plays and FaceFXWrapper reads: a RIFF .wav, 16-bit PCM, one channel. ElevenLabs is asked for
/// raw 16-bit PCM at 22,050 Hz (no paid tier needed; 44.1 kHz output needs its Pro plan), which only needs a header; a .wav in any other
/// PCM or float layout, rate or channel count is converted too.
/// </summary>
public static class WavPcm
{
    /// <summary>The rate SkyLink's lines are written at. Skyrim plays any common rate; vanilla voice files are 44.1 kHz or lower.</summary>
    public const int SkyrimRate = 22050;

    /// <summary>What a .wav's header says: format tag (1 PCM, 3 float), channels, rate, bits, and where its samples are.</summary>
    public sealed record Info(int Format, int Channels, int SampleRate, int Bits, int DataOffset, int DataLength)
    {
        public int BlockAlign => Channels * (Bits / 8);
        public double Seconds => BlockAlign == 0 || SampleRate == 0 ? 0 : (double)(DataLength / BlockAlign) / SampleRate;
    }

    /// <summary>Reads a .wav's header. Throws InvalidDataException when it isn't a .wav SkyLink can read.</summary>
    public static Info Parse(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("not a RIFF/WAVE file");
        int? format = null, channels = null, rate = null, bits = null;
        var pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var id = wav.Slice(pos, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(pos + 4, 4));
            var body = pos + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > wav.Length) throw new InvalidDataException("the fmt chunk is too short");
                format = BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(body + 2, 2));
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(wav.Slice(body + 4, 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(body + 14, 2));
                // WAVE_FORMAT_EXTENSIBLE: the real format is the first two bytes of the sub-format GUID.
                if (format == 0xFFFE && size >= 40 && body + 26 <= wav.Length)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(wav.Slice(body + 24, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (format == null) throw new InvalidDataException("the data chunk comes before the fmt chunk");
                // A streamed .wav may give 0 or 0xFFFFFFFF as the size: take what is there.
                var length = size == 0 || size > (uint)(wav.Length - body) ? wav.Length - body : (int)size;
                var info = new Info(format.Value, channels!.Value, rate!.Value, bits!.Value, body, length);
                Check(info);
                return info with { DataLength = info.DataLength - info.DataLength % info.BlockAlign };
            }
            if (size > (uint)(wav.Length - body)) break;
            pos = body + (int)size + (int)(size & 1);   // chunks are padded to even sizes
        }
        throw new InvalidDataException("no data chunk");
    }

    private static void Check(Info info)
    {
        if (info.Channels is < 1 or > 8) throw new InvalidDataException($"{info.Channels} channels");
        if (info.SampleRate is < 4000 or > 192000) throw new InvalidDataException($"a sample rate of {info.SampleRate} Hz");
        var ok = info.Format == 1 && info.Bits is 8 or 16 or 24 or 32 || info.Format == 3 && info.Bits is 32 or 64;
        if (!ok) throw new InvalidDataException($"format {info.Format} with {info.Bits} bits per sample (PCM or float only)");
    }

    /// <summary>
    /// Any readable .wav, or raw signed 16-bit little-endian mono PCM at rawRate (what ElevenLabs' pcm_* formats return), as a 16-bit
    /// mono .wav at targetRate. Channels are averaged; other rates are resampled with a windowed-sinc filter.
    /// </summary>
    public static byte[] ToSkyrim(ReadOnlySpan<byte> audio, int rawRate, int targetRate = SkyrimRate)
    {
        float[] mono;
        int rate;
        if (audio.Length >= 12 && audio[..4].SequenceEqual("RIFF"u8))
        {
            var info = Parse(audio);
            (mono, rate) = (Mono(audio.Slice(info.DataOffset, info.DataLength), info), info.SampleRate);
        }
        else
        {
            if (rawRate is < 4000 or > 192000) throw new ArgumentOutOfRangeException(nameof(rawRate));
            var count = audio.Length / 2;
            mono = new float[count];
            for (var i = 0; i < count; i++) mono[i] = BinaryPrimitives.ReadInt16LittleEndian(audio.Slice(i * 2, 2)) / 32768f;
            rate = rawRate;
        }
        if (rate != targetRate) mono = Resample(mono, rate, targetRate);
        return Write16(mono, targetRate);
    }

    /// <summary>The samples as one channel of floats in -1..1.</summary>
    private static float[] Mono(ReadOnlySpan<byte> data, Info info)
    {
        var bytes = info.Bits / 8;
        var frames = data.Length / info.BlockAlign;
        var mono = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            double sum = 0;
            for (var c = 0; c < info.Channels; c++)
            {
                var s = data.Slice(f * info.BlockAlign + c * bytes, bytes);
                sum += (info.Format, info.Bits) switch
                {
                    (1, 8) => (s[0] - 128) / 128.0,
                    (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768.0,
                    (1, 24) => ((s[0] | s[1] << 8 | s[2] << 16) << 8 >> 8) / 8388608.0,
                    (1, 32) => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648.0,
                    (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(s),
                    _ => BinaryPrimitives.ReadDoubleLittleEndian(s),
                };
            }
            mono[f] = (float)(sum / info.Channels);
        }
        return mono;
    }

    /// <summary>
    /// Resamples with a Blackman-windowed sinc, 16 zero crossings each side, its cut-off below the lower of the two Nyquist rates
    /// (so going down doesn't fold high sounds back as noise). Weights are normalised so a steady level stays the same.
    /// </summary>
    public static float[] Resample(float[] input, int fromRate, int toRate)
    {
        if (fromRate == toRate || input.Length == 0) return (float[])input.Clone();
        const int zeroCrossings = 16;
        var ratio = (double)toRate / fromRate;
        var cutoff = Math.Min(1.0, ratio) * 0.97;            // as a fraction of the input's Nyquist rate
        var halfWidth = zeroCrossings / cutoff;              // in input samples
        var outLength = (int)Math.Round(input.LongLength * ratio);
        var output = new float[outLength];
        for (var i = 0; i < outLength; i++)
        {
            var t = i / ratio;                               // position in the input
            var first = (int)Math.Ceiling(t - halfWidth);
            var last = (int)Math.Floor(t + halfWidth);
            double sum = 0, weights = 0;
            for (var k = Math.Max(0, first); k <= Math.Min(input.Length - 1, last); k++)
            {
                var x = t - k;
                var w = Sinc(cutoff * x) * Blackman(x / halfWidth);
                sum += input[k] * w;
                weights += w;
            }
            output[i] = weights > 1e-9 ? (float)(sum / weights) : 0f;
        }
        return output;
    }

    private static double Sinc(double x) => Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    // x in -1..1 across the window.
    private static double Blackman(double x) =>
        Math.Abs(x) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * x) + 0.08 * Math.Cos(2 * Math.PI * x);

    /// <summary>Writes floats in -1..1 as a 16-bit mono PCM .wav (clipped, rounded).</summary>
    public static byte[] Write16(ReadOnlySpan<float> mono, int rate)
    {
        var dataLength = mono.Length * 2;
        var wav = new byte[44 + dataLength];
        var w = wav.AsSpan();
        "RIFF"u8.CopyTo(w);
        BinaryPrimitives.WriteUInt32LittleEndian(w[4..], (uint)(36 + dataLength));
        "WAVE"u8.CopyTo(w[8..]);
        "fmt "u8.CopyTo(w[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(w[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(w[20..], 1);            // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(w[22..], 1);            // mono
        BinaryPrimitives.WriteUInt32LittleEndian(w[24..], (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(w[28..], (uint)(rate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(w[32..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(w[34..], 16);
        "data"u8.CopyTo(w[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(w[40..], (uint)dataLength);
        for (var i = 0; i < mono.Length; i++)
        {
            var v = Math.Clamp(mono[i], -1f, 1f) * 32767f;
            BinaryPrimitives.WriteInt16LittleEndian(w[(44 + i * 2)..], (short)Math.Round(v));
        }
        return wav;
    }

    /// <summary>Seconds of silence as a 16-bit mono .wav (the stand-in files the game is given at start).</summary>
    public static byte[] Silence(double seconds, int rate = SkyrimRate) => Write16(new float[(int)(seconds * rate)], rate);

    /// <summary>A .wav's length in seconds.</summary>
    public static double Seconds(ReadOnlySpan<byte> wav) => Parse(wav).Seconds;

    /// <summary>
    /// The quick checks behind `dotnet SkyrimMCP.dll --check-voice` (run from WSL, no game): raw PCM wrapped, stereo 24 kHz float and
    /// 8-bit files converted, the resampler keeping a tone's level and pitch. Returns the failures (empty when all pass).
    /// </summary>
    public static List<string> SelfCheck()
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }

        // Raw ElevenLabs-style PCM at 22,050 Hz: wrapped as is.
        var raw = new byte[22050 * 2];
        for (var i = 0; i < 22050; i++) BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * i / 22050.0) * 16000));
        var wav = ToSkyrim(raw, 22050);
        var info = Parse(wav);
        Expect(info is { Format: 1, Channels: 1, SampleRate: 22050, Bits: 16, DataOffset: 44 } && info.DataLength == raw.Length, "raw PCM: header");
        Expect(wav.AsSpan(44).SequenceEqual(raw), "raw PCM: samples changed");
        Expect(Math.Abs(info.Seconds - 1.0) < 1e-9, "raw PCM: length");

        // Stereo 32-bit float at 24 kHz with a LIST chunk before data: averaged and resampled.
        var frames = 24000;
        var stereo = new List<byte>();
        stereo.AddRange("RIFF"u8.ToArray()); stereo.AddRange(new byte[4]); stereo.AddRange("WAVE"u8.ToArray());
        stereo.AddRange("fmt "u8.ToArray()); stereo.AddRange(BitConverter.GetBytes(16)); stereo.AddRange(BitConverter.GetBytes((short)3));
        stereo.AddRange(BitConverter.GetBytes((short)2)); stereo.AddRange(BitConverter.GetBytes(24000)); stereo.AddRange(BitConverter.GetBytes(24000 * 8));
        stereo.AddRange(BitConverter.GetBytes((short)8)); stereo.AddRange(BitConverter.GetBytes((short)32));
        stereo.AddRange("LIST"u8.ToArray()); stereo.AddRange(BitConverter.GetBytes(3)); stereo.AddRange(new byte[] { 1, 2, 3, 0 });   // odd size, padded
        stereo.AddRange("data"u8.ToArray()); stereo.AddRange(BitConverter.GetBytes(frames * 8));
        for (var i = 0; i < frames; i++)
        {
            var s = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / 24000.0));
            stereo.AddRange(BitConverter.GetBytes(s)); stereo.AddRange(BitConverter.GetBytes(s * 0.5f));   // left full, right half
        }
        var converted = ToSkyrim(stereo.ToArray(), 0);
        var ci = Parse(converted);
        Expect(ci is { Channels: 1, SampleRate: 22050, Bits: 16 }, "float stereo: header");
        Expect(Math.Abs(ci.Seconds - 1.0) < 0.001, $"float stereo: length {ci.Seconds:F4} s");
        var samples = Samples(converted, ci);
        // Peak of the averaged tone: 0.5 * (1 + 0.5) / 2 = 0.375, away from the edges.
        var peak = samples.Skip(1000).Take(samples.Length - 2000).Max(Math.Abs);
        Expect(Math.Abs(peak - 0.375) < 0.01, $"float stereo: level {peak:F3}, expected 0.375");
        var crossings = Enumerable.Range(1001, samples.Length - 2002).Count(i => samples[i - 1] < 0 && samples[i] >= 0);
        var hz = crossings * 22050.0 / (samples.Length - 2002);
        Expect(Math.Abs(hz - 1000) < 5, $"float stereo: pitch {hz:F1} Hz, expected 1000");

        // 8-bit unsigned at 11,025 Hz goes up to 22,050 Hz.
        var eight = new byte[44 + 11025];
        WriteHeader(eight, 1, 1, 11025, 8, 11025);
        for (var i = 0; i < 11025; i++) eight[44 + i] = (byte)(128 + 100 * Math.Sin(2 * Math.PI * 300 * i / 11025.0));
        var up = Parse(ToSkyrim(eight, 0));
        Expect(up.SampleRate == 22050 && Math.Abs(up.Seconds - 1.0) < 0.001, "8-bit: rate or length");

        // 44.1 kHz down to 22.05 kHz: a 15 kHz tone (above the new Nyquist rate) must be filtered out, not folded back.
        var high = new byte[44100 * 2];
        for (var i = 0; i < 44100; i++) BinaryPrimitives.WriteInt16LittleEndian(high.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 15000 * i / 44100.0) * 16000));
        var down = ToSkyrim(high, 44100);
        var dl = Samples(down, Parse(down));
        var leak = dl.Skip(1000).Take(dl.Length - 2000).Max(Math.Abs);
        Expect(leak < 0.02, $"downsampling: a 15 kHz tone leaked through at {leak:F3}");

        // Bad input is refused with a reason.
        try { Parse("RIFX0000WAVE"u8); failures.Add("RIFX accepted"); } catch (InvalidDataException) { }
        var silence = Silence(0.5);
        Expect(Math.Abs(Seconds(silence) - 0.5) < 1e-6, "silence: length");
        return failures;
    }

    private static float[] Samples(byte[] wav, Info info) =>
        Enumerable.Range(0, info.DataLength / 2).Select(i => BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(info.DataOffset + i * 2)) / 32768f).ToArray();

    private static void WriteHeader(byte[] w, int format, int channels, int rate, int bits, int dataLength)
    {
        "RIFF"u8.CopyTo(w); BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(4), (uint)(36 + dataLength)); "WAVE"u8.CopyTo(w.AsSpan(8));
        "fmt "u8.CopyTo(w.AsSpan(12)); BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(20), (ushort)format); BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(22), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(24), (uint)rate); BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(28), (uint)(rate * channels * bits / 8));
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(32), (ushort)(channels * bits / 8)); BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(34), (ushort)bits);
        "data"u8.CopyTo(w.AsSpan(36)); BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(40), (uint)dataLength);
    }
}
