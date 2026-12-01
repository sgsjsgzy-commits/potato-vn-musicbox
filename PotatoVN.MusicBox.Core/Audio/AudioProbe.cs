using System.Buffers.Binary;
using System.Text;

namespace MusicBox.Core.Audio;

/// <summary>
/// Lightweight audio metadata probing without external decoders. Reads the
/// container headers of Ogg Vorbis/Opus, MP3 (with or without ID3), WAV and
/// FLAC to determine the duration shown in the playlist.
/// </summary>
public static class AudioProbe
{
    public static readonly string[] PlayableExtensions =
    [
        ".ogg", ".opus", ".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma",
        ".aif", ".aiff", ".nwa", ".rpgmvo", ".ogg_", ".m4a_",
    ];

    /// <summary>
    /// Containers an archive can hold that are audio but not decodable here
    /// (the engine's own codec). They are listed for information only. ".owp"
    /// is deliberately absent: it is a masked Ogg stream, not a private codec.
    /// </summary>
    public static readonly string[] UndecodableAudioExtensions =
        [".mio", ".ems", ".lac"];

    public static bool IsPlayableExtension(string name) =>
        PlayableExtensions.Contains(Path.GetExtension(name).ToLowerInvariant());

    public static bool IsUndecodableAudio(string name) =>
        UndecodableAudioExtensions.Contains(Path.GetExtension(name).ToLowerInvariant());

    /// <summary>Returns duration in seconds, or 0 when it cannot be determined.</summary>
    public static double GetDuration(Stream stream) => GetDuration(stream, fileNameHint: null, sourcePathHint: null);

    /// <summary>Returns duration in seconds using optional filename/path hints for wrapper formats.</summary>
    public static double GetDuration(Stream stream, string? fileNameHint, string? sourcePathHint = null)
    {
        try
        {
            if (!stream.CanSeek) return 0;

            string ext = string.IsNullOrWhiteSpace(fileNameHint)
                ? string.Empty
                : Path.GetExtension(fileNameHint).ToLowerInvariant();

            if (ext == ".nwa")
                return NwaDecoder.GetDuration(stream);

            if (RpgMakerDecoder.IsEncryptedExtension(ext))
            {
                using var decrypted = RpgMakerDecoder.TryOpenDecryptedStream(
                    stream, fileNameHint!, sourcePathHint, leaveOpen: true);
                return decrypted is not null ? GetDuration(decrypted, fileNameHint: null) : 0;
            }

            long start = stream.Position;

            Span<byte> head = stackalloc byte[12];
            int read = stream.Read(head);
            stream.Position = start;
            if (read < 12) return 0;

            if (head[..4].SequenceEqual("OggS"u8))
                return ProbeOgg(stream);

            if (head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WAVE"u8))
                return ProbeWav(stream);

            if (head[..4].SequenceEqual("FORM"u8)
                && (head[8..12].SequenceEqual("AIFF"u8) || head[8..12].SequenceEqual("AIFC"u8)))
                return ProbeAiff(stream);

            if (head[..4].SequenceEqual("fLaC"u8))
                return ProbeFlac(stream);

            if (head[4..8].SequenceEqual("ftyp"u8))
                return ProbeMp4(stream);

            if (head[..3].SequenceEqual("ID3"u8))
                return ProbeMp3(stream, skipId3: true);

            if (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0)
                return ProbeMp3(stream, skipId3: false);

            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private static double ProbeOgg(Stream stream)
    {
        long length = stream.Length;
        if (length < 64) return 0;

        // Read the last 64 KB and find the final page header, which carries the
        // absolute granule position (sample count).
        int tailSize = (int)Math.Min(64 * 1024, length);
        var tail = new byte[tailSize];
        stream.Position = length - tailSize;
        stream.ReadExactly(tail);

        int lastPage = -1;
        for (int i = tailSize - 14; i >= 0; i--)
        {
            if (tail[i] == 'O' && tail[i + 1] == 'g' && tail[i + 2] == 'g' && tail[i + 3] == 'S')
            {
                lastPage = i;
                break;
            }
        }

        if (lastPage < 0) return 0;

        long granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(lastPage + 6));
        if (granule <= 0) return 0;

        // Identify codec from the first page: "vorbis" or "OpusHead".
        var header = new byte[Math.Min(128, length)];
        stream.Position = 0;
        stream.ReadExactly(header);

        bool isOpus = IndexOf(header, "OpusHead"u8) >= 0;
        bool isVorbis = IndexOf(header, "vorbis"u8) >= 0;

        if (isOpus) return granule / 48000.0;
        if (isVorbis) return ProbeVorbisRate(header, granule);

        return 0;
    }

    private static double ProbeVorbisRate(byte[] header, long granule)
    {
        // Identification packet: 1-byte packet type, "vorbis", uint32 version,
        // byte channels, uint32 sample rate. So the rate sits 11 bytes after
        // the start of the "vorbis" marker.
        int index = IndexOf(header, "vorbis"u8);
        if (index < 0 || index + 15 > header.Length) return 0;

        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(index + 11));
        return sampleRate is > 1000 and < 1_000_000 ? granule / (double)sampleRate : 0;
    }

    private static double ProbeWav(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        stream.Position = 12;

        int byteRate = 0;
        long dataSize = 0;

        while (stream.Position + 8 <= stream.Length)
        {
            string chunk = Encoding.ASCII.GetString(reader.ReadBytes(4));
            int size = reader.ReadInt32();

            if (chunk == "fmt " && size >= 16)
            {
                reader.ReadInt16(); // format
                reader.ReadInt16(); // channels
                reader.ReadInt32(); // sample rate
                byteRate = reader.ReadInt32();
                stream.Position += Math.Max(0, size - 12);
            }
            else if (chunk == "data")
            {
                dataSize = size;
                break;
            }
            else
            {
                stream.Position += size + (size & 1);
            }
        }

        return byteRate > 0 ? dataSize / (double)byteRate : 0;
    }

    private static double ProbeAiff(Stream stream)
    {
        stream.Position = 12;
        Span<byte> hdr = stackalloc byte[8];
        Span<byte> comm = stackalloc byte[18];

        for (int i = 0; i < 64 && stream.Position + 8 <= stream.Length; i++)
        {
            if (stream.Read(hdr) != 8) break;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..8]);

            if (hdr[..4].SequenceEqual("COMM"u8) && size >= 18 && stream.Position + 18 <= stream.Length)
            {
                if (stream.Read(comm) != 18) return 0;
                uint sampleFrames = BinaryPrimitives.ReadUInt32BigEndian(comm[2..6]);
                double sampleRate = ReadIeeeExtended80(comm[8..18]);
                return sampleRate > 0 && sampleFrames > 0 ? sampleFrames / sampleRate : 0;
            }

            long skip = size + (size & 1);
            if (skip <= 0 || stream.Position + skip > stream.Length) break;
            stream.Position += skip;
        }

        return 0;
    }

    private static double ReadIeeeExtended80(ReadOnlySpan<byte> bytes)
    {
        int expRaw = ((bytes[0] & 0x7F) << 8) | bytes[1];
        ulong mantissa = BinaryPrimitives.ReadUInt64BigEndian(bytes[2..10]);
        if (expRaw == 0 && mantissa == 0) return 0;
        if (expRaw == 0x7FFF) return 0;
        int exp = expRaw - 16383;
        return mantissa * Math.Pow(2.0, exp - 63);
    }

    private static double ProbeMp4(Stream stream)
    {
        long moovStart = -1, moovEnd = -1;
        if (!TryFindAtom(stream, 0, stream.Length, "moov"u8, out moovStart, out moovEnd))
            return 0;

        if (!TryFindAtom(stream, moovStart, moovEnd, "mvhd"u8, out long mvhdStart, out long mvhdEnd))
            return 0;

        int payloadLen = (int)Math.Min(64, mvhdEnd - mvhdStart);
        if (payloadLen < 20) return 0;

        byte[] buf = new byte[payloadLen];
        stream.Position = mvhdStart;
        stream.ReadExactly(buf);

        byte version = buf[0];
        if (version == 0 && payloadLen >= 20)
        {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
            uint duration = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
            return timescale > 0 ? duration / (double)timescale : 0;
        }

        if (version == 1 && payloadLen >= 32)
        {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
            ulong duration = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24, 8));
            return timescale > 0 ? duration / (double)timescale : 0;
        }

        return 0;
    }

    private static bool TryFindAtom(
        Stream stream,
        long rangeStart,
        long rangeEnd,
        ReadOnlySpan<byte> targetType,
        out long payloadStart,
        out long payloadEnd)
    {
        payloadStart = 0;
        payloadEnd = 0;
        Span<byte> hdr = stackalloc byte[8];
        Span<byte> extSizeBuf = stackalloc byte[8];

        long pos = rangeStart;
        for (int i = 0; i < 256 && pos + 8 <= rangeEnd; i++)
        {
            stream.Position = pos;
            if (stream.Read(hdr) != 8) break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            long headerLen = 8;
            long totalSize;

            if (size32 == 0)
            {
                totalSize = rangeEnd - pos;
            }
            else if (size32 == 1)
            {
                if (pos + 16 > rangeEnd || stream.Read(extSizeBuf) != 8) break;
                ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(extSizeBuf);
                if (size64 < 16 || size64 > long.MaxValue) break;
                totalSize = (long)size64;
                headerLen = 16;
            }
            else
            {
                totalSize = size32;
            }

            if (totalSize < headerLen || pos + totalSize > rangeEnd) break;

            if (hdr[4..8].SequenceEqual(targetType))
            {
                payloadStart = pos + headerLen;
                payloadEnd = pos + totalSize;
                return true;
            }

            pos += totalSize;
        }

        return false;
    }

    private static double ProbeFlac(Stream stream)
    {
        // "fLaC" (4 bytes) + metadata block header (4 bytes), then the 34-byte
        // STREAMINFO block. Within it: sample rate is a 20-bit field starting
        // at byte 10, total samples a 36-bit field starting mid-byte 13.
        var block = new byte[34];
        stream.Position = 8;
        int read = stream.Read(block);
        if (read < 18) return 0;

        long sampleRate = ((long)(block[10] & 0xFF) << 12)
                          | ((long)(block[11] & 0xFF) << 4)
                          | (uint)((block[12] >> 4) & 0xF);
        long totalSamples = ((long)(block[13] & 0x0F) << 32)
                            | ((long)(block[14] & 0xFF) << 24)
                            | ((long)(block[15] & 0xFF) << 16)
                            | ((long)(block[16] & 0xFF) << 8)
                            | (block[17] & 0xFFL);

        return sampleRate > 0 ? totalSamples / (double)sampleRate : 0;
    }

    private static double ProbeMp3(Stream stream, bool skipId3)
    {
        stream.Position = 0;
        if (skipId3)
        {
            var header = new byte[10];
            stream.ReadExactly(header);
            int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14)
                       | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
            stream.Position = 10 + size;
        }

        long audioStart = stream.Position;
        var frame = new byte[4];
        if (stream.Read(frame) != 4) return 0;
        if (frame[0] != 0xFF || (frame[1] & 0xE0) != 0xE0) return 0;

        int versionBits = (frame[1] >> 3) & 3; // 3 = MPEG1, 2 = MPEG2, 0 = MPEG2.5
        int layerBits = (frame[1] >> 1) & 3;   // 1 = Layer III
        int bitrateIndex = (frame[2] >> 4) & 0xF;
        int sampleRateIndex = (frame[2] >> 2) & 3;
        int padding = (frame[2] >> 1) & 1;

        if (layerBits != 1 || bitrateIndex is 0 or 15 || sampleRateIndex == 3) return 0;

        int[] mpeg1Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
        int[] mpeg2Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
        int[] sampleRates = [44100, 48000, 32000];

        int bitrate = versionBits == 3
            ? mpeg1Bitrates[bitrateIndex]
            : mpeg2Bitrates[bitrateIndex];
        int sampleRate = sampleRates[sampleRateIndex] >> (versionBits == 3 ? 0 : versionBits == 2 ? 1 : 2);

        if (bitrate <= 0 || sampleRate <= 0) return 0;

        int frameLength = (versionBits == 3 ? 144 : 72) * bitrate * 1000 / sampleRate + padding;
        long audioBytes = stream.Length - audioStart;
        if (frameLength <= 0) return 0;

        int samplesPerFrame = versionBits == 3 ? 1152 : 576;
        long frames = audioBytes / frameLength;
        return frames * samplesPerFrame / (double)sampleRate;
    }

    private static int IndexOf(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        }

        return -1;
    }

    /// <summary>
    /// Reads the text comments a container carries (Vorbis comment, OpusTags,
    /// ID3v2 text frames, FLAC Vorbis comment). Engines usually leave these
    /// empty, but soundtrack releases fill in TITLE, so a populated tag is a
    /// better label than the file name.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ReadTags(Stream stream)
    {
        try
        {
            if (!stream.CanSeek) return [];

            long start = stream.Position;
            Span<byte> head = stackalloc byte[4];
            if (stream.Read(head) != 4) return [];

            IReadOnlyList<KeyValuePair<string, string>> tags;
            if (head.SequenceEqual("OggS"u8))
                tags = ReadOggComments(stream);
            else if (head[..3].SequenceEqual("ID3"u8))
                tags = ReadId3Tags(stream);
            else if (head.SequenceEqual("fLaC"u8))
                tags = ReadFlacComments(stream);
            else
                tags = [];

            stream.Position = start;
            return tags;
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ReadOggComments(Stream stream)
    {
        // The comment packet starts on page 2 for Vorbis ("\x03vorbis") and is
        // the second packet of the first Opus page ("OpusTags").
        var buffer = new byte[(int)Math.Min(256 * 1024, stream.Length)];
        stream.Position = 0;
        int read = stream.Read(buffer, 0, buffer.Length);

        int index = IndexOf(buffer.AsSpan(0, read), "\x03vorbis"u8);
        int skip = 7;
        if (index < 0)
        {
            index = IndexOf(buffer.AsSpan(0, read), "OpusTags"u8);
            skip = 8;
        }

        if (index < 0) return [];
        return ParseVorbisComment(buffer.AsSpan(index + skip), read - index - skip);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ReadFlacComments(Stream stream)
    {
        var buffer = new byte[(int)Math.Min(256 * 1024, stream.Length)];
        stream.Position = 0;
        int read = stream.Read(buffer, 0, buffer.Length);

        int index = IndexOf(buffer.AsSpan(0, read), "TITLE="u8);
        // FLAC frames each comment as uint32 length + "KEY=value", so the
        // length prefix sits right before the match and gives the whole entry.
        if (index < 4) return [];

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index - 4));
        if (length < 6 || index + length > read) return [];

        var tags = new List<KeyValuePair<string, string>>();
        int position = index;
        int end = index + (int)length;
        while (position + 4 <= read)
        {
            uint entryLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position - 4));
            if (position + entryLength > read) break;

            string entry = Encoding.UTF8.GetString(buffer, position, (int)entryLength);
            int equals = entry.IndexOf('=');
            if (equals > 0) tags.Add(new(entry[..equals].ToUpperInvariant(), entry[(equals + 1)..]));

            position += (int)entryLength + 4;
            if (position >= end || tags.Count == 32) break;
        }

        return tags;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ParseVorbisComment(ReadOnlySpan<byte> data, int available)
    {
        if (data.Length > available) data = data[..Math.Max(available, 0)];
        if (data.Length < 8) return [];

        try
        {
            uint vendorLength = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (vendorLength > data.Length - 4) return [];

            int position = 4 + (int)vendorLength;
            if (position + 4 > data.Length) return [];

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
            position += 4;
            if (count > 256) count = 256;

            var tags = new List<KeyValuePair<string, string>>();
            for (uint i = 0; i < count && position + 4 <= data.Length; i++)
            {
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
                position += 4;
                if (length > data.Length - position) break;

                string entry = Encoding.UTF8.GetString(data.Slice(position, (int)length));
                position += (int)length;

                int equals = entry.IndexOf('=');
                if (equals <= 0) continue;
                tags.Add(new(entry[..equals].ToUpperInvariant(), entry[(equals + 1)..]));
            }

            return tags;
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ReadId3Tags(Stream stream)
    {
        stream.Position = 0;
        var header = new byte[10];
        if (stream.Read(header, 0, 10) != 10) return [];

        int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14)
                   | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
        size = Math.Min(size, 4 * 1024 * 1024);
        if (size <= 0) return [];

        var body = new byte[size];
        stream.ReadExactly(body);

        var tags = new List<KeyValuePair<string, string>>();
        int position = 0;
        while (position + 10 <= body.Length)
        {
            string id = Encoding.ASCII.GetString(body, position, 4);
            if (id[0] == '\0') break;

            int frameSize = (body[position + 4] << 24) | (body[position + 5] << 16)
                            | (body[position + 6] << 8) | body[position + 7];
            if (frameSize <= 0 || frameSize > body.Length - position - 10) break;

            var data = body.AsSpan(position + 10, frameSize);
            position += 10 + frameSize;

            string? text = id switch
            {
                "TIT2" => DecodeId3Text(data),
                "TPE1" => DecodeId3Text(data),
                "TALB" => DecodeId3Text(data),
                _ => null,
            };

            if (text is not null)
                tags.Add(new(id, text));
        }

        return tags;
    }

    private static string? DecodeId3Text(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2) return null;

        // UTF-16 with BOM (1), UTF-16BE (2), or ISO-8859-1 / UTF-8 (0/3).
        if (data[0] is 1 or 2)
        {
            bool bigEndian = data[0] == 2
                             || (data[0] == 1 && data.Length >= 3 && data[1] == 0xFE && data[2] == 0xFF);
            var encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
            int skip = data[0] == 1 ? 3 : 1;
            return skip < data.Length ? encoding.GetString(data[skip..]).TrimEnd('\0') : null;
        }

        return Encoding.UTF8.GetString(data[1..]).TrimEnd('\0');
    }

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle)) return i;
        }

        return -1;
    }

    /// <summary>
    /// Validates that a stream starts with a recognisable audio container. Used
    /// to drop encrypted or misidentified archive entries before they reach the
    /// player.
    /// </summary>
    public static bool LooksLikeAudio(Stream stream) =>
        LooksLikeAudio(stream, fileNameHint: null, sourcePathHint: null);

    public static bool LooksLikeAudio(Stream stream, string? fileNameHint, string? sourcePathHint = null)
    {
        try
        {
            if (!stream.CanSeek) return true;

            string ext = string.IsNullOrWhiteSpace(fileNameHint)
                ? string.Empty
                : Path.GetExtension(fileNameHint).ToLowerInvariant();

            if (ext == ".nwa")
                return NwaDecoder.LooksLikeNwa(stream);

            if (RpgMakerDecoder.IsEncryptedExtension(ext))
            {
                using var decrypted = RpgMakerDecoder.TryOpenDecryptedStream(
                    stream, fileNameHint!, sourcePathHint, leaveOpen: true);
                return decrypted is not null && LooksLikeAudio(decrypted, fileNameHint: null);
            }

            long start = stream.Position;
            Span<byte> head = stackalloc byte[12];
            int read = stream.Read(head);
            stream.Position = start;
            if (read < 4) return false;

            if (head[..4].SequenceEqual("OggS"u8)
                || head[..4].SequenceEqual("RIFF"u8)
                || head[..4].SequenceEqual("fLaC"u8)
                || head[..3].SequenceEqual("ID3"u8)
                || (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0))
                return true;

            if (read >= 12
                && head[..4].SequenceEqual("FORM"u8)
                && (head[8..12].SequenceEqual("AIFF"u8) || head[8..12].SequenceEqual("AIFC"u8)))
                return true;

            if (read >= 8 && head[4..8].SequenceEqual("ftyp"u8))
                return true;

            // ASF / WMA header GUID prefix (30 26 B2 75 8E 66 CF 11)
            ReadOnlySpan<byte> asfMagic = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11];
            return read >= 8 && head[..8].SequenceEqual(asfMagic);
        }
        catch
        {
            return false;
        }
    }
}
