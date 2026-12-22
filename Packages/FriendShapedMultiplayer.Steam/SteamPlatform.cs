using System.Globalization;
using FriendShapedMultiplayer.Platforms;
using FriendShapedMultiplayer.Transport;
using Steamworks;

namespace FriendShapedMultiplayer.Steam;

public sealed record SteamPlatformOptions
{
    /// <summary>
    ///     Call <c>SteamAPI.InitEx</c> on creation and <c>SteamAPI.Shutdown</c> on dispose. Turn off if the game already
    ///     manages Steam's lifetime itself.
    /// </summary>
    public bool InitializeSteam { get; init; } = true;

    /// <summary>
    ///     Tags this game's lobbies, and public searches only find lobbies with the same tag. Must be set per game when
    ///     sharing an app id (e.g. 480 for testing).
    /// </summary>
    public string GameKey { get; init; } = "FriendShapedMultiplayer";

    /// <summary>
    ///     The process's command line, to find <c>+connect_lobby &lt;id&gt;</c> when Steam launches the game from an
    ///     invite. In Godot, pass <c>OS.GetCmdlineArgs()</c> and <c>OS.GetCmdlineUserArgs()</c> together: Steam doesn't
    ///     put "--" in front of it, so Godot doesn't count it as a user argument.
    /// </summary>
    public IReadOnlyList<string> CommandLineArgs { get; init; } = Array.Empty<string>();

    public SteamTransportOptions Transport { get; init; } = new();
}

/// <summary>
///     <see cref="IPlatform" /> for Steam: the signed-in Steam user, persona names, avatars, Steam lobbies and a
///     transport over Steam's relays.
/// </summary>
public sealed class SteamPlatform : IPlatform
{
    private readonly Dictionary<(ulong SteamId, AvatarSize Size), (int Handle, AvatarImage Image)> _avatars = new();

    // Held in fields, or they get garbage collected and stop firing
    private readonly Callback<AvatarImageLoaded_t> _avatarLoadedCallback;
    private readonly Callback<PersonaStateChange_t> _personaChangedCallback;

    private readonly SteamLobbyService _lobbies;
    private readonly SteamPlatformOptions _options;
    private bool _isDisposed;

    private SteamPlatform(SteamPlatformOptions options)
    {
        _options = options;
        var steamId = SteamUser.GetSteamID().m_SteamID;
        LocalUser = new LocalIdentity(new PlatformUserId(Platform.Steam, steamId), SteamFriends.GetPersonaName());
        _lobbies = new SteamLobbyService(options.GameKey, FindLaunchLobby(options.CommandLineArgs));
        _personaChangedCallback = Callback<PersonaStateChange_t>.Create(OnPersonaChanged);
        _avatarLoadedCallback = Callback<AvatarImageLoaded_t>.Create(OnAvatarLoaded);
    }

    public Platform Kind => Platform.Steam;

    public LocalIdentity LocalUser { get; }

    public ILobbyService Lobbies => _lobbies;

    public event UserInfoChangedHandler? UserInfoChanged;

    /// <summary>
    ///     Starts Steam (unless <see cref="SteamPlatformOptions.InitializeSteam" /> is off) and creates the platform.
    ///     Fails when the Steam client isn't running or the app id isn't known (no steam_appid.txt in a dev build).
    /// </summary>
    /// <param name="options">Lobby tag, launch arguments and transport settings.</param>
    /// <param name="platform">The platform on success.</param>
    /// <param name="error">Why it failed, for showing to the player.</param>
    public static bool TryCreate(SteamPlatformOptions options, out SteamPlatform? platform, out string? error)
    {
        platform = null;
        if (options.InitializeSteam)
        {
            var result = SteamAPI.InitEx(out var message);
            if (result != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
            {
                error = string.IsNullOrEmpty(message) ? result.ToString() : message;
                return false;
            }
        }

        platform = new SteamPlatform(options);
        error = null;
        return true;
    }

    public string GetDisplayName(PlatformUserId user)
    {
        if (user == LocalUser.User)
        {
            return SteamFriends.GetPersonaName();
        }

        var steamId = new CSteamID(user.Id);
        var name = SteamFriends.GetFriendPersonaName(steamId);
        if (string.IsNullOrEmpty(name) || name == "[unknown]")
        {
            // Strangers' names aren't known until asked for; PersonaStateChange_t says when they arrive
            SteamFriends.RequestUserInformation(steamId, true);
            return user.Id.ToString(CultureInfo.InvariantCulture);
        }

        return name;
    }

    public AvatarImage? GetAvatar(PlatformUserId user, AvatarSize size)
    {
        var steamId = new CSteamID(user.Id);
        var handle = size switch
        {
            AvatarSize.Small => SteamFriends.GetSmallFriendAvatar(steamId),
            AvatarSize.Medium => SteamFriends.GetMediumFriendAvatar(steamId),
            _ => SteamFriends.GetLargeFriendAvatar(steamId)
        };

        // 0: no avatar. -1: downloading; AvatarImageLoaded_t follows.
        if (handle <= 0)
        {
            if (handle == 0 && string.IsNullOrEmpty(SteamFriends.GetFriendPersonaName(steamId)))
            {
                SteamFriends.RequestUserInformation(steamId, false);
            }

            return null;
        }

        var key = (user.Id, size);
        if (_avatars.TryGetValue(key, out var cached) && cached.Handle == handle)
        {
            return cached.Image;
        }

        if (!SteamUtils.GetImageSize(handle, out var width, out var height) || width == 0 || height == 0)
        {
            return null;
        }

        var rgba = new byte[width * height * 4];
        if (!SteamUtils.GetImageRGBA(handle, rgba, rgba.Length))
        {
            return null;
        }

        var image = new AvatarImage((int)width, (int)height, rgba);
        _avatars[key] = (handle, image);
        return image;
    }

    public ITransport CreateTransport()
    {
        return new SteamTransport(_options.Transport);
    }

    public ConnectTarget GetConnectTarget(PlatformUserId host)
    {
        return new SteamTarget(host.Id);
    }

    /// <summary>
    ///     Runs Steam's callbacks. Call once per frame, before polling sessions.
    /// </summary>
    public void Poll()
    {
        SteamAPI.RunCallbacks();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _lobbies.Dispose();
        _personaChangedCallback.Dispose();
        _avatarLoadedCallback.Dispose();
        if (_options.InitializeSteam)
        {
            SteamAPI.Shutdown();
        }
    }

    private static LobbyId? FindLaunchLobby(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == "+connect_lobby" &&
                ulong.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0)
            {
                return new LobbyId(id);
            }
        }

        return null;
    }

    private void OnPersonaChanged(PersonaStateChange_t change)
    {
        UserInfoChanged?.Invoke(new PlatformUserId(Platform.Steam, change.m_ulSteamID));
    }

    private void OnAvatarLoaded(AvatarImageLoaded_t loaded)
    {
        UserInfoChanged?.Invoke(new PlatformUserId(Platform.Steam, loaded.m_steamID.m_SteamID));
    }
}
