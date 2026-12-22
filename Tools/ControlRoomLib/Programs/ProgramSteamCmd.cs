using System.Text;
using System.Text.RegularExpressions;
using ControlRoomLib.BaseMissions;
using ControlRoomLib.Core;

namespace ControlRoomLib.Programs;

public class ProgramSteamCmd : ExternalProgramFromShortcut
{
    public ProgramSteamCmd() : base("steamcmd", null,
        "- Install Steamworks SDK: https://partner.steamgames.com/downloads/list" +
        $"\n- Add SteamCmd shortcut (hint: {ControlRoomConstants.GenerateMissionCommand<Shortcut>("add steamcmd C:/Path/To/SteamCmd.exe")})")
    {
    }

    public async Task Login()
    {
        await Run($"+login {Platform.Shortcut("steam_username")} +quit");
    }

    public async Task RunAppBuild(string pathToVdf)
    {
        await Run($"+login {Platform.Shortcut("steam_username")} +run_app_build {pathToVdf} +quit");
    }

    /// <summary>
    ///     Downloads several workshop items in one steamcmd session and reports where each successful one landed.
    ///     Items missing from the result failed (steamcmd times out on some large items; a later run retries them).
    /// </summary>
    /// <param name="appId">App the items belong to.</param>
    /// <param name="publishedFileIds">Items to download.</param>
    /// <param name="installDirectory">Absolute path passed to +force_install_dir.</param>
    public async Task<Dictionary<ulong, string>> DownloadWorkshopItems(uint appId, IEnumerable<ulong> publishedFileIds,
        string installDirectory)
    {
        var arguments = new StringBuilder();
        arguments.Append($"+force_install_dir {WrapInQuotes(installDirectory)} ");
        arguments.Append($"+login {Platform.Shortcut("steam_username")} ");
        foreach (var id in publishedFileIds)
        {
            arguments.Append($"+workshop_download_item {appId} {id} ");
        }

        arguments.Append("+quit");

        var output = await RunAndGetOutput(arguments.ToString());

        var result = new Dictionary<ulong, string>();
        foreach (Match match in Regex.Matches(output, "Success\\. Downloaded item (\\d+) to \"([^\"]+)\""))
        {
            result[ulong.Parse(match.Groups[1].Value)] = match.Groups[2].Value;
        }

        if (result.Count == 0 && (output.Contains("Login Failure", StringComparison.OrdinalIgnoreCase) ||
                                  !output.Contains("Waiting for user info...OK", StringComparison.Ordinal)))
        {
            throw new MissionFailedException(
                "steamcmd doesn't seem to have logged in. Run steamcmd by hand once (`+login <steam_username>`) so it caches your credentials and Steam Guard, then try again.");
        }

        return result;
    }

    /// <summary>
    ///     Generates a single app build containing every given depot, so Steam produces one BuildID with all of them.
    /// </summary>
    public static string GenerateBuildVdf(long appId, IEnumerable<SteamDepotUpload> depots, string description)
    {
        var depotsTable = new VdfValueTable();
        foreach (var depot in depots)
        {
            var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, depot.ContentPath.FullName);
            
            depotsTable.AddKeyValuePair(depot.DepotId.ToString(), new VdfValueTable
            {
                Content =
                {
                    {
                        "FileMapping",
                        new VdfValueTable
                        {
                            Content =
                            {
                                { "LocalPath", Path.Join(relativePath, "*") },
                                { "DepotPath", depot.InstallPath ?? "." },
                                { "recursive", "1" }
                            }
                        }
                    }
                }
            });
        }

        var table = new VdfRoot("AppBuild")
        {
            Content =
            {
                // shouldn't technically matter because all of the other paths are absolute
                { "ContentRoot", Environment.CurrentDirectory },
                { "AppID", appId.ToString() },
                { "Desc", description },
                { "SetLive", ControlRoomConstants.TestInternalSteamBranch },
                { "BuildOutput", "../steamcmd_output" },
                { "Depots", depotsTable }
            }
        };
        return table.Generate();
    }

    private static string WrapInQuotes(string text)
    {
        return $"\"{text}\"";
    }

    public abstract class VdfValue
    {
        public static implicit operator VdfValue(string str)
        {
            return new VdfValueString(str);
        }
    }

    public class VdfValueString : VdfValue
    {
        public VdfValueString(string data)
        {
            Data = data;
        }

        public string Data { get; }
    }

    /// <summary>
    ///     Functionally the same as VdfTable, but it already knows its root name so you can call Generate parameterless.
    /// </summary>
    public class VdfRoot : VdfValueTable
    {
        private readonly string _rootName;

        public VdfRoot(string rootName)
        {
            _rootName = rootName;
        }

        public string Generate()
        {
            return Generate(_rootName, 0);
        }
    }

    public class VdfValueTable : VdfValue
    {
        public Dictionary<string, VdfValue> Content { get; } = new();

        protected string Generate(string rootName, int currentIndent)
        {
            var stringBuilder = new StringBuilder();
            IndentThenNewLine(WrapInQuotes(rootName));
            IndentThenNewLine("{");
            foreach (var (key, value) in Content)
            {
                if (value is VdfValueString vdfString)
                {
                    AppendIndent(currentIndent + 1);
                    stringBuilder.Append(WrapInQuotes(key));
                    stringBuilder.Append("   ");
                    stringBuilder.Append(WrapInQuotes(vdfString.Data));
                    stringBuilder.AppendLine();
                }

                if (value is VdfValueTable table)
                {
                    stringBuilder.Append(table.Generate(key, currentIndent + 1));
                }
            }

            IndentThenNewLine("}");

            return stringBuilder.ToString();

            void AppendIndent(int givenIndent)
            {
                for (var i = 0; i < givenIndent * 2; i++)
                {
                    stringBuilder.Append(' ');
                }
            }

            void IndentThenNewLine(string text)
            {
                AppendIndent(currentIndent);
                stringBuilder.AppendLine(text);
            }
        }

        public void AddKeyValuePair(string key, VdfValue value)
        {
            Content.Add(key, value);
        }
    }
}