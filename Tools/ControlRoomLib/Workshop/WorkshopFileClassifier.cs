using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ControlRoomLib.Workshop;

/// <summary>
///     Ordered by severity, so the worst verdict of an item is the max of its files' verdicts.
/// </summary>
public enum FileVerdict
{
    Allowed = 0,
    ReviewLow = 1,
    ReviewHigh = 2,
    Bad = 3
}

/// <param name="RelativePath">Path relative to the item's content folder, with `/` separators.</param>
/// <param name="Verdict">How suspicious the file is.</param>
/// <param name="Reason">Why it got that verdict.</param>
public readonly record struct FileFinding(string RelativePath, FileVerdict Verdict, string Reason);

/// <summary>
///     Decides how suspicious a single file is. Only ever reads bytes; never opens, loads or runs anything.
/// </summary>
public static class WorkshopFileClassifier
{
    private const int HeaderLength = 4096;
    private const long MaxBytesToInspect = 256L * 1024 * 1024;

    /// <summary>
    ///     Executables, libraries, installers and scripts for any OS.
    /// </summary>
    private static readonly HashSet<string> BadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        ".exe", ".dll", ".com", ".scr", ".msi", ".msp", ".cpl", ".msc", ".sys", ".drv", ".ocx",
        ".cmd", ".bat", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".reg",
        // macOS
        ".command", ".dylib", ".pkg", ".mpkg", ".dmg", ".app", ".scpt", ".applescript", ".workflow", ".kext",
        // Linux / Unix
        ".sh", ".bash", ".zsh", ".fish", ".csh", ".ksh", ".so", ".elf", ".run", ".appimage", ".deb", ".rpm",
        // Cross-platform interpreters
        ".jar", ".class", ".py", ".pyc", ".pl", ".rb", ".php", ".lua"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".gz", ".tgz", ".tar", ".bz2", ".xz", ".cab", ".iso"
    };

    /// <summary>
    ///     Godot's exported (imported/converted) asset formats. Only accepted inside a PCK: they're data, not code.
    /// </summary>
    private static readonly HashSet<string> PckAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ctex", ".ctexarray", ".ccube", ".ccubearray", ".ctex3d", ".stex",
        ".oggvorbisstr", ".mp3str", ".sample", ".mp3",
        ".jpg", ".jpeg"
    };

    /// <summary>
    ///     Small text files Godot puts in exported PCKs.
    /// </summary>
    private static readonly HashSet<string> PckTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".import", ".remap", ".uid"
    };

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] GdScriptMarker = "GDScript"u8.ToArray();

    /// <summary>
    ///     Classifies one file.
    /// </summary>
    /// <param name="fullPath">Absolute path of the file on disk.</param>
    /// <param name="relativePath">Path relative to the item's content folder, used in findings.</param>
    /// <param name="insidePck">Whether the file was extracted from a PCK.</param>
    public static FileFinding Classify(string fullPath, string relativePath, bool insidePck)
    {
        var (verdict, reason) = ClassifyInternal(fullPath, relativePath, insidePck);
        return new FileFinding(relativePath, verdict, reason);
    }

    private static (FileVerdict, string) ClassifyInternal(string fullPath, string relativePath, bool insidePck)
    {
        var header = ReadHeader(fullPath);
        var length = new FileInfo(fullPath).Length;

        var executableKind = DetectExecutable(fullPath, header, length);
        if (executableKind != null)
        {
            return (FileVerdict.Bad, $"content is {executableKind}");
        }

        var segments = relativePath.Split('/');
        if (segments.SkipLast(1).Any(segment => segment.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
        {
            return (FileVerdict.Bad, "inside a macOS .app bundle");
        }

        var extension = Path.GetExtension(relativePath);
        if (BadExtensions.Contains(extension))
        {
            return (FileVerdict.Bad, $"executable or script file type ({extension})");
        }

        var archiveKind = DetectArchive(header);
        if (archiveKind != null || ArchiveExtensions.Contains(extension))
        {
            return (FileVerdict.ReviewHigh, $"archive ({archiveKind ?? extension}), contents not inspected");
        }

        switch (extension.ToLowerInvariant())
        {
            case ".json":
                return ClassifyJson(fullPath, header, length);
            case ".floc":
                return ClassifyModInfo(fullPath, header, length);
            case ".png":
                // The game's image loading also accepts WebP content in a .png
                return IsPng(header) || IsWebP(header)
                    ? (FileVerdict.Allowed, "png")
                    : (FileVerdict.Bad, "extension is .png but content isn't a PNG or WebP");
            case ".webp":
                return IsWebP(header)
                    ? (FileVerdict.Allowed, "webp")
                    : (FileVerdict.Bad, "extension is .webp but content isn't a WebP");
            case ".wav":
                return IsRiff(header, "WAVE"u8)
                    ? (FileVerdict.Allowed, "wav")
                    : (FileVerdict.Bad, "extension is .wav but content isn't a WAV");
            case ".ogg":
                return StartsWith(header, "OggS"u8.ToArray())
                    ? (FileVerdict.Allowed, "ogg")
                    : (FileVerdict.Bad, "extension is .ogg but content isn't an Ogg file");
            case ".glb":
                return StartsWith(header, "glTF"u8.ToArray())
                    ? (FileVerdict.Allowed, "glb")
                    : (FileVerdict.Bad, "extension is .glb but content isn't a binary glTF");
            case ".uids":
                return IsText(header)
                    ? (FileVerdict.Allowed, "uids")
                    : (FileVerdict.Bad, "extension is .uids but content is binary");
            case ".pck":
                // A PCK isn't suspicious by itself: its unpacked contents are scanned, and a PCK that can't be
                // unpacked is flagged bad by the scan. One inside a PCK is never loaded by the game.
                return insidePck
                    ? (FileVerdict.ReviewLow, "PCK inside a PCK, not unpacked (the game doesn't load these)")
                    : (FileVerdict.Allowed, $"PCK, unpacked to {Path.GetFileName(relativePath)}{WorkshopStorage.PckContentSuffix}/");
            case ".gd":
                return (FileVerdict.ReviewHigh, "GDScript source");
            case ".gdc":
                return (FileVerdict.ReviewHigh, "compiled GDScript");
            case ".tscn":
            case ".tres":
                return ClassifyTextResource(fullPath, header, length);
            case ".scn":
            case ".res":
                return ClassifyBinaryResource(fullPath, header, length);
        }

        if (insidePck)
        {
            if (PckTextExtensions.Contains(extension))
            {
                return IsText(header)
                    ? (FileVerdict.Allowed, "Godot metadata")
                    : (FileVerdict.Bad, $"extension is {extension} but content is binary");
            }

            if (PckAssetExtensions.Contains(extension))
            {
                return (FileVerdict.Allowed, "Godot asset");
            }
        }

        return (FileVerdict.ReviewLow, string.IsNullOrEmpty(extension)
            ? "file with no extension"
            : $"{extension} isn't on the allowlist");
    }

    private static (FileVerdict, string) ClassifyJson(string fullPath, byte[] header, long length)
    {
        if (!IsText(header))
        {
            return (FileVerdict.Bad, "extension is .json but content is binary");
        }

        if (length > MaxBytesToInspect)
        {
            return (FileVerdict.ReviewLow, "json too large to inspect");
        }

        try
        {
            JToken.Parse(File.ReadAllText(fullPath));
            return (FileVerdict.Allowed, "json");
        }
        catch (JsonException)
        {
            // Text that doesn't parse is more likely a broken mod than an attack
            return (FileVerdict.ReviewLow, "text but not valid JSON");
        }
    }

    /// <summary>
    ///     The game's mod-info file: JSON (see BirdGameData's ModInfo) whose optional PreviewImage.image_bytes is a
    ///     base64 PNG or WebP.
    /// </summary>
    private static (FileVerdict, string) ClassifyModInfo(string fullPath, byte[] header, long length)
    {
        if (!IsText(header))
        {
            return (FileVerdict.Bad, "extension is .floc but content is binary");
        }

        if (length > MaxBytesToInspect)
        {
            return (FileVerdict.ReviewLow, ".floc too large to inspect");
        }

        JToken root;
        try
        {
            root = JToken.Parse(File.ReadAllText(fullPath));
        }
        catch (JsonException)
        {
            return (FileVerdict.Bad, ".floc isn't valid JSON");
        }

        var imageToken = root.SelectToken("PreviewImage.image_bytes");
        if (imageToken == null || imageToken.Type == JTokenType.Null)
        {
            return (FileVerdict.Allowed, "mod info");
        }

        if (imageToken.Type != JTokenType.String)
        {
            return (FileVerdict.Bad, ".floc preview image isn't a base64 string");
        }

        byte[] imageBytes;
        try
        {
            imageBytes = Convert.FromBase64String(imageToken.Value<string>()!);
        }
        catch (FormatException)
        {
            return (FileVerdict.Bad, ".floc preview image isn't valid base64");
        }

        if (imageBytes.Length == 0)
        {
            return (FileVerdict.Allowed, "mod info (empty preview image)");
        }

        if (DetectExecutableHeader(imageBytes) is { } executableKind)
        {
            return (FileVerdict.Bad, $".floc preview image is {executableKind}");
        }

        return IsPng(imageBytes) || IsWebP(imageBytes)
            ? (FileVerdict.Allowed, "mod info")
            : (FileVerdict.Bad, ".floc preview image isn't a PNG or WebP");
    }

    private static (FileVerdict, string) ClassifyTextResource(string fullPath, byte[] header, long length)
    {
        if (!IsText(header))
        {
            return (FileVerdict.Bad, "text resource extension but content is binary");
        }

        if (length > MaxBytesToInspect)
        {
            return (FileVerdict.ReviewLow, "text resource too large to inspect");
        }

        return File.ReadAllText(fullPath).Contains("GDScript", StringComparison.Ordinal)
            ? (FileVerdict.ReviewHigh, "contains an embedded GDScript")
            : (FileVerdict.Allowed, "text resource without scripts");
    }

    private static (FileVerdict, string) ClassifyBinaryResource(string fullPath, byte[] header, long length)
    {
        if (StartsWith(header, "RSCC"u8.ToArray()))
        {
            return (FileVerdict.ReviewLow, "compressed binary resource, not inspected");
        }

        if (!StartsWith(header, "RSRC"u8.ToArray()))
        {
            return (FileVerdict.ReviewLow, "binary resource extension but not a Godot resource");
        }

        if (length > MaxBytesToInspect)
        {
            return (FileVerdict.ReviewLow, "binary resource too large to inspect");
        }

        // Uncompressed binary resources store class names as plain strings
        return File.ReadAllBytes(fullPath).AsSpan().IndexOf(GdScriptMarker) >= 0
            ? (FileVerdict.ReviewHigh, "binary resource references GDScript")
            : (FileVerdict.Allowed, "binary resource without scripts");
    }

    private static string? DetectExecutable(string fullPath, byte[] header, long length)
    {
        if (DetectExecutableHeader(header) is { } kind)
        {
            return kind;
        }

        // A PE header can sit past the bytes we read up front
        if (StartsWith(header, "MZ"u8.ToArray()) && header.Length >= 0x40)
        {
            var peOffset = BitConverter.ToUInt32(header, 0x3C);
            if ((long)peOffset + 4 <= length && ReadBytesAt(fullPath, peOffset, 4).AsSpan().SequenceEqual("PE\0\0"u8))
            {
                return "a Windows executable (PE)";
            }
        }

        return null;
    }

    /// <summary>
    ///     Executable detection using only the given bytes (a file's start, or an embedded blob).
    /// </summary>
    private static string? DetectExecutableHeader(byte[] header)
    {
        if (StartsWith(header, [0x7F, 0x45, 0x4C, 0x46]))
        {
            return "a Linux executable (ELF)";
        }

        if (StartsWith(header, [0xFE, 0xED, 0xFA, 0xCE]) || StartsWith(header, [0xFE, 0xED, 0xFA, 0xCF]) ||
            StartsWith(header, [0xCE, 0xFA, 0xED, 0xFE]) || StartsWith(header, [0xCF, 0xFA, 0xED, 0xFE]))
        {
            return "a macOS executable (Mach-O)";
        }

        if (StartsWith(header, [0xCA, 0xFE, 0xBA, 0xBE]))
        {
            return "a macOS universal binary or Java class";
        }

        if (StartsWith(header, "#!"u8.ToArray()))
        {
            return "a script (starts with #!)";
        }

        if (StartsWith(header, "MZ"u8.ToArray()) && header.Length >= 0x40)
        {
            var peOffset = BitConverter.ToUInt32(header, 0x3C);
            if ((long)peOffset + 4 <= header.Length && header.AsSpan((int)peOffset, 4).SequenceEqual("PE\0\0"u8))
            {
                return "a Windows executable (PE)";
            }
        }

        return null;
    }

    private static bool IsPng(byte[] header)
    {
        return StartsWith(header, PngSignature);
    }

    private static bool IsWebP(byte[] header)
    {
        return IsRiff(header, "WEBP"u8);
    }

    /// <summary>
    ///     RIFF container (`RIFF` + 4-byte size) of the given form type, e.g. `WAVE` or `WEBP`.
    /// </summary>
    private static bool IsRiff(byte[] header, ReadOnlySpan<byte> formType)
    {
        return header.Length >= 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
               header.AsSpan(8, 4).SequenceEqual(formType);
    }

    private static string? DetectArchive(byte[] header)
    {
        if (StartsWith(header, [0x50, 0x4B, 0x03, 0x04]))
        {
            return "zip";
        }

        if (StartsWith(header, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
        {
            return "7z";
        }

        if (StartsWith(header, "Rar!"u8.ToArray()))
        {
            return "rar";
        }

        if (StartsWith(header, [0x1F, 0x8B]))
        {
            return "gzip";
        }

        return null;
    }

    /// <summary>
    ///     No NUL bytes, except trailing ones (Godot NUL-terminates the text files it exports into a PCK).
    /// </summary>
    private static bool IsText(byte[] header)
    {
        var firstNul = Array.IndexOf(header, (byte)0);
        return firstNul < 0 || header.AsSpan(firstNul).IndexOfAnyExcept((byte)0) < 0;
    }

    private static bool StartsWith(byte[] data, byte[] prefix)
    {
        return data.AsSpan().StartsWith(prefix);
    }

    private static byte[] ReadHeader(string fullPath)
    {
        return ReadBytesAt(fullPath, 0, HeaderLength);
    }

    private static byte[] ReadBytesAt(string fullPath, long offset, int count)
    {
        using var stream = File.OpenRead(fullPath);
        if (offset >= stream.Length)
        {
            return [];
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(count, stream.Length - offset)];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total == buffer.Length ? buffer : buffer[..total];
    }
}
