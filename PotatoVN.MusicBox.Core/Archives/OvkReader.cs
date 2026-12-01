using System.Buffers.Binary;
using MusicBox.Core.Models;

namespace MusicBox.Core.Archives;

/// <summary>
/// SiglusEngine / RealLive <c>.ovk</c> concatenated Ogg Vorbis table reader.
/// </summary>
public sealed class OvkReader : IArchiveReader
{
    private readonly List<ArchiveEntry> _entries = [];

    public string FormatName => "OVK";
    public string ArchivePath { get; }
    public IReadOnlyList<ArchiveEntry> Entries => _entries;

    private OvkReader(string path) => ArchivePath = path;

    public static OvkReader? TryOpen(string path)
    {
        try
        {
            if (!Path.GetExtension(path).Equals(".ovk", StringComparison.OrdinalIgnoreCase))
                return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 20) return null;

            Span<byte> countBuf = stackalloc byte[4];
            fs.ReadExactly(countBuf);
            int count = BinaryPrimitives.ReadInt32LittleEndian(countBuf);
            if (count <= 0 || count > 200_000 || 4L + count * 16L > fs.Length)
                return null;

            byte[] table = new byte[count * 16];
            fs.ReadExactly(table);
            Span<byte> sig = stackalloc byte[4];

            string baseName = Path.GetFileNameWithoutExtension(path);
            var reader = new OvkReader(path);

            for (int i = 0; i < count; i++)
            {
                int pos = i * 16;
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(pos, 4));
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(pos + 4, 4));
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(pos + 8, 4));

                if (size == 0 || offset < 4L + count * 16L || (long)offset + size > fs.Length)
                    return null;

                if (i == 0)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.ReadExactly(sig);
                    if (!sig.SequenceEqual("OggS"u8))
                        return null;
                }

                reader._entries.Add(new ArchiveEntry
                {
                    ArchivePath = path,
                    EntryPath = $"{baseName}_{id:D4}.ogg",
                    Offset = offset,
                    StoredLength = size,
                    UnpackedLength = size,
                });
            }

            return reader._entries.Count > 0 ? reader : null;
        }
        catch
        {
            return null;
        }
    }

    public Stream OpenEntryStream(ArchiveEntry entry) =>
        new FileSliceStream(ArchivePath, entry.Offset, entry.StoredLength);

    public void Dispose() { }
}
