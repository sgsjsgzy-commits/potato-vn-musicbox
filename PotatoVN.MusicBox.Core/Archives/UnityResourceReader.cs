using System.Buffers.Binary;
using System.Text;
using MusicBox.Core.Models;

namespace MusicBox.Core.Archives;

/// <summary>
/// Carves uncompressed <c>RIFF....WAVE</c> and <c>FSB5</c> PCM8/PCM16 audio streams
/// out of Unity <c>.resource</c> / <c>.resS</c> assets without unpacking to disk.
/// </summary>
public sealed class UnityResourceReader : IArchiveReader
{
    private const long MaxResourceBytes = 512L * 1024 * 1024;
    private static readonly int[] FsbFrequencies = [8000, 11000, 11025, 16000, 22050, 24000, 32000, 44100, 48000];

    private sealed record FsbPcmSpec(long DataOffset, int DataLength, int SampleRate, int Channels, int BitsPerSample);

    private readonly List<ArchiveEntry> _entries = [];

    public string FormatName => "UNITY";
    public string ArchivePath { get; }
    public IReadOnlyList<ArchiveEntry> Entries => _entries;

    private UnityResourceReader(string path) => ArchivePath = path;

    public static UnityResourceReader? TryOpen(string path)
    {
        try
        {
            string ext = Path.GetExtension(path);
            if (!ext.Equals(".resource", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".resS", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 44 || info.Length > MaxResourceBytes)
                return null;

            byte[] data = File.ReadAllBytes(path);
            string baseName = Path.GetFileNameWithoutExtension(path);
            var reader = new UnityResourceReader(path);

            ScanRiffWave(path, baseName, data, reader._entries);
            ScanFsb5Pcm(path, baseName, data, reader._entries);

            return reader._entries.Count > 0 ? reader : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ScanRiffWave(string path, string baseName, byte[] data, List<ArchiveEntry> entries)
    {
        int idx = 0;
        int wavIndex = 0;
        while (idx + 12 < data.Length)
        {
            int found = Array.IndexOf(data, (byte)'R', idx);
            if (found < 0 || found + 12 >= data.Length) break;

            if (data[found + 1] == 'I' && data[found + 2] == 'F' && data[found + 3] == 'F'
                && data[found + 8] == 'W' && data[found + 9] == 'A' && data[found + 10] == 'V' && data[found + 11] == 'E')
            {
                uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 4, 4));
                long total = 8L + riffSize;
                if (total > 44 && found + total <= data.Length)
                {
                    entries.Add(new ArchiveEntry
                    {
                        ArchivePath = path,
                        EntryPath = $"{baseName}_wav_{++wavIndex:D3}.wav",
                        Offset = found,
                        StoredLength = total,
                        UnpackedLength = total,
                    });
                    idx = (int)(found + total);
                    continue;
                }
            }

            idx = found + 1;
        }
    }

    private static void ScanFsb5Pcm(string path, string baseName, byte[] data, List<ArchiveEntry> entries)
    {
        int idx = 0;
        int fsbIndex = 0;
        while (idx + 28 < data.Length)
        {
            int found = Array.IndexOf(data, (byte)'F', idx);
            if (found < 0 || found + 28 >= data.Length) break;

            if (data[found + 1] == 'S' && data[found + 2] == 'B' && data[found + 3] == '5')
            {
                uint ver = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 4, 4));
                uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 8, 4));
                uint shdrSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 12, 4));
                uint nameSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 16, 4));
                uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 20, 4));
                uint mode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(found + 24, 4));
                long hdrLen = ver == 1 ? 60 : 64;
                long total = hdrLen + shdrSize + nameSize + dataSize;

                // Mode 1 = PCM8, Mode 2 = PCM16. Single-subsound streams carry the sample metadata directly.
                if ((mode == 1 || mode == 2) && numSamples == 1 && total <= data.Length - found && shdrSize >= 8)
                {
                    int sampleMetaOff = (int)(found + hdrLen);
                    ulong sampleInfo = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(sampleMetaOff, 8));
                    int channels = ((sampleInfo >> 5) & 1) == 1 ? 2 : 1;
                    int freqIdx = (int)((sampleInfo >> 1) & 0xF);
                    int sampleRate = freqIdx < FsbFrequencies.Length ? FsbFrequencies[freqIdx] : 44100;
                    int bps = mode == 1 ? 8 : 16;

                    long dataOff = found + hdrLen + shdrSize + nameSize;
                    int pcmLen = (int)Math.Min(dataSize, data.Length - dataOff);
                    if (pcmLen > 0)
                    {
                        var spec = new FsbPcmSpec(dataOff, pcmLen, sampleRate, channels, bps);
                        entries.Add(new ArchiveEntry
                        {
                            ArchivePath = path,
                            EntryPath = $"{baseName}_fsb_{++fsbIndex:D3}.wav",
                            Offset = found,
                            StoredLength = total,
                            UnpackedLength = 44L + pcmLen,
                            Tag = spec,
                        });
                    }
                }

                idx = found + 4;
                continue;
            }

            idx = found + 1;
        }
    }

    public Stream OpenEntryStream(ArchiveEntry entry)
    {
        if (entry.Tag is FsbPcmSpec spec)
        {
            byte[] wavHeader = BuildWavHeader(spec.DataLength, spec.SampleRate, spec.Channels, spec.BitsPerSample);
            var pcmSlice = new FileSliceStream(ArchivePath, spec.DataOffset, spec.DataLength);
            return new PrefixStream(wavHeader, pcmSlice);
        }

        return new FileSliceStream(ArchivePath, entry.Offset, entry.StoredLength);
    }

    private static byte[] BuildWavHeader(int pcmLength, int sampleRate, int channels, int bitsPerSample)
    {
        byte[] header = new byte[44];
        using var ms = new MemoryStream(header, writable: true);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));

        bw.Write("RIFF"u8);
        bw.Write(36 + pcmLength);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write((short)bitsPerSample);
        bw.Write("data"u8);
        bw.Write(pcmLength);

        return header;
    }

    public void Dispose() { }

    /// <summary>Seekable stream that prepends a fixed header before an inner file slice.</summary>
    private sealed class PrefixStream(byte[] header, Stream body) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => body.CanSeek;
        public override bool CanWrite => false;
        public override long Length => header.Length + body.Length;

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, Length);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int totalRead = 0;
            if (_position < header.Length && !buffer.IsEmpty)
            {
                int avail = header.Length - (int)_position;
                int copy = Math.Min(avail, buffer.Length);
                header.AsSpan((int)_position, copy).CopyTo(buffer);
                _position += copy;
                totalRead += copy;
                buffer = buffer[copy..];
            }

            if (!buffer.IsEmpty && _position < Length)
            {
                body.Position = _position - header.Length;
                int read = body.Read(buffer);
                _position += read;
                totalRead += read;
            }

            return totalRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => _position,
            };
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) body.Dispose();
            base.Dispose(disposing);
        }
    }
}
