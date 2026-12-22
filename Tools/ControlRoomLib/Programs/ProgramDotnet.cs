using ControlRoomLib.Core;

namespace ControlRoomLib.Programs;

public class ProgramDotnet : ExternalProgram
{
    public ProgramDotnet(string? workingDirectory = null) : base("dotnet", workingDirectory)
    {
    }

    public async Task CreateNewSolution(string fileNameWithoutExtension)
    {
        await Run($"new sln --name {fileNameWithoutExtension}");
    }

    public async Task CreateNewSolution()
    {
        await Run("new sln");
    }
    
    public async Task CreateNewClassLib(DotnetVersion dotnetVersion)
    {
        await Run($"new classlib -f {dotnetVersion.FlagName}");
    }

    public async Task AddProjectToCurrentSolution(string pathToProject)
    {
        await Run($"sln add {pathToProject}");
    }

    public async Task New(string arg)
    {
        await Run($"new {arg}");
    }

    public async Task BuildProjectAtPath(string path)
    {
        await Run($"build {path}");
    }

    public async Task AddReferenceToCurrentProject(string referencePath)
    {
        await Run($"reference add {referencePath} --project .");
    }

    public async Task Pack(string csprojPath)
    {
        await Run($"pack {csprojPath}");
    }

    /// <summary>
    ///     Builds with an explicit configuration and MSBuild properties (-p:Key=Value). Arguments are passed individually,
    ///     so property values may contain spaces.
    /// </summary>
    public async Task BuildProjectAtPath(string path, string configuration, IReadOnlyDictionary<string, string> properties)
    {
        var args = new List<string> { "build", path, "-c", configuration };
        args.AddRange(properties.Select(property => $"-p:{property.Key}={property.Value}"));
        await Run(args.ToArray());
    }
}