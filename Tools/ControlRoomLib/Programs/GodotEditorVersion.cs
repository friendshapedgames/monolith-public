using System.IO.Compression;
using System.Security.Cryptography;
using ControlRoomLib.BaseMissions;
using ControlRoomLib.Core;

namespace ControlRoomLib.Programs;

/// <summary>
///     One official .NET ("mono") release of Godot: what its shortcut is called, what `--version` prints, and where to
///     download it from.
/// </summary>
public class GodotEditorVersion
{
    private static readonly HttpClient _client = new();

    /// <param name="versionNumber">Always three parts, e.g. `4.5.0`. Used for the shortcut and the install folder.</param>
    /// <param name="releaseName">Godot's own name for the release, e.g. `4.5-stable` (it drops a `.0` patch).</param>
    public GodotEditorVersion(string versionNumber, string releaseName)
    {
        VersionNumber = versionNumber;
        ReleaseName = releaseName;
    }

    public string VersionNumber { get; }

    public string ReleaseName { get; }

    public string ShortcutName => $"godot{VersionNumber}-mono";

    /// <summary>
    ///     What `godot --version` starts with, e.g. `4.6.2.stable.mono`
    /// </summary>
    public string VersionOutputPrefix => $"{ReleaseName.Replace('-', '.')}.mono";

    public string InstallDirectory =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "godot", $"{VersionNumber}-mono");

    private string ReleaseDownloadUrl => $"https://github.com/godotengine/godot/releases/download/{ReleaseName}";

    /// <summary>
    ///     True if the shortcut is registered and points at a file that exists
    /// </summary>
    public bool IsInstalled()
    {
        return Platform.SerializedState.Shortcuts.TryGetValue(ShortcutName, out var path) && File.Exists(path);
    }

    public void FailIfNotInstalled()
    {
        if (IsInstalled())
        {
            return;
        }

        var problem = Platform.SerializedState.Shortcuts.TryGetValue(ShortcutName, out var path)
            ? $"Shortcut `{ShortcutName}` points at {path}, which doesn't exist."
            : $"There's no `{ShortcutName}` shortcut.";

        throw new MissionFailedException(
            $"Godot {VersionNumber} (.NET) isn't installed. {problem}" +
            $"\n- If you have it installed: {ControlRoomConstants.GenerateMissionCommand<Shortcut>($"add {ShortcutName} <path to the Godot executable>")}" +
            $"\n- Or let ControlRoom install it to {InstallDirectory}: {ControlRoomConstants.SelfRunCommand} godot --install");
    }

    /// <summary>
    ///     Downloads this release from GitHub, checks it against the release's SHA512 sums, unpacks it to
    ///     <see cref="InstallDirectory" /> and points the shortcut at it. Windows and macOS only.
    /// </summary>
    public async Task Install()
    {
        var hostOperatingSystem = Platform.GetHostOperatingSystem();
        if (hostOperatingSystem is not (HostOperatingSystem.Windows or HostOperatingSystem.MacOs))
        {
            throw new MissionFailedException(
                $"Installing Godot isn't supported on {hostOperatingSystem}. Install Godot {VersionNumber} (.NET) by hand, then: " +
                ControlRoomConstants.GenerateMissionCommand<Shortcut>(
                    $"add {ShortcutName} <path to the Godot executable>"));
        }

        var assetName = hostOperatingSystem == HostOperatingSystem.Windows
            ? $"Godot_v{ReleaseName}_mono_win64.zip"
            : $"Godot_v{ReleaseName}_mono_macos.universal.zip";

        var expectedHash = await DownloadExpectedHash(assetName);

        var zipPath = Path.Join(Path.GetTempPath(), assetName);
        await OutPipe.LogMessage($"Downloading {ReleaseDownloadUrl}/{assetName}");
        var actualHash = await DownloadAndHash($"{ReleaseDownloadUrl}/{assetName}", zipPath);

        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(zipPath);
            throw new MissionFailedException(
                $"{assetName} doesn't match the release's SHA512-SUMS.txt (expected {expectedHash}, got {actualHash}). Deleted the download.");
        }

        await OutPipe.LogMessage($"Checksum OK. Unpacking to {InstallDirectory}");
        Directory.CreateDirectory(InstallDirectory);
        var executablePath = hostOperatingSystem == HostOperatingSystem.Windows
            ? UnpackWindows(zipPath)
            : await UnpackMacOs(zipPath);
        File.Delete(zipPath);

        Platform.SerializedState.Shortcuts[ShortcutName] = executablePath;
        await OutPipe.LogMessage(
            $"Installed Godot {VersionNumber}. Added shortcut [{ShortcutName}] = {executablePath}");
    }

    private async Task<string> DownloadExpectedHash(string assetName)
    {
        var sumsUrl = $"{ReleaseDownloadUrl}/SHA512-SUMS.txt";
        await OutPipe.LogMessage($"Reading checksums from {sumsUrl}");

        string sums;
        try
        {
            sums = await _client.GetStringAsync(sumsUrl);
        }
        catch (HttpRequestException exception)
        {
            throw new MissionFailedException($"Could not download {sumsUrl}", exception);
        }

        // Each line is `<hash>  <file name>`
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1] == assetName)
            {
                return parts[0];
            }
        }

        throw new MissionFailedException($"{sumsUrl} has no checksum for {assetName}");
    }

    /// <summary>
    ///     Streams <paramref name="url" /> to <paramref name="destinationPath" /> and returns its SHA512 as hex
    /// </summary>
    /// <param name="url">What to download</param>
    /// <param name="destinationPath">Where to save it; overwritten if it exists</param>
    private static async Task<string> DownloadAndHash(string url, string destinationPath)
    {
        try
        {
            using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            await using var downloadStream = await response.Content.ReadAsStreamAsync();
            await using (var fileStream = File.Create(destinationPath))
            {
                await downloadStream.CopyToAsync(fileStream);
            }

            await using var savedFile = File.OpenRead(destinationPath);
            return Convert.ToHexString(await SHA512.HashDataAsync(savedFile));
        }
        catch (HttpRequestException exception)
        {
            throw new MissionFailedException($"Could not download {url}", exception);
        }
    }

    /// <summary>
    ///     Unpacks the zip and returns the path to the editor executable (not the `_console` one)
    /// </summary>
    private string UnpackWindows(string zipPath)
    {
        ZipFile.ExtractToDirectory(zipPath, InstallDirectory, true);

        var executableName = $"Godot_v{ReleaseName}_mono_win64.exe";
        var executable = Directory.EnumerateFiles(InstallDirectory, executableName, SearchOption.AllDirectories)
            .FirstOrDefault();

        if (executable == null)
        {
            throw new MissionFailedException(
                $"Unpacked to {InstallDirectory}, but couldn't find {executableName} in it");
        }

        return executable;
    }

    /// <summary>
    ///     Unpacks the zip with `ditto` (which keeps the app bundle's permissions and symlinks), clears the quarantine
    ///     flag, and returns the path to the executable inside the app bundle
    /// </summary>
    private async Task<string> UnpackMacOs(string zipPath)
    {
        var ditto = new ExternalProgram("ditto", InstallDirectory);
        await ditto.Run("-x", "-k", zipPath, InstallDirectory);
        if (!ditto.WasSuccessful())
        {
            throw new MissionFailedException($"Could not unpack {zipPath} to {InstallDirectory}, see the output above");
        }

        var appBundle = Directory.EnumerateDirectories(InstallDirectory, "Godot_mono.app", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (appBundle == null)
        {
            throw new MissionFailedException($"Unpacked to {InstallDirectory}, but couldn't find Godot_mono.app in it");
        }

        // Files we download ourselves usually aren't quarantined, so this failing isn't a problem
        var xattr = new ExternalProgram("xattr", InstallDirectory);
        await xattr.Run("-dr", "com.apple.quarantine", appBundle);

        var executable = Path.Join(appBundle, "Contents", "MacOS", "Godot");
        if (!File.Exists(executable))
        {
            throw new MissionFailedException($"Unpacked to {InstallDirectory}, but {executable} doesn't exist");
        }

        return executable;
    }
}