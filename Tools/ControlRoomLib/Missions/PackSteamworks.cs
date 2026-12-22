using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using ControlRoomLib.Core;
using ControlRoomLib.Programs;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Builds Packages/SteamworksStandalone from the newest upstream Steamworks.NET release tag: every managed wrapper is
///     built from source (upstream's Standalone2.0 project) and every native steam_api lib comes from the tag's Unity
///     Plugins folder, staged in NuGet package layout and packed.
/// </summary>
[UsedImplicitly]
public class PackSteamworks : Mission
{
    private const string PackageDirectory = "Packages/SteamworksStandalone";
    private const string ProjectPath = PackageDirectory + "/SteamworksStandalone.csproj";
    private const string StagingDirectory = PackageDirectory + "/Steamworks";
    private const string TargetFramework = "netstandard2.1";

    private const string UpstreamRepoUrl = "https://github.com/rlabrecque/Steamworks.NET.git";
    private const string UpstreamDefaultBranch = "master";
    private const string UpstreamSandboxName = "Steamworks.NET";
    private const string UpstreamProjectPath = "Standalone2.0/Steamworks.NET.Standard.csproj";
    private const string UpstreamVersionFilePath = "com.rlabrecque.steamworks.net/Runtime/Version.cs";
    private const string UpstreamPluginsPath = "com.rlabrecque.steamworks.net/Plugins";

    /// <summary>
    ///     Upstream build configurations. Only Windows x64 differs in code (it P/Invokes "steam_api64"); the OSX-Linux arm64
    ///     configuration exists upstream but never ships, which is why Apple Silicon needed a source build in the first place.
    /// </summary>
    private static readonly ManagedBuild[] _managedBuilds =
    [
        new("Windows", "x64", Machine.Amd64),
        new("Windows", "x86", Machine.I386),
        new("OSX-Linux", "x64", Machine.Amd64),
        new("OSX-Linux", "arm64", Machine.Arm64)
    ];

    private static readonly RuntimeTarget[] _runtimeTargets =
    [
        new("win-x64", _managedBuilds[0], "steam_api64.dll"),
        new("win-x86", _managedBuilds[1], "steam_api.dll"),
        new("linux-x64", _managedBuilds[2], "libsteam_api.so"),
        new("linux-arm64", _managedBuilds[3], "linuxarm64/libsteam_api.so"),
        new("osx-x64", _managedBuilds[2], "steam_api.bundle/Contents/MacOS/libsteam_api.dylib"),
        new("osx-arm64", _managedBuilds[3], "steam_api.bundle/Contents/MacOS/libsteam_api.dylib")
    ];

    // Compile-time reference (lib/); the API is identical across builds
    private static readonly ManagedBuild _referenceBuild = _managedBuilds[0];

    private static readonly Regex _versionXmlElement = new(@"<Version>(?<version>[^<]*)</Version>");
    private static readonly Regex _upstreamVersionConstant = new(@"SteamworksNETVersion\s*=\s*""(?<version>[^""]+)""");
    private static readonly Regex _releaseTagRegex = new(@"^\d+\.\d+\.\d+$");

    public PackSteamworks(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        var files = ControlRoomConstants.WorkingDirectoryFiles;
        MissionAssert.IsTrue(files.HasFile(ProjectPath),
            $"Could not find {ProjectPath} (is ControlRoom running from the repo root?)");

        var csproj = await files.ReadFileAsync(ProjectPath);
        var matches = _versionXmlElement.Matches(csproj);
        MissionAssert.IsTrue(matches.Count == 1,
            $"Expected exactly one <Version> element in {ProjectPath}, found {matches.Count}");
        var currentVersion = matches[0].Groups["version"].Value;

        var repo = await VirtualRepo.GetAndInitialize(UpstreamRepoUrl, UpstreamSandboxName, UpstreamDefaultBranch);
        var upstreamVersion = await GetLatestReleaseTag(repo);
        await OutPipe.LogMessage(
            $"Newest upstream Steamworks.NET release is {upstreamVersion}, package is currently {currentVersion}");

        var newVersion = await ChooseNewVersion(currentVersion, upstreamVersion);
        if (newVersion == null)
        {
            await OutPipe.LogMessage("Nothing to do");
            return;
        }

        // Build and verify everything before touching the staging folder or csproj, so a failure leaves nothing half-done
        await repo.Git.CheckoutTag(upstreamVersion);
        var versionMatch = _upstreamVersionConstant.Match(repo.Files.ReadFile(UpstreamVersionFilePath));
        MissionAssert.IsTrue(versionMatch.Success && versionMatch.Groups["version"].Value == upstreamVersion,
            $"Upstream {UpstreamVersionFilePath} at tag {upstreamVersion} says `{versionMatch.Groups["version"].Value}`, expected {upstreamVersion}");

        var builtDlls = await BuildManagedWrappers(repo, upstreamVersion);
        StageNugetLayout(repo, builtDlls);
        await OutPipe.LogMessage($"Staged {_runtimeTargets.Length} runtimes into {StagingDirectory}");

        await File.WriteAllTextAsync(files.FileInfoAt(ProjectPath).FullName,
            _versionXmlElement.Replace(csproj, $"<Version>{newVersion}</Version>", 1));
        await OutPipe.LogMessage($"Bumped {ProjectPath} version: {currentVersion} -> {newVersion}");

        var dotnet = new ProgramDotnet();
        await dotnet.Pack(ProjectPath);

        // ExternalProgram only logs a nonzero exit code, so check the result explicitly
        var nupkgPath = $"{PackageDirectory}/nupkg/Steamworks.NET.Standalone.{newVersion}.nupkg";
        MissionAssert.IsTrue(dotnet.MostRecentExitCode == 0 && files.HasFile(nupkgPath),
            $"dotnet pack failed (exit code {dotnet.MostRecentExitCode}); expected {nupkgPath}");

        await OutPipe.LogMessage($"Packed {nupkgPath}");
        await OutPipe.LogMessage(
            $@"Remember to update the reference in the game project: <PackageReference Include=""Steamworks.NET.Standalone"" Version=""{newVersion}"" />");
    }

    private static async Task<string> GetLatestReleaseTag(VirtualRepo repo)
    {
        var releaseTags = (await repo.Git.GetAllTags()).Where(tag => _releaseTagRegex.IsMatch(tag)).ToList();
        MissionAssert.IsTrue(releaseTags.Count > 0, $"No release tags (like 2025.165.0) found in {UpstreamRepoUrl}");
        return releaseTags.MaxBy(Version.Parse)!;
    }

    /// <summary>
    ///     A new upstream release uses its version as-is. Repacking the same release bumps a 4th "repack revision" part
    ///     (NuGet caches by id+version, so contents must never change under an existing version). Returns null to stop.
    /// </summary>
    private static async Task<string?> ChooseNewVersion(string currentVersion, string upstreamVersion)
    {
        MissionAssert.IsTrue(Version.TryParse(currentVersion, out var current),
            $"Current package version `{currentVersion}` isn't a valid version");

        var currentUpstream = new Version(current!.Major, current.Minor, current.Build);
        var latestUpstream = Version.Parse(upstreamVersion);

        if (latestUpstream > currentUpstream)
        {
            return upstreamVersion;
        }

        MissionAssert.IsTrue(latestUpstream == currentUpstream,
            $"Package version {currentVersion} is newer than the newest upstream release {upstreamVersion}");

        // Same upstream release: only worth repacking if our packaging changed. Version.Revision is -1 when absent.
        // A 4th part of 0 would be normalized away by NuGet, so revisions start at 1.
        var repackVersion = $"{upstreamVersion}.{Math.Max(current.Revision, 0) + 1}";
        var response = await OutPipe.Prompt(
            $"Package is already on upstream {upstreamVersion}. Repack it as {repackVersion}?", "no");
        return response != null && response.StartsWith("y", StringComparison.OrdinalIgnoreCase) ? repackVersion : null;
    }

    private static async Task<Dictionary<ManagedBuild, string>> BuildManagedWrappers(VirtualRepo repo,
        string upstreamVersion)
    {
        // Untracked build output survives VirtualRepo's reset, so start clean to avoid packing a stale DLL
        foreach (var staleDirectory in new[] { "Standalone2.0/bin", "Standalone2.0/obj" })
        {
            var fullPath = Path.Join(repo.Files.GetCurrentDirectory(), staleDirectory);
            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, true);
            }
        }

        var expectedVersion = Version.Parse($"{upstreamVersion}.0");
        var dotnet = new ProgramDotnet(repo.Files.GetCurrentDirectory());
        var builtDlls = new Dictionary<ManagedBuild, string>();

        foreach (var build in _managedBuilds)
        {
            await OutPipe.LogMessage($"Building Steamworks.NET {upstreamVersion} for {build} from source");
            await dotnet.BuildProjectAtPath(UpstreamProjectPath, build.Configuration, new Dictionary<string, string>
            {
                ["Platform"] = build.Platform,
                // The sandbox lives inside this repo, so don't let our root Directory.Build.props/targets
                // (Nullable + WarningsAsErrors=nullable, analyzers) leak into a third-party build
                ["ImportDirectoryBuildProps"] = "false",
                ["ImportDirectoryBuildTargets"] = "false",
                // Upstream's SDK project disables assembly info (it lives in the old Standalone project), which would
                // leave the assembly at 0.0.0.0
                ["GenerateAssemblyInfo"] = "true",
                ["AssemblyVersion"] = expectedVersion.ToString(),
                ["FileVersion"] = expectedVersion.ToString(),
                ["InformationalVersion"] = upstreamVersion,
                ["AssemblyTitle"] = "Steamworks.NET",
                ["Product"] = "Steamworks.NET",
                ["Company"] = "Riley Labrecque"
            });

            var outputPath =
                $"Standalone2.0/bin/{build.Platform}/{build.Configuration}/{TargetFramework}/Steamworks.NET.dll";
            MissionAssert.IsTrue(dotnet.MostRecentExitCode == 0 && repo.Files.HasFile(outputPath),
                $"Building upstream Steamworks.NET for {build} failed (exit code {dotnet.MostRecentExitCode}); expected {outputPath}");

            var dllPath = repo.Files.FileInfoAt(outputPath).FullName;
            using (var peReader = new PEReader(File.OpenRead(dllPath)))
            {
                var machine = peReader.PEHeaders.CoffHeader.Machine;
                MissionAssert.IsTrue(machine == build.ExpectedMachine,
                    $"{build} build targets {machine}, expected {build.ExpectedMachine}");
            }

            var builtVersion = AssemblyName.GetAssemblyName(dllPath).Version;
            MissionAssert.IsTrue(builtVersion == expectedVersion,
                $"{build} build is version {builtVersion}, expected {expectedVersion}");

            builtDlls[build] = dllPath;
        }

        return builtDlls;
    }

    /// <summary>
    ///     Replaces the staging folder with exactly the package layout (lib/ + runtimes/&lt;rid&gt;/{lib,native}/), which
    ///     SteamworksStandalone.csproj packs as-is.
    /// </summary>
    private static void StageNugetLayout(VirtualRepo repo, Dictionary<ManagedBuild, string> builtDlls)
    {
        var files = ControlRoomConstants.WorkingDirectoryFiles;

        // Check every native lib exists before deleting anything
        foreach (var target in _runtimeTargets)
        {
            MissionAssert.IsTrue(repo.Files.HasFile($"{UpstreamPluginsPath}/{target.NativeLibPathInPlugins}"),
                $"Upstream is missing {UpstreamPluginsPath}/{target.NativeLibPathInPlugins} (needed for {target.RuntimeId})");
        }

        var stagingFullPath = files.FileInfoAt(StagingDirectory).FullName;
        if (Directory.Exists(stagingFullPath))
        {
            Directory.Delete(stagingFullPath, true);
        }

        void CopyInto(string sourceFullPath, string destinationRelativePath)
        {
            var destination = files.FileInfoAt($"{StagingDirectory}/{destinationRelativePath}");
            destination.Directory!.Create();
            File.Copy(sourceFullPath, destination.FullName);
        }

        CopyInto(builtDlls[_referenceBuild], $"lib/{TargetFramework}/Steamworks.NET.dll");

        foreach (var target in _runtimeTargets)
        {
            CopyInto(builtDlls[target.Build], $"runtimes/{target.RuntimeId}/lib/{TargetFramework}/Steamworks.NET.dll");

            var nativeSource = repo.Files.FileInfoAt($"{UpstreamPluginsPath}/{target.NativeLibPathInPlugins}").FullName;
            CopyInto(nativeSource, $"runtimes/{target.RuntimeId}/native/{Path.GetFileName(target.NativeLibPathInPlugins)}");
        }
    }

    private record ManagedBuild(string Configuration, string Platform, Machine ExpectedMachine)
    {
        public override string ToString()
        {
            return $"{Configuration}|{Platform}";
        }
    }

    private record RuntimeTarget(string RuntimeId, ManagedBuild Build, string NativeLibPathInPlugins);
}