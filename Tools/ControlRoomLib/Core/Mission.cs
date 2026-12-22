using SecretPlanCore.ArgumentParsing;

namespace ControlRoomLib.Core;

public abstract class Mission
{
    /// <summary>
    ///     Everything after this token is handed to <see cref="PassThroughArgs" /> untouched.
    /// </summary>
    public const string PassThroughSeparator = "--";

    protected Mission(List<string> rawArgs, MissionVariables missionVariables)
    {
        var separatorIndex = rawArgs.IndexOf(PassThroughSeparator);
        var missionArgs = separatorIndex == -1 ? rawArgs : rawArgs.Take(separatorIndex).ToList();
        PassThroughArgs = separatorIndex == -1 ? [] : rawArgs.Skip(separatorIndex + 1).ToList();

        var positionalArgs = new List<string>();
        foreach (var token in missionArgs)
        {
            if (!token.StartsWith("--"))
            {
                positionalArgs.Add(token);
            }
        }

        MissionArgs = missionArgs;
        PositionalArgs = new PositionalArgumentList(positionalArgs);
        MissionVariables = ArgumentBundle.Apply(missionVariables with { }, missionArgs);
    }

    public MissionVariables MissionVariables { get; set; }

    /// <summary>
    ///     The mission's own args: everything before the first bare `--`.
    /// </summary>
    public List<string> MissionArgs { get; set; }

    /// <summary>
    ///     Everything after the first bare `--`, verbatim (including any later `--`). These are neither positional args
    ///     nor mission variables; a mission can forward them to a program it runs.
    /// </summary>
    public List<string> PassThroughArgs { get; }

    protected PositionalArgumentList PositionalArgs { get; }

    public abstract Task Run();
}
