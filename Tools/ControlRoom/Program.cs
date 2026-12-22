using ControlRoom.Missions;
using ControlRoomLib.Core;
using SecretPlanCore.ArgumentParsing;
using SecretPlanCore.Core;


// -------------------------------------------------------------- //
Platform.Startup();

if (await ControlRoomConstants.CheckLocalIsLatest())
{
    var remainingArgs = new List<string>();
    remainingArgs.AddRange(args);

    // Args after a bare `--` aren't mission variables, see Mission.PassThroughArgs
    var ownArgs = remainingArgs.TakeWhile(arg => arg != Mission.PassThroughSeparator).ToList();
    var missionVariables = ArgumentBundle.Apply(Platform.SerializedState.MissionVariables with { }, ownArgs);
    var gameDirectory = missionVariables.GameDirectory;
    if (gameDirectory != null)
    {
        await Platform.BuildAndLoadDataAssembly(gameDirectory);
    }

    if (!remainingArgs.IsValidIndex(0))
    {
        await Platform.AttemptToRunMissionWithArgs([nameof(Repl)]);
    }
    else
    {
        await Platform.AttemptToRunMissionWithArgs(remainingArgs);
    }
}

Platform.Shutdown();

// -------------------------------------------------------------- //