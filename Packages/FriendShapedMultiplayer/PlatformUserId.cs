using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer;

/// <summary>
///     Sent over the wire as a byte, so only ever append new values.
/// </summary>
public enum Platform : byte
{
    Unknown,

    /// <summary>
    ///     Direct IP connection. Ids are made up by the game, so they prove nothing about who someone is.
    /// </summary>
    Direct,
    Steam,
    Epic
}

/// <summary>
///     Who a player is, as their platform knows them (a Steam id, an Epic account id, ...). Unlike
///     <see cref="PeerId" /> it's the same every session, so bans, mutes and saved settings are keyed on it.
/// </summary>
[NetSerializable]
public readonly partial record struct PlatformUserId(Platform Platform, ulong Id)
{
    public override string ToString()
    {
        return $"{Platform}:{Id}";
    }
}

/// <summary>
///     The local player, as the session introduces them to the host.
/// </summary>
/// <param name="User">Platform identity.</param>
/// <param name="DisplayName">Name shown to other players. The host trims it and may make it unique.</param>
public sealed record LocalIdentity(PlatformUserId User, string DisplayName);
