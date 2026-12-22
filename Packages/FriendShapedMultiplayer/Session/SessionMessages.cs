using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Session;

// Core's reserved id range is 0-999; session messages use 1-99.

/// <summary>
///     One player in the session, as everyone sees them.
/// </summary>
[NetSerializable]
public partial struct RosterEntry
{
    public PeerId Peer;
    public PlatformUserId User;
    public string DisplayName;

    public override string ToString()
    {
        return $"{DisplayName} ({Peer}, {User})";
    }
}

/// <summary>
///     The first thing a client sends after connecting.
/// </summary>
[NetMessage(1)]
internal partial struct HelloMessage
{
    public int ProtocolVersion;

    [NetMaxLength(64)]
    public string BuildId;

    public PlatformUserId User;

    [NetMaxLength(NetSession.MaxDisplayNameLength)]
    public string DisplayName;
}

/// <summary>
///     The host accepted a <see cref="HelloMessage" />: here is who you are and who else is here.
/// </summary>
[NetMessage(2, From = MessageAuthority.HostOnly)]
internal partial struct WelcomeMessage
{
    public PeerId YourPeer;
    public List<RosterEntry> Roster;
    public double HostTime;
}

/// <summary>
///     The host is removing you (rejected handshake, kick, ban). Sent just before the host disconnects you, so the
///     reason and message survive transports that can't attach them to the disconnect itself.
/// </summary>
[NetMessage(3, From = MessageAuthority.HostOnly)]
internal partial struct SessionEndedMessage
{
    public DisconnectReason Reason;

    [NetMaxLength(NetSession.MaxEndMessageLength)]
    public string Message;
}

[NetMessage(4, From = MessageAuthority.HostOnly)]
internal partial struct PeerJoinedMessage
{
    public RosterEntry Entry;
}

[NetMessage(5, From = MessageAuthority.HostOnly)]
internal partial struct PeerLeftMessage
{
    public PeerId Peer;
    public DisconnectReason Reason;
}

[NetMessage(6, Delivery = Delivery.Unreliable)]
internal partial struct PingMessage
{
    public double SentAt;
}

[NetMessage(7, Delivery = Delivery.Unreliable)]
internal partial struct PongMessage
{
    public double EchoSentAt;

    /// <summary>
    ///     The responder's session clock when it answered. Clients use the host's to sync their clocks.
    /// </summary>
    public double ResponderTime;
}

/// <summary>
///     A client asking the host to post a chat message. The host decides whether it goes out.
/// </summary>
[NetMessage(10)]
internal partial struct ChatRequestMessage
{
    [NetMaxLength(NetSession.MaxChatLength)]
    public string Text;
}

[NetMessage(11, From = MessageAuthority.HostOnly)]
internal partial struct ChatBroadcastMessage
{
    public PeerId From;
    public string Text;
}
