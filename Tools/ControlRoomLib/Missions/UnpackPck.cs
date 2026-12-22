using ControlRoomLib.Core;
using ControlRoomLib.Workshop;

namespace ControlRoomLib.Missions;

public class UnpackPck : Mission
{
    public UnpackPck(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public static string RootPath => Path.GetFullPath(Path.Join(Environment.CurrentDirectory, "Local"));

    public override async Task Run()
    {
        var pckPath = PositionalArgs.Get(0, "Path").ParseAsString();
        var pckFilename = new FileInfo(pckPath).Name + "_" + DateTime.Now.ToFileTime();
        var result = PckReader.Extract(pckPath, Path.Join(RootPath, pckFilename));

        foreach (var item in result)
        {
            await OutPipe.LogMessage(item.Path);
        }
    }
}