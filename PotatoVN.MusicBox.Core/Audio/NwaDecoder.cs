using System.Buffers.Binary;
using System.Text;

namespace MusicBox.Core.Audio;

/// <summary>
/// VisualArt's / RealLive / SiglusEngine <c>.nwa</c> PCM and DPCM decoder.
/// Validates container headers, computes track duration, and decodes to a
/// standard seekable RIFF WAVE stream.
/// </summary>
public static class NwaDecoder
{
    public static bool LooksLikeNwa(Stream stream)
    {
        try
        {
            if (!stream.CanSeek || stream.Length < 44) return false;

            long origin = stream.Position;
            Span<byte> hdr = stackalloc byte[44];
            stream.Position = 0;
            int read = stream.Read(hdr);
            stream.Position = origin;
            if (read < 44) return false;

            short channels = BinaryPrimitives.ReadInt16LittleEndian(hdr[0..2]);
            short bps = BinaryPrimitives.ReadInt16LittleEndian(hdr[2..4]);
            int freq = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
            int compLevel = BinaryPrimitives.ReadInt32LittleEndian(hdr[8..12]);
            int blocks = BinaryPrimitives.ReadInt32LittleEndian(hdr[16..20]);

            if ((channels != 1 && channels != 2) || (bps != 8 && bps != 16) || freq < 8000 || freq > 192000)
                return false;

            if (compLevel < -1 || compLevel > 5)
                return false;

            if (compLevel >= 0 && (blocks <= 0 || 0x2CL + blocks * 4L > stream.Length))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static double GetDuration(Stream stream)
    {
        try
        {
            if (!LooksLikeNwa(stream)) return 0;

            long origin = stream.Position;
            Span<byte> hdr = stackalloc byte[44];
            stream.Position = 0;
            stream.ReadExactly(hdr);
            stream.Position = origin;

            short channels = BinaryPrimitives.ReadInt16LittleEndian(hdr[0..2]);
            short bps = BinaryPrimitives.ReadInt16LittleEndian(hdr[2..4]);
            int freq = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
            int dataSize = BinaryPrimitives.ReadInt32LittleEndian(hdr[0x14..0x18]);
            int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(hdr[0x1C..0x20]);

            if (sampleCount > 0 && freq > 0 && channels > 0)
                return sampleCount / (double)(freq * channels);

            if (dataSize > 0 && freq > 0 && channels > 0 && bps > 0)
                return dataSize / (double)(freq * channels * (bps / 8));

            return 0;
        }
        catch
        {
            return 0;
        }
    }

    public static MemoryStream DecodeToWavStream(Stream input)
    {
        using var ms = new MemoryStream();
        if (input.CanSeek) input.Position = 0;
        input.CopyTo(ms);
        byte[] wav = DecodeToWav(ms.ToArray());
        return new MemoryStream(wav, writable: false);
    }

    public static byte[] DecodeToWav(byte[] nwaData)
    {
        if (nwaData.Length < 44) throw new InvalidDataException("NWA file too small.");
        int channels = BinaryPrimitives.ReadInt16LittleEndian(nwaData.AsSpan(0x00, 2));
        int bps = BinaryPrimitives.ReadInt16LittleEndian(nwaData.AsSpan(0x02, 2));
        int freq = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x04, 4));
        int compLevel = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x08, 4));
        int blocks = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x10, 4));
        int dataSize = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x14, 4));
        int compDataSize = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x18, 4));
        int sampleCount = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x1C, 4));
        int blockSize = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x20, 4));
        int restSize = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x24, 4));

        if (channels != 1 && channels != 2) throw new InvalidDataException("Invalid NWA channels.");
        if (bps != 8 && bps != 16) throw new InvalidDataException("Invalid NWA bps.");

        if (compLevel == -1 || blocks == 0 || compDataSize == 0 || blockSize == 0 || restSize == 0)
        {
            int rawStart = 44;
            int rawLen = Math.Min(dataSize > 0 ? dataSize : nwaData.Length - rawStart, nwaData.Length - rawStart);
            byte[] rawPcm = new byte[rawLen];
            Buffer.BlockCopy(nwaData, rawStart, rawPcm, 0, rawLen);
            return WrapWav(rawPcm, freq, channels, bps);
        }

        if (compLevel < 0 || compLevel > 5 || blocks <= 0 || 0x2C + blocks * 4 > nwaData.Length)
            throw new InvalidDataException("Unsupported or corrupt NWA header.");

        int[] offsets = new int[blocks];
        for (int i = 0; i < blocks; i++)
            offsets[i] = BinaryPrimitives.ReadInt32LittleEndian(nwaData.AsSpan(0x2C + i * 4, 4));

        bool useRunLength = !(channels == 2 && bps == 16 && compLevel == 2)
                            && (compLevel == 5 && channels != 2);

        using var pcmStream = new MemoryStream(Math.Max(sampleCount, 1) * 2);
        Span<byte> outSample = stackalloc byte[2];

        for (int b = 0; b < blocks; b++)
        {
            int curBlockSamples = (b != blocks - 1) ? blockSize : restSize;
            int startOff = offsets[b];
            int endOff = (b != blocks - 1) ? offsets[b + 1] : nwaData.Length;
            if (startOff < 0 || startOff >= nwaData.Length || endOff <= startOff) break;

            int pos = startOff;
            short[] d = new short[2];
            for (int c = 0; c < channels; c++)
            {
                if (pos >= nwaData.Length) break;
                if (bps == 8)
                {
                    d[c] = (sbyte)nwaData[pos++];
                }
                else
                {
                    if (pos + 2 > nwaData.Length) break;
                    d[c] = BinaryPrimitives.ReadInt16LittleEndian(nwaData.AsSpan(pos, 2));
                    pos += 2;
                }
            }

            int shift = 0;
            int flip = 0;
            int runLength = 0;

            int GetBits(int bits)
            {
                if (shift > 8)
                {
                    pos++;
                    shift -= 8;
                }
                int lo = pos < nwaData.Length ? nwaData[pos] : 0;
                int hi = (pos + 1) < nwaData.Length ? nwaData[pos + 1] : 0;
                int word = lo | (hi << 8);
                int ret = (word >> shift) & ((1 << bits) - 1);
                shift += bits;
                return ret;
            }

            for (int i = 0; i < curBlockSamples; i++)
            {
                if (runLength == 0)
                {
                    int type = GetBits(3);
                    if (type == 7)
                    {
                        if (GetBits(1) == 1)
                        {
                            d[flip] = 0;
                        }
                        else
                        {
                            int bits = compLevel >= 3 ? 8 : 8 - compLevel;
                            int sh = compLevel >= 3 ? 9 : 2 + 7 + compLevel;
                            int mask1 = 1 << (bits - 1);
                            int mask2 = mask1 - 1;
                            int val = GetBits(bits);
                            d[flip] = (val & mask1) != 0
                                ? unchecked((short)(d[flip] - ((val & mask2) << sh)))
                                : unchecked((short)(d[flip] + ((val & mask2) << sh)));
                        }
                    }
                    else if (type != 0)
                    {
                        int bits = compLevel >= 3 ? compLevel + 3 : 5 - compLevel;
                        int sh = compLevel >= 3 ? 1 + type : 2 + type + compLevel;
                        int mask1 = 1 << (bits - 1);
                        int mask2 = mask1 - 1;
                        int val = GetBits(bits);
                        d[flip] = (val & mask1) != 0
                            ? unchecked((short)(d[flip] - ((val & mask2) << sh)))
                            : unchecked((short)(d[flip] + ((val & mask2) << sh)));
                    }
                    else if (useRunLength)
                    {
                        runLength = GetBits(1);
                        if (runLength == 1)
                        {
                            runLength = GetBits(2);
                            if (runLength == 3)
                                runLength = GetBits(8);
                        }
                    }
                }
                else
                {
                    runLength--;
                }

                short sampleVal = bps == 8 ? unchecked((short)(d[flip] * 256)) : d[flip];
                BinaryPrimitives.WriteInt16LittleEndian(outSample, sampleVal);
                pcmStream.Write(outSample);
                if (channels == 2) flip ^= 1;
            }
        }

        return WrapWav(pcmStream.ToArray(), freq, channels, 16);
    }

    private static byte[] WrapWav(byte[] pcmData, int sampleRate, int channels, int bps)
    {
        using var ms = new MemoryStream(44 + pcmData.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        int byteRate = sampleRate * channels * (bps / 8);
        short blockAlign = (short)(channels * (bps / 8));

        bw.Write("RIFF"u8);
        bw.Write(36 + pcmData.Length);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write((short)bps);
        bw.Write("data"u8);
        bw.Write(pcmData.Length);
        bw.Write(pcmData);
        return ms.ToArray();
    }
}
