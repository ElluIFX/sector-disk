using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sector.Core;

public static class SnapshotStore
{
    public const int FormatVersion = 2;
    private static readonly byte[] Magic = "SECTOR\u001A\n"u8.ToArray();
    private const int HeaderBytes = 24;
    private const int HashBytes = 32;
    private const uint EndMarker = 0x5EC70F1A;
    private const int MaximumEntries = 10_000_000;
    private const int MaximumNameCharacters = 32768;
    private const int MaximumMetadataBytes = 262144;
    private const long MaximumDecodedBytes = 4L * 1024 * 1024 * 1024;
    private const long MaximumFileBytes = 8L * 1024 * 1024 * 1024;
    private const int BufferBytes = 262144;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 16 };
    private sealed record Metadata(bool IsVolumeRoot, bool IsFiltered, ScanStatistics Stats);

    public static Task ExportAsync(ScanSnapshot snapshot, string path, CancellationToken cancellationToken = default)
        => Task.Run(() => ExportCore(snapshot, path, cancellationToken));

    private static void ExportCore(ScanSnapshot snapshot, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateRoot(snapshot.RootPath);
        ValidateStatistics(snapshot.Stats);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new Metadata(snapshot.IsVolumeRoot, snapshot.IsFiltered, snapshot.Stats), Options);
        if (metadata.Length > MaximumMetadataBytes) throw new InvalidDataException("The snapshot metadata exceeds its supported size.");
        var entryCount = snapshot.Nodes.Count(node => !node.IsSynthetic);
        if (entryCount is < 1 or > MaximumEntries) throw new InvalidDataException("The snapshot entry count is unsupported.");
        var fullPath = Path.GetFullPath(path);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BufferBytes, FileOptions.SequentialScan))
            {
                using var header = new BinaryWriter(file, Encoding.UTF8, true);
                header.Write(Magic); header.Write(FormatVersion); header.Write(1); header.Write(0L);
                byte[] digest;
                using (var hash = SHA256.Create())
                {
                    using (var compressed = new BrotliStream(file, CompressionLevel.Fastest, true))
                    using (var hashing = new CryptoStream(compressed, hash, CryptoStreamMode.Write, true))
                    using (var limited = new LimitedStream(hashing, MaximumDecodedBytes, true))
                    using (var buffer = new BufferedStream(limited, BufferBytes))
                    using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
                    {
                        WriteText(writer, snapshot.RootPath);
                        writer.Write(metadata.Length); writer.Write(metadata); writer.Write(entryCount);
                        foreach (var node in snapshot.Nodes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (node.IsSynthetic) continue;
                            var own = snapshot.Storage.OwnSize(node);
                            var logical = own.Logical;
                            var allocated = own.Allocated;
                            ValidateEntry(node.Id, node.ParentId, node.Name, logical, allocated);
                            writer.Write(node.Id); writer.Write(node.ParentId); writer.Write(logical); writer.Write(allocated);
                            writer.Write(node.ModifiedUtc?.UtcTicks ?? -1);
                            writer.Write((byte)((node.IsDirectory ? 1 : 0) | (node.IsReparsePoint ? 2 : 0)
                                | (node.IsMetadata ? 4 : 0) | (node.IsIncomplete ? 8 : 0)));
                            WriteText(writer, node.Name);
                        }
                        writer.Write(EndMarker); writer.Flush(); buffer.Flush(); hashing.FlushFinalBlock();
                        digest = hash.Hash!;
                    }
                }
                var compressedLength = file.Position - HeaderBytes;
                file.Write(digest);
                if (file.Length > MaximumFileBytes) throw new InvalidDataException("The snapshot exceeds its supported file size.");
                file.Position = 16; header.Write(compressedLength); header.Flush(); file.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static Task<ScanSnapshot> ImportAsync(string path, CancellationToken cancellationToken = default)
        => Task.Run(() => ImportCore(path, cancellationToken));

    private static ScanSnapshot ImportCore(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan);
            if (file.Length < HeaderBytes + HashBytes || file.Length > MaximumFileBytes)
                throw new InvalidDataException("The snapshot file size is invalid.");
            using var header = new BinaryReader(file, Encoding.UTF8, true);
            if (!header.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || header.ReadInt32() != FormatVersion || header.ReadInt32() != 1)
                throw new InvalidDataException("The snapshot format or version is unsupported.");
            var compressedLength = header.ReadInt64();
            if (compressedLength <= 0 || compressedLength != file.Length - HeaderBytes - HashBytes)
                throw new InvalidDataException("The snapshot payload length is invalid.");
            file.Position = HeaderBytes + compressedLength;
            var expectedHash = header.ReadBytes(HashBytes);
            file.Position = HeaderBytes;
            using var section = new LimitedStream(file, compressedLength, true, true);
            using var compressed = new BrotliStream(section, CompressionMode.Decompress, true);
            using var hash = SHA256.Create();
            using var hashing = new CryptoStream(compressed, hash, CryptoStreamMode.Read, true);
            using var limited = new LimitedStream(hashing, MaximumDecodedBytes, true);
            using var buffer = new BufferedStream(limited, BufferBytes);
            using var reader = new BinaryReader(buffer, Encoding.UTF8, true);
            var rootPath = ReadText(reader);
            ValidateRoot(rootPath);
            var metadataLength = reader.ReadInt32();
            if (metadataLength is < 1 or > MaximumMetadataBytes) throw new InvalidDataException("The snapshot metadata length is invalid.");
            var metadataBytes = reader.ReadBytes(metadataLength);
            if (metadataBytes.Length != metadataLength) throw new EndOfStreamException();
            var metadata = JsonSerializer.Deserialize<Metadata>(metadataBytes, Options)
                ?? throw new InvalidDataException("The snapshot metadata is missing.");
            ValidateStatistics(metadata.Stats);
            var count = reader.ReadInt32();
            if (count is < 1 or > MaximumEntries) throw new InvalidDataException("The snapshot entry count is invalid.");
            var builder = new SnapshotBuilder(rootPath, metadata.IsVolumeRoot && !metadata.IsFiltered);
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = reader.ReadUInt64(); var parent = reader.ReadUInt64();
                var logical = reader.ReadInt64(); var allocated = reader.ReadInt64();
                var ticks = reader.ReadInt64(); var flags = reader.ReadByte(); var name = ReadText(reader);
                if (ticks < -1 || ticks > DateTimeOffset.MaxValue.UtcTicks || (flags & ~15) != 0)
                    throw new InvalidDataException("The snapshot entry flags or timestamp are invalid.");
                ValidateEntry(id, parent, name, logical, allocated);
                builder.Add(new(id, parent, name, logical, allocated, (flags & 1) != 0,
                    ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero), (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0));
            }
            if (builder.Count != count || reader.ReadUInt32() != EndMarker || reader.BaseStream.ReadByte() != -1
                || !CryptographicOperations.FixedTimeEquals(expectedHash, hash.Hash!))
                throw new InvalidDataException("The snapshot integrity check failed.");
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = builder.Build(metadata.Stats, cancellationToken);
            builder.ReleaseBuffers();
            return metadata.IsFiltered ? snapshot.AsFiltered(metadata.IsVolumeRoot) : snapshot;
        }
        catch (EndOfStreamException error) { throw new InvalidDataException("The snapshot is truncated.", error); }
        catch (JsonException error) { throw new InvalidDataException("The snapshot metadata is invalid.", error); }
    }

    private static void WriteText(BinaryWriter writer, string value)
    {
        if (value.Length > MaximumNameCharacters) throw new InvalidDataException("The snapshot text exceeds its supported length.");
        writer.Write(value.Length);
        if (BitConverter.IsLittleEndian) writer.Write(MemoryMarshal.AsBytes(value.AsSpan()));
        else foreach (var character in value) writer.Write((ushort)character);
    }

    private static string ReadText(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length is < 0 or > MaximumNameCharacters) throw new InvalidDataException("The snapshot text length is invalid.");
        return string.Create(length, reader, static (characters, source) =>
        {
            source.BaseStream.ReadExactly(MemoryMarshal.AsBytes(characters));
            if (!BitConverter.IsLittleEndian)
                foreach (ref var character in MemoryMarshal.Cast<char, ushort>(characters)) character = BinaryPrimitives.ReverseEndianness(character);
        });
    }

    private static void ValidateRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || root.Length > MaximumNameCharacters || root.Contains('\0') || !Path.IsPathFullyQualified(root))
            throw new InvalidDataException("The snapshot root path is invalid.");
    }

    private static void ValidateStatistics(ScanStatistics stats)
    {
        if (stats is null || stats.CapacityBytes < 0 || stats.FreeBytes < 0 || stats.FreeBytes > stats.CapacityBytes
            || stats.BytesRead < 0 || stats.Skipped < 0 || stats.ProcessedEntries < 0 || stats.TotalEntries < 0
            || stats.Files < 0 || stats.Directories < 0 || stats.Elapsed < TimeSpan.Zero
            || !Enum.IsDefined(stats.Mode) || !Enum.IsDefined(stats.Phase) || stats.Error?.Length > 32768)
            throw new InvalidDataException("The snapshot statistics are invalid.");
    }

    private static void ValidateEntry(ulong id, ulong parent, string name, long logical, long allocated)
    {
        if (id == 0 || id > ScanSnapshot.VirtualRootId || name.Length > MaximumNameCharacters || logical < 0 || allocated < 0
            || name.Contains('\0') || parent != 0 && (name is "." or ".." || name.Contains('\\') || name.Contains('/') || name.Contains(':')))
            throw new InvalidDataException("The snapshot entry is invalid.");
    }

    private sealed class LimitedStream(Stream inner, long maximum, bool leaveOpen, bool section = false) : Stream
    {
        private long _processed;
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _processed; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            var remaining = maximum - _processed;
            if (remaining == 0)
            {
                if (section || inner.ReadByte() < 0) return 0;
                throw new InvalidDataException("The decoded snapshot exceeds its supported size.");
            }
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
            _processed += read;
            return read;
        }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maximum - _processed) throw new InvalidDataException("The snapshot exceeds its supported decoded size.");
            inner.Write(buffer); _processed += buffer.Length;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing && !leaveOpen) inner.Dispose(); base.Dispose(disposing); }
    }
}
