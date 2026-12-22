using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace ControlRoom.Missions;

/// <summary>
///     Copies a module (a folder of files shared between games) between its canonical copy in the templates folder
///     and a game's copy, in either direction. A manifest in the game's copy records the hashes from the last copy,
///     so a copy can tell "the other side is out of date" apart from "the other side was edited by hand", and refuse
///     to overwrite hand edits.
/// </summary>
public class ModuleCopy
{
    public const string ManifestFileName = ".module.json";

    /// <summary>
    ///     Files that operating systems drop into folders. They're never part of a module.
    /// </summary>
    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "desktop.ini"
    };

    private readonly string _gameRoot;
    private readonly string _moduleName;
    private readonly List<(string Placeholder, string Value)> _placeholders;
    private readonly string _templateRoot;

    /// <param name="moduleName">The module's folder name, e.g. "ConfigEditor"</param>
    /// <param name="templateRoot">The module's canonical folder, e.g. "Templates/Godot/Modules/ConfigEditor"</param>
    /// <param name="gameRoot">The module's folder in a game, e.g. "BirdGame/modules/ConfigEditor"</param>
    /// <param name="placeholders">
    ///     Text that stands in for a game-specific value in the template, e.g. ("DATA_ASSEMBLY", "BirdGameData").
    ///     Pull replaces each placeholder with its value, push replaces each value with its placeholder.
    /// </param>
    public ModuleCopy(string moduleName, string templateRoot, string gameRoot,
        List<(string Placeholder, string Value)> placeholders)
    {
        _moduleName = moduleName;
        _templateRoot = templateRoot;
        _gameRoot = gameRoot;
        _placeholders = placeholders;
    }

    public string TemplateRoot => _templateRoot;
    public string GameRoot => _gameRoot;

    /// <summary>
    ///     Works out what copying the template's version into the game would do, without changing anything.
    /// </summary>
    public ModuleCopyPlan PlanPull(bool force)
    {
        var manifest = ReadManifest();
        var template = ReadFolder(_templateRoot);
        var game = ReadFolder(_gameRoot);

        return Plan(ModuleCopyDirection.Pull, template, game, FillPlaceholders, entry => entry.GameHash, manifest,
            false, force);
    }

    /// <summary>
    ///     Works out what copying the game's version back into the template would do, without changing anything.
    /// </summary>
    public ModuleCopyPlan PlanPush(bool force)
    {
        var manifest = ReadManifest();
        var game = ReadFolder(_gameRoot);
        var template = ReadFolder(_templateRoot);

        return Plan(ModuleCopyDirection.Push, game, template, RestorePlaceholders, entry => entry.TemplateHash,
            manifest, true, force);
    }

    /// <summary>
    ///     Writes and deletes the plan's files, then rewrites the game's manifest. Does nothing if the plan has
    ///     conflicts.
    /// </summary>
    public void Apply(ModuleCopyPlan plan)
    {
        if (plan.Conflicts.Count > 0)
        {
            throw new InvalidOperationException("Cannot apply a module copy plan that has conflicts");
        }

        var destinationRoot = plan.Direction == ModuleCopyDirection.Pull ? _gameRoot : _templateRoot;

        foreach (var write in plan.Writes)
        {
            var path = Path.Join(destinationRoot, write.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, write.Content);
        }

        foreach (var delete in plan.Deletes)
        {
            File.Delete(Path.Join(destinationRoot, delete));
        }

        DeleteEmptyFolders(destinationRoot);

        Directory.CreateDirectory(_gameRoot);
        var sortedFiles = new SortedDictionary<string, ModuleManifestEntry>(plan.NewManifest.Files,
            StringComparer.Ordinal);
        var json = JsonConvert.SerializeObject(new ModuleManifest { Module = _moduleName, Files = new(sortedFiles) },
            Formatting.Indented);
        File.WriteAllText(Path.Join(_gameRoot, ManifestFileName), json.ReplaceLineEndings("\n") + "\n");
    }

    /// <summary>
    ///     The direction-independent part of planning a copy from one side to the other.
    /// </summary>
    /// <param name="direction">Which way the copy goes</param>
    /// <param name="source">The files being copied, keyed by path relative to the module folder</param>
    /// <param name="destination">The files about to be overwritten, keyed the same way</param>
    /// <param name="convert">Turns a source file into what the destination file should be</param>
    /// <param name="destinationHashOf">Picks the destination side's hash out of a manifest entry</param>
    /// <param name="manifest">The game's manifest from the last copy, or null if this module was never copied</param>
    /// <param name="unmanagedDestinationFilesConflict">
    ///     What to do with a destination file the manifest doesn't know about. True: it's a conflict (in the template,
    ///     another game pushed it). False: leave it alone with a warning (in a game, it's a file that isn't part of the
    ///     module yet).
    /// </param>
    /// <param name="force">Overwrite and delete conflicting files instead of reporting them</param>
    private static ModuleCopyPlan Plan(ModuleCopyDirection direction, Dictionary<string, byte[]> source,
        Dictionary<string, byte[]> destination, Func<byte[], byte[]> convert,
        Func<ModuleManifestEntry, string> destinationHashOf, ModuleManifest? manifest,
        bool unmanagedDestinationFilesConflict, bool force)
    {
        var plan = new ModuleCopyPlan(direction);
        var sourceSide = direction == ModuleCopyDirection.Pull ? "template" : "game";
        var destinationSide = direction == ModuleCopyDirection.Pull ? "game" : "template";

        foreach (var (path, sourceContent) in source.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            var expected = convert(sourceContent);
            if (!expected.SequenceEqual(sourceContent))
            {
                plan.Substituted.Add(path);
            }

            var sourceHash = Hash(sourceContent);
            var expectedHash = Hash(expected);
            plan.NewManifest.Files[path] = direction == ModuleCopyDirection.Pull
                ? new ModuleManifestEntry { GameHash = expectedHash, TemplateHash = sourceHash }
                : new ModuleManifestEntry { GameHash = sourceHash, TemplateHash = expectedHash };

            ModuleManifestEntry? entry = null;
            manifest?.Files.TryGetValue(path, out entry);

            if (destination.TryGetValue(path, out var destinationContent))
            {
                var destinationHash = Hash(destinationContent);
                if (destinationHash == expectedHash)
                {
                    plan.UnchangedCount++;
                }
                else if (entry != null && destinationHash == destinationHashOf(entry))
                {
                    plan.Writes.Add(new ModuleFileWrite(path, expected));
                }
                else
                {
                    plan.AddConflictOrForce(force, path,
                        entry == null
                            ? $"already exists in the {destinationSide} but was never copied by this mission"
                            : $"edited in the {destinationSide} since the last copy",
                        () => plan.Writes.Add(new ModuleFileWrite(path, expected)));
                }
            }
            else if (entry != null)
            {
                plan.AddConflictOrForce(force, path, $"deleted from the {destinationSide} since the last copy",
                    () => plan.Writes.Add(new ModuleFileWrite(path, expected)));
            }
            else
            {
                plan.Writes.Add(new ModuleFileWrite(path, expected));
            }
        }

        foreach (var (path, destinationContent) in destination.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            if (source.ContainsKey(path))
            {
                continue;
            }

            ModuleManifestEntry? entry = null;
            manifest?.Files.TryGetValue(path, out entry);

            if (entry != null)
            {
                if (Hash(destinationContent) == destinationHashOf(entry))
                {
                    plan.Deletes.Add(path);
                }
                else
                {
                    plan.AddConflictOrForce(force, path,
                        $"removed from the {sourceSide}, but edited in the {destinationSide} since the last copy",
                        () => plan.Deletes.Add(path));
                }
            }
            else if (unmanagedDestinationFilesConflict)
            {
                plan.AddConflictOrForce(force, path,
                    $"added to the {destinationSide} since this game last pulled (probably by another game's push)",
                    () => plan.Deletes.Add(path));
            }
            else
            {
                plan.Warnings.Add(
                    $"{path}: in the {destinationSide} but not part of the module, left alone. Push to add it to the template.");
            }
        }

        return plan;
    }

    private byte[] FillPlaceholders(byte[] content)
    {
        return ReplaceText(content, _placeholders.Select(a => (a.Placeholder, a.Value)));
    }

    private byte[] RestorePlaceholders(byte[] content)
    {
        return ReplaceText(content, _placeholders.Select(a => (a.Value, a.Placeholder)));
    }

    /// <summary>
    ///     Applies text replacements to a text file. Binary files come back untouched.
    /// </summary>
    private static byte[] ReplaceText(byte[] content, IEnumerable<(string From, string To)> replacements)
    {
        if (!TryDecodeText(content, out var text))
        {
            return content;
        }

        var replaced = text;
        foreach (var (from, to) in replacements)
        {
            replaced = replaced.Replace(from, to);
        }

        return replaced == text ? content : Encoding.UTF8.GetBytes(replaced);
    }

    /// <summary>
    ///     Decodes a file as UTF-8 text, only if it is text: no null bytes, and decoding then encoding gives back the
    ///     same bytes (so a byte order mark and the exact bytes survive a round trip).
    /// </summary>
    private static bool TryDecodeText(byte[] content, out string text)
    {
        text = string.Empty;
        if (Array.IndexOf(content, (byte)0) >= 0)
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(content);
        if (!Encoding.UTF8.GetBytes(decoded).AsSpan().SequenceEqual(content))
        {
            return false;
        }

        text = decoded;
        return true;
    }

    /// <summary>
    ///     Hashes a file's contents. Text files are hashed with CRLF line endings turned into LF, because git checks
    ///     text files out with different line endings on Windows and macOS, and the manifest must agree on both.
    /// </summary>
    private static string Hash(byte[] content)
    {
        var bytes = TryDecodeText(content, out var text)
            ? Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))
            : content;
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private ModuleManifest? ReadManifest()
    {
        var path = Path.Join(_gameRoot, ManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var manifest = JsonConvert.DeserializeObject<ModuleManifest>(File.ReadAllText(path));
        if (manifest == null)
        {
            throw new InvalidDataException($"Could not read {path}");
        }

        return manifest;
    }

    /// <summary>
    ///     Reads every file in a module folder, keyed by its path relative to the folder with `/` separators. Skips
    ///     the manifest and OS clutter. A folder that doesn't exist reads as empty.
    /// </summary>
    private static Dictionary<string, byte[]> ReadFolder(string root)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var fullPath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            if (relativePath == ManifestFileName || IgnoredFileNames.Contains(Path.GetFileName(relativePath)))
            {
                continue;
            }

            result[relativePath] = File.ReadAllBytes(fullPath);
        }

        return result;
    }

    /// <summary>
    ///     Removes folders left empty by deletes, below <paramref name="root" /> (never the root itself).
    /// </summary>
    private static void DeleteEmptyFolders(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in Directory.GetDirectories(root))
        {
            DeleteEmptyFolders(folder);
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
    }
}

public enum ModuleCopyDirection
{
    /// <summary>
    ///     Template → game
    /// </summary>
    Pull,

    /// <summary>
    ///     Game → template
    /// </summary>
    Push
}

public record ModuleFileWrite(string Path, byte[] Content);

public record ModuleConflict(string Path, string Reason);

/// <summary>
///     What a module copy will do. Built by <see cref="ModuleCopy" /> and applied with
///     <see cref="ModuleCopy.Apply" />.
/// </summary>
public class ModuleCopyPlan
{
    public ModuleCopyPlan(ModuleCopyDirection direction)
    {
        Direction = direction;
    }

    public ModuleCopyDirection Direction { get; }
    public List<ModuleFileWrite> Writes { get; } = new();
    public List<string> Deletes { get; } = new();
    public List<ModuleConflict> Conflicts { get; } = new();

    /// <summary>
    ///     Conflicts that --force overrode. They're already in <see cref="Writes" /> or <see cref="Deletes" />.
    /// </summary>
    public List<ModuleConflict> Forced { get; } = new();

    public List<string> Warnings { get; } = new();

    /// <summary>
    ///     Files whose placeholders were filled in (pull) or restored (push).
    /// </summary>
    public List<string> Substituted { get; } = new();

    public int UnchangedCount { get; set; }
    public ModuleManifest NewManifest { get; } = new();

    public void AddConflictOrForce(bool force, string path, string reason, Action forcedAction)
    {
        if (force)
        {
            Forced.Add(new ModuleConflict(path, reason));
            forcedAction();
        }
        else
        {
            Conflicts.Add(new ModuleConflict(path, reason));
        }
    }
}

public class ModuleManifest
{
    [JsonProperty("module")]
    public string Module { get; set; } = string.Empty;

    [JsonProperty("files")]
    public Dictionary<string, ModuleManifestEntry> Files { get; set; } = new(StringComparer.Ordinal);
}

public class ModuleManifestEntry
{
    /// <summary>
    ///     Hash of the file as it was in the game after the last copy (placeholders filled in).
    /// </summary>
    [JsonProperty("game")]
    public string GameHash { get; set; } = string.Empty;

    /// <summary>
    ///     Hash of the file as it was in the template after the last copy (placeholders in place).
    /// </summary>
    [JsonProperty("template")]
    public string TemplateHash { get; set; } = string.Empty;
}
