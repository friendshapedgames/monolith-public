using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Platforms;

public enum AvatarSize
{
    /// <summary>
    ///     32x32 on Steam.
    /// </summary>
    Small,

    /// <summary>
    ///     64x64 on Steam.
    /// </summary>
    Medium,

    /// <summary>
    ///     184x184 on Steam.
    /// </summary>
    Large
}

/// <summary>
///     Raw pixels, 4 bytes per pixel (RGBA), rows top to bottom. In Godot:
///     <c>Image.CreateFromData(Width, Height, false, Image.Format.Rgba8, Rgba)</c>.
/// </summary>
public sealed record AvatarImage(int Width, int Height, byte[] Rgba);

public delegate void UserInfoChangedHandler(PlatformUserId user);

/// <summary>
///     Everything platform-specific: who the local player is, names and avatars, lobbies, and the transport that
///     carries the session. Games pick one at startup and code against this.
/// </summary>
/// <remarks>
///     Not thread-safe. Call <see cref="Poll" /> once per frame; platform callbacks, lobby events and completed lobby
///     tasks all happen inside it.
/// </remarks>
public interface IPlatform : IDisposable
{
    Platform Kind { get; }

    LocalIdentity LocalUser { get; }

    ILobbyService Lobbies { get; }

    /// <summary>
    ///     The user's current name on the platform. May be a placeholder until the platform has fetched it;
    ///     <see cref="UserInfoChanged" /> fires when it arrives.
    /// </summary>
    string GetDisplayName(PlatformUserId user);

    /// <summary>
    ///     Null if the user has no avatar or it's still downloading; <see cref="UserInfoChanged" /> fires when it
    ///     arrives.
    /// </summary>
    /// <param name="user">Whose avatar.</param>
    /// <param name="size">Which resolution.</param>
    AvatarImage? GetAvatar(PlatformUserId user, AvatarSize size);

    /// <summary>
    ///     A new transport for one session. Each host or join attempt gets its own.
    /// </summary>
    ITransport CreateTransport();

    /// <summary>
    ///     How a transport from <see cref="CreateTransport" /> reaches a host who is this user.
    /// </summary>
    ConnectTarget GetConnectTarget(PlatformUserId host);

    void Poll();

    /// <summary>
    ///     A user's name or avatar changed or finished loading.
    /// </summary>
    event UserInfoChangedHandler? UserInfoChanged;
}
