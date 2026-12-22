using ControlRoomLib.Core;
using ControlRoomLib.Workshop;
using JetBrains.Annotations;

namespace ControlRoomLib.Missions;

/// <summary>
///     Lifts a workshop upload ban made by banworkshopitem --ban-user. Doesn't unban any items.
///     Usage: unbanworkshopuser &lt;steamid&gt; --gameDirectory=BirdGame
/// </summary>
[UsedImplicitly]
public class UnbanWorkshopUser : Mission
{
    public UnbanWorkshopUser(List<string> rawArgs, MissionVariables missionVariables) : base(rawArgs, missionVariables)
    {
    }

    public override async Task Run()
    {
        var steamId = PositionalArgs.Get(0, "SteamID").ParseAsULong();
        var appId = WorkshopStorage.GetAppId(MissionVariables);
        var api = new SteamPublisherApi(WorkshopStorage.GetPublisherKey(), appId);

        var result = await api.SetUserUgcBan(steamId, 0, null);
        if (!result.Success)
        {
            throw new MissionFailedException($"Steam refused the unban ({result})");
        }

        await OutPipe.LogMessage($"Lifted the workshop ban on {WorkshopStorage.ProfileLink(steamId)}");
    }
}
