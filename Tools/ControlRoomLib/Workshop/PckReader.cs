using System.Text;

namespace ControlRoomLib.Workshop;

/// <summary>
///     Minimal reader for Godot 4 PCK files (pack format versions 2 and 3). It only reads the file table and copies
///     bytes out: it never decompresses, decompiles or loads anything. Every path is sanitized so an entry can't write
///     outside the output folder, and every size is checked against the real file length.
/// </summary>
public static class PckReader
{
    private const uint Magic = 0x43504447; // "GDPC"
    private const uint MaxFileCount = 200_000;
    private const uint MaxPathLength = 4096;

    private const uint PackDirEncrypted = 1 << 0;
    private const uint PackRelativeFileBase = 1 << 1;

    private const uint PackFileEncrypted = 1 << 0;
    private const uint PackFileRemoval = 1 << 1;

    /// <summary>
    ///     Reads the PCK's file table and copies each entry into the output folder. Encrypted and removal entries are
    ///     listed but not written. On any failure the output folder is deleted and a <see cref="PckReadException" /> is
    ///     thrown.
    /// </summary>
    /// <param name="pckPath">The PCK to read.</param>
    /// <param name="outputDirectory">Folder to extract into. Must not exist yet.</param>
    public static List<PckEntry> Extract(string pckPath, string outputDirectory)
    {
        var outputRoot = Path.GetFullPath(outputDirectory);
        if (Directory.Exists(outputRoot) || File.Exists(outputRoot))
        {
            throw new PckReadException($"Output path already exists: {outputRoot}");
        }

        try
        {
            using var stream = File.OpenRead(pckPath);
            var entries = ReadDirectory(stream);

            Directory.CreateDirectory(outputRoot);
            var buffer = new byte[81920];
            foreach (var entry in entries)
            {
                if (entry.Encrypted || entry.Removal)
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Join(outputRoot, entry.Path));
                if (!destination.StartsWith(outputRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new PckReadException($"Entry escapes the output folder: {entry.Path}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                stream.Seek((long)entry.Offset, SeekOrigin.Begin);
                using var output = File.Create(destination);
                var remaining = (long)entry.Size;
                while (remaining > 0)
                {
                    var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0)
                    {
                        throw new PckReadException($"Unexpected end of file while copying {entry.Path}");
                    }

                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
            }

            return entries;
        }
        catch (Exception exception)
        {
            if (Directory.Exists(outputRoot))
            {
                Directory.Delete(outputRoot, true);
            }

            if (exception is PckReadException)
            {
                throw;
            }

            throw new PckReadException(exception.Message, exception);
        }
    }

    /// <summary>
    ///     Parses the header and file table without extracting anything.
    /// </summary>
    /// <param name="stream">Seekable stream positioned anywhere; the PCK must start at offset 0.</param>
    public static List<PckEntry> ReadDirectory(Stream stream)
    {
        var length = stream.Length;
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);

        Require(length >= 4 * 6, "File is too small to be a PCK");
        Require(reader.ReadUInt32() == Magic, "Missing GDPC header");

        var formatVersion = reader.ReadUInt32();
        var godotMajor = reader.ReadUInt32();
        reader.ReadUInt32(); // minor
        reader.ReadUInt32(); // patch

        Require(formatVersion is 2 or 3, $"Unsupported PCK format version {formatVersion} (expected 2 or 3)");
        Require(godotMajor == 4, $"PCK was made by Godot {godotMajor}, expected 4");

        var packFlags = reader.ReadUInt32();
        Require((packFlags & PackDirEncrypted) == 0, "File table is encrypted, contents can't be inspected");
        var unknownFlags = packFlags & ~(PackDirEncrypted | PackRelativeFileBase);
        Require(unknownFlags == 0, $"Unrecognized PCK flags 0x{unknownFlags:X} (e.g. a sparse bundle), contents can't be inspected");

        // For a standalone .pck the pack starts at 0, so a relative file base needs no adjustment
        var fileBase = reader.ReadUInt64();

        if (formatVersion == 3)
        {
            var directoryOffset = reader.ReadUInt64();
            Require(directoryOffset < (ulong)length, "File table offset is past the end of the file");
            stream.Seek((long)directoryOffset, SeekOrigin.Begin);
        }
        else
        {
            for (var i = 0; i < 16; i++)
            {
                reader.ReadUInt32(); // reserved
            }
        }

        var fileCount = reader.ReadUInt32();
        Require(fileCount <= MaxFileCount, $"Claims {fileCount} files, more than the limit of {MaxFileCount}");

        var entries = new List<PckEntry>((int)fileCount);
        ulong totalSize = 0;
        for (var i = 0; i < fileCount; i++)
        {
            var pathLength = reader.ReadUInt32();
            Require(pathLength > 0 && pathLength <= MaxPathLength, $"Entry {i} has an invalid path length {pathLength}");
            Require(stream.Position + pathLength <= length, "File table runs past the end of the file");
            var rawPath = Encoding.UTF8.GetString(reader.ReadBytes((int)pathLength)).TrimEnd('\0');

            var offset = reader.ReadUInt64();
            var size = reader.ReadUInt64();
            reader.ReadBytes(16); // md5
            var fileFlags = reader.ReadUInt32();

            var path = SanitizePath(rawPath);
            var encrypted = (fileFlags & PackFileEncrypted) != 0;
            var removal = (fileFlags & PackFileRemoval) != 0;

            ulong absoluteOffset = 0;
            if (!removal)
            {
                absoluteOffset = checked(fileBase + offset);
                Require(absoluteOffset <= (ulong)length && size <= (ulong)length - absoluteOffset,
                    $"Entry {path} points past the end of the file");
                totalSize = checked(totalSize + size);
                Require(totalSize <= (ulong)length,
                    "Entries add up to more data than the file holds (overlapping entries)");
            }

            entries.Add(new PckEntry(path, absoluteOffset, size, encrypted, removal));
        }

        return entries;
    }

    /// <summary>
    ///     Turns a `res://a/b.png` path into a safe relative path (`a/b.png`), or throws if it could escape the output
    ///     folder.
    /// </summary>
    /// <param name="rawPath">Path as stored in the PCK.</param>
    public static string SanitizePath(string rawPath)
    {
        var path = rawPath.Replace('\\', '/');
        if (path.StartsWith("res://", StringComparison.Ordinal))
        {
            path = path.Substring("res://".Length);
        }

        Require(!path.Contains("://"), $"Path has an unexpected scheme: {rawPath}");
        Require(path.Length > 0, "Empty path");
        Require(!path.StartsWith('/'), $"Absolute path: {rawPath}");
        Require(!path.Contains(':'), $"Path contains ':': {rawPath}");
        Require(!path.Any(char.IsControl), $"Path contains control characters: {rawPath}");

        foreach (var segment in path.Split('/'))
        {
            Require(segment.Length > 0 && segment != "." && segment != "..",
                $"Path has an empty, '.' or '..' segment: {rawPath}");
        }

        return path;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new PckReadException(message);
        }
    }
}

/// <summary>
///     One file in a PCK's file table.
/// </summary>
/// <param name="Path">Sanitized path relative to the PCK root, with `/` separators.</param>
/// <param name="Offset">Absolute offset of the data in the PCK file.</param>
/// <param name="Size">Size of the data in bytes.</param>
/// <param name="Encrypted">The data is encrypted, so it isn't extracted.</param>
/// <param name="Removal">A removal entry: loading the PCK deletes this path instead of adding it.</param>
public readonly record struct PckEntry(string Path, ulong Offset, ulong Size, bool Encrypted, bool Removal);

public class PckReadException : Exception
{
    public PckReadException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
