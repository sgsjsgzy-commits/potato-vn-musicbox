using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MusicBox.Core.Models;

namespace MusicBox.Core.Archives;

/// <summary>
/// Artemis Engine <c>.pfs</c> (<c>pf8</c> / <c>pf6</c> / <c>pf2</c>) archive reader.
/// <c>pf8</c> payloads are XOR-masked with the SHA-1 digest of the raw index block.
/// </summary>
public sealed class PfsReader : IArchiveReader
{
    private readonly List<ArchiveEntry> _entries = [];
    private readonly byte[]? _sha1Key;

    public string FormatName { get; }
    public string ArchivePath { get; }
    public IReadOnlyList<ArchiveEntry> Entries => _entries;
    public bool CanDecryptPayload => true;

    private PfsReader(string path, string formatName, byte[]? sha1Key)
    {
        ArchivePath = path;
        FormatName = formatName;
        _sha1Key = sha1Key;
    }

    public static PfsReader? TryOpen(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 12) return null;

            Span<byte> header = stackalloc byte[7];
            if (fs.Read(header) != 7) return null;

            string magic = Encoding.ASCII.GetString(header[..3]);
            if (magic is not ("pf8" or "pf6" or "pf2")) return null;

            int indexSize = BinaryPrimitives.ReadInt32LittleEndian(header[3..7]);
            if (indexSize <= 4 || indexSize > 64 * 1024 * 1024 || 7L + indexSize > fs.Length)
                return null;

            byte[] indexData = new byte[indexSize];
            fs.ReadExactly(indexData);

            byte[]? sha1Key = magic == "pf8" ? SHA1.HashData(indexData) : null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(indexData.AsSpan(0, 4));
            if (count <= 0 || count > 200_000) return null;

            var reader = new PfsReader(path, magic.ToUpperInvariant(), sha1Key);
            int pos = 4;
            for (int i = 0; i < count && pos + 4 <= indexData.Length; i++)
            {
                int nameLen = BinaryPrimitives.ReadInt32LittleEndian(indexData.AsSpan(pos, 4));
                pos += 4;
                if (nameLen <= 0 || nameLen > 4096 || pos + nameLen + 12 > indexData.Length) break;

                string name = Encoding.UTF8.GetString(indexData, pos, nameLen).Replace('\\', '/');
                pos += nameLen;
                pos += 4; // reserved
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(indexData.AsSpan(pos, 4));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(indexData.AsSpan(pos + 4, 4));
                pos += 8;

                if ((long)offset + size <= fs.Length)
                {
                    reader._entries.Add(new ArchiveEntry
                    {
                        ArchivePath = path,
                        EntryPath = name,
                        Offset = offset,
                        StoredLength = size,
                        UnpackedLength = size,
                        IsEncrypted = sha1Key is not null,
                    });
                }
            }

            return reader._entries.Count > 0 ? reader : null;
        }
        catch
        {
            return null;
        }
    }

    public Stream OpenEntryStream(ArchiveEntry entry)
    {
        var slice = new FileSliceStream(ArchivePath, entry.Offset, entry.StoredLength);
        return _sha1Key is { Length: > 0 }
            ? new RepeatingXorStream(slice, _sha1Key)
            : slice;
    }

    public void Dispose() { }

    private sealed class RepeatingXorStream(Stream inner, byte[] key) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long startPos = inner.Position;
            int read = inner.Read(buffer);
            for (int i = 0; i < read; i++)
            {
                buffer[i] ^= key[(int)((startPos + i) % key.Length)];
            }
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
