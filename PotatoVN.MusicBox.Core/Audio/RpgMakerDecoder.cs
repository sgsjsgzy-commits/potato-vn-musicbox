using System.Text.Json;

namespace MusicBox.Core.Audio;

/// <summary>
/// Decrypts RPGMaker MV / MZ encrypted audio assets (<c>.rpgmvo</c>, <c>.ogg_</c>, <c>.m4a_</c>)
/// on the fly by stripping the 16-byte <c>RPGMV</c> header and XORing the first 16 payload
/// bytes using <c>System.json</c> (or restoring <c>OggS\x00\x02</c> for key-less Ogg streams).
/// </summary>
public static class RpgMakerDecoder
{
    public static bool IsEncryptedExtension(string fileNameOrExt)
    {
        string ext = fileNameOrExt.StartsWith('.')
            ? fileNameOrExt
            : Path.GetExtension(fileNameOrExt);

        return ext.Equals(".rpgmvo", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".ogg_", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".m4a_", StringComparison.OrdinalIgnoreCase);
    }

    public static byte[]? TryFindKeyFromAudioPath(string? audioOrArchivePath)
    {
        if (string.IsNullOrWhiteSpace(audioOrArchivePath)) return null;

        try
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(audioOrArchivePath) ?? audioOrArchivePath);
            for (int depth = 0; depth < 5 && dir is not null; depth++)
            {
                if (TryReadKeyFromGameRoot(dir.FullName) is { } key)
                    return key;

                dir = dir.Parent;
            }
        }
        catch
        {
            // Ignore IO / permission issues while searching System.json.
        }

        return null;
    }

    public static byte[]? TryReadKeyFromGameRoot(string gameRoot)
    {
        foreach (string rel in new[] { Path.Combine("www", "data", "System.json"), Path.Combine("data", "System.json") })
        {
            string systemJson = Path.Combine(gameRoot, rel);
            if (!File.Exists(systemJson)) continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(systemJson));
                if (doc.RootElement.TryGetProperty("encryptionKey", out var prop))
                {
                    string? hex = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(hex) && hex.Length == 32)
                        return Convert.FromHexString(hex);
                }
            }
            catch
            {
                // Keep trying alternate paths.
            }
        }

        return null;
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> into a seekable stream exposing the decrypted audio
    /// payload. Disposes <paramref name="inner"/> unless <paramref name="leaveOpen"/> is true.
    /// </summary>
    public static Stream? TryOpenDecryptedStream(
        Stream inner,
        string fileNameHint,
        string? sourcePathHint = null,
        bool leaveOpen = false)
    {
        if (!inner.CanSeek || inner.Length <= 20) return null;

        long origin = inner.Position;
        byte[] rpgHeader = new byte[16];
        inner.Position = 0;
        if (inner.Read(rpgHeader, 0, 16) != 16)
        {
            inner.Position = origin;
            return null;
        }

        byte[] head16 = new byte[(int)Math.Min(16, inner.Length - 16)];
        int headRead = inner.Read(head16, 0, head16.Length);
        inner.Position = origin;
        if (headRead < 4) return null;

        byte[]? key = TryFindKeyFromAudioPath(sourcePathHint);
        bool isOgg = fileNameHint.Contains("ogg", StringComparison.OrdinalIgnoreCase)
                     || fileNameHint.EndsWith(".rpgmvo", StringComparison.OrdinalIgnoreCase);

        if (key is { Length: 16 })
        {
            for (int i = 0; i < headRead; i++)
                head16[i] ^= key[i];
        }
        else if (isOgg)
        {
            ReadOnlySpan<byte> oggMagic = "OggS\0\x02"u8;
            if (!head16.AsSpan(0, 4).SequenceEqual("OggS"u8))
            {
                int copy = Math.Min(oggMagic.Length, headRead);
                oggMagic[..copy].CopyTo(head16);
            }
        }
        else
        {
            return null;
        }

        return new DecryptedPrefixStream(inner, head16, headRead, leaveOpen);
    }

    private sealed class DecryptedPrefixStream(Stream inner, byte[] head16, int headLen, bool leaveOpen) : Stream
    {
        private const int WrapperHeaderSize = 16;
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Math.Max(0, inner.Length - WrapperHeaderSize);

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, Length);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int total = 0;
            if (_position < headLen && !buffer.IsEmpty)
            {
                int copy = Math.Min(headLen - (int)_position, buffer.Length);
                head16.AsSpan((int)_position, copy).CopyTo(buffer);
                _position += copy;
                total += copy;
                buffer = buffer[copy..];
            }

            if (!buffer.IsEmpty && _position < Length)
            {
                inner.Position = WrapperHeaderSize + _position;
                int read = inner.Read(buffer);
                _position += read;
                total += read;
            }

            return total;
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
            if (disposing && !leaveOpen) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
