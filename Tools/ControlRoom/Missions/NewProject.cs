using System.Text;
using System.Xml;
using System.Xml.Linq;
using ControlRoomLib.Core;
using ControlRoomLib.Missions;
using ControlRoomLib.Programs;
using SecretPlanCore.Core;

namespace ControlRoom.Missions;

public class NewProject : Mission
{
    public NewProject(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        if (Platform.IsRepl)
        {
            throw new MissionFailedException($"Cannot run {nameof(NewProject)} in REPL mode");
        }
        
        var newAssemblyName = PositionalArgs.Get(0, "Assembly Name").ParseAsString();
        var dataAssemblyName = newAssemblyName + "Data";

        if (Directory.Exists(newAssemblyName))
        {
            throw new MissionFailedException($"Directory already exists: {newAssemblyName}");
        }

        var projectDirectory = new RealFileSystem(newAssemblyName);

        var copyToRootFiles = ControlRoomConstants.WorkingDirectoryFiles.GetDirectory("Templates/Godot/CopyToRoot");
        foreach (var path in copyToRootFiles.GetFilesAt("."))
        {
            var content = await copyToRootFiles.ReadFileAsync(path);
            await projectDirectory.WriteToFileAsync(path, content.Replace("DATA_ASSEMBLY", dataAssemblyName));
        }

        // Pulled in-process rather than via `module pull`, because that mission builds Data/<Game>Data first, which
        // doesn't exist yet. The CopyToRoot files reference module scenes, so this has to happen before Godot opens.
        foreach (var moduleFolder in Directory.GetDirectories(Module.TemplateModulesFolder))
        {
            var moduleName = Path.GetFileName(moduleFolder);
            var moduleCopy = Module.CreateCopy(moduleName, newAssemblyName);
            moduleCopy.Apply(moduleCopy.PlanPull(false));
            await OutPipe.LogMessage($"Pulled module {moduleName}");
        }

        var defaultAssetsFiles = ControlRoomConstants.WorkingDirectoryFiles.GetDirectory("Templates/Godot/DefaultAssets");
        foreach (var path in defaultAssetsFiles.GetFilesAt("."))
        {
            var content = defaultAssetsFiles.ReadBytes(path);
            projectDirectory.WriteToFileBytes(Path.Join("DefaultAssets", path), content);
        }

        await ApplyAssemblyToTemplateAndCopy("project.godot", newAssemblyName);
        await ApplyAssemblyToTemplateAndCopy("export_presets.cfg", newAssemblyName);

        var sampleCsFile = new StringBuilder();
        sampleCsFile.AppendLine($"namespace {newAssemblyName};");
        sampleCsFile.AppendLine();
        sampleCsFile.AppendLine("public class Sample");
        sampleCsFile.AppendLine("{");
        sampleCsFile.AppendLine();
        sampleCsFile.AppendLine("}");

        await projectDirectory.WriteToFileAsync($"{newAssemblyName}/Sample.cs", sampleCsFile.ToString());

        VersionChange.WriteVersionFile(projectDirectory, new SecretPlanVersion());

        await OutPipe.LogMessage("Please run Project > Tools > C# > Create C# Solution");

        var godot = new ProgramGodotLatest(newAssemblyName);
        await godot.Run("--editor");

        if (!projectDirectory.HasFile($"{newAssemblyName}.sln"))
        {
            throw new MissionFailedException($"Could not find {newAssemblyName}.sln");
        }

        if (!projectDirectory.HasFile($"{newAssemblyName}.csproj"))
        {
            throw new MissionFailedException($"Could not find {newAssemblyName}.csproj");
        }

        // The CopyToRoot files use [Relay], which comes from the FriendShapedGenerators source generator
        EnableFriendShapedGenerators(Path.Join(newAssemblyName, $"{newAssemblyName}.csproj"));

        var gameDotnet = new ProgramDotnet(newAssemblyName);

        await AddReference(gameDotnet, "../Packages/ExTween/ExTween.csproj");

        await AddReference(gameDotnet, "../Packages/SecretPlanCore/SecretPlanCore.csproj");
        
        await AddReference(gameDotnet, "../Packages/SecretPlanGodot/SecretPlanGodot.csproj");
        
        var dataProjectFiles = new RealFileSystem(Path.Join("Data", dataAssemblyName));
        var dataDotnet = new ProgramDotnet(dataProjectFiles.GetCurrentDirectory());

        await dataDotnet.CreateNewClassLib(DotnetVersion.Net8);
        
        dataProjectFiles.DeleteFile("Class1.cs");
        
        await dataDotnet.CreateNewSolution();
        
        // add own csproj to sln
        await dataDotnet.AddProjectToCurrentSolution($"{dataAssemblyName}.csproj");
        
        var copyToDataFiles = ControlRoomConstants.WorkingDirectoryFiles.GetDirectory("Templates/Godot/CopyToData");
        foreach (var path in copyToDataFiles.GetFilesAt("."))
        {
            var content = await copyToDataFiles.ReadFileAsync(path);
            await dataProjectFiles.WriteToFileAsync(path, content.Replace("DATA_ASSEMBLY", dataAssemblyName));
        }

        await AddReference(dataDotnet, $"../../Tools/ControlRoomLib/ControlRoomLib.csproj");
        
        await AddReference(gameDotnet, $"../Data/{dataAssemblyName}/{dataAssemblyName}.csproj");

        var controlRoom = new ProgramControlRoom(".");

        // This will involve loading a new data assembly so we want a separate ControlRoom instance rather than running a mission locally
        // I'm not sure what happens if we load multiple data assemblies, probably not the right thing.
        await controlRoom.RunMission<ConfigManagement>($"catalogue", $"--gamedirectory={newAssemblyName}");

        await godot.Run("--editor");
    }

    /// <summary>
    ///     Adds &lt;UseFriendShapedGenerators&gt;true&lt;/UseFriendShapedGenerators&gt; to the csproj's first
    ///     PropertyGroup. Directory.Build.targets turns that into an analyzer reference to FriendShapedGenerators.
    /// </summary>
    /// <param name="csprojPath">The game's csproj, as Godot created it.</param>
    private static void EnableFriendShapedGenerators(string csprojPath)
    {
        var csproj = XDocument.Load(csprojPath);
        var propertyGroup = csproj.Root?.Element("PropertyGroup");
        if (propertyGroup == null)
        {
            throw new MissionFailedException($"{csprojPath} has no PropertyGroup to turn the generators on in");
        }

        propertyGroup.Add(new XElement("UseFriendShapedGenerators", "true"));

        // No <?xml ?> line, so the file still looks like the one Godot wrote
        var writerSettings = new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true };
        using var writer = XmlWriter.Create(csprojPath, writerSettings);
        csproj.Save(writer);
    }

    private static async Task AddReference(ProgramDotnet dotnet, string pathToCsproj)
    {
        await dotnet.AddReferenceToCurrentProject(pathToCsproj);
        await dotnet.AddProjectToCurrentSolution(pathToCsproj);
    }

    private static async Task ApplyAssemblyToTemplateAndCopy(string fileName, string newAssemblyName)
    {
        var projectDirectory = new RealFileSystem(newAssemblyName);
        var templateFiles = ControlRoomConstants.WorkingDirectoryFiles.GetDirectory("Templates/Godot");
        var template = await templateFiles.ReadFileAsync($"{fileName}.template");
        await projectDirectory.WriteToFileAsync($"{fileName}", template.Replace("%ASSEMBLY_NAME%", newAssemblyName));
    }
}
