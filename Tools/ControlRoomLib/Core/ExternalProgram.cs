using System.Diagnostics;
using System.Diagnostics.Contracts;
using System.Text;

namespace ControlRoomLib.Core;

public class ExternalProgram
{
    private readonly string _invokeString;
    public LogLevel LogLevel { get; set; }

    public ExternalProgram(string invokeString, string? workingDirectory, string? nickname = null)
    {
        _invokeString = invokeString;
        WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory;
        Nickname = nickname ?? invokeString;

        if (!Directory.Exists(WorkingDirectory))
        {
            Directory.CreateDirectory(WorkingDirectory);
        }
    }

    protected string WorkingDirectory { get; }

    public int MostRecentExitCode { get; private set; }

    /// <summary>
    ///     Extra environment variables for <see cref="Run" /> and <see cref="RunAndGetOutput" />, on top of ours.
    ///     <see cref="StartDetached" /> ignores them (Windows shell execute can't pass any).
    /// </summary>
    public Dictionary<string, string> EnvironmentVariables { get; } = new();

    private string Nickname { get; }

    [Pure]
    public async Task<string> RunAndGetOutput(params string[] args)
    {
        StringBuilder stringBuilder = new();
        await RunInternal(args, stringBuilder);
        return NormalizeCapturedOutput(stringBuilder.ToString());
    }

    public async Task Run(params string[] args)
    {
        await RunInternal(args, null);
    }

    /// <summary>
    ///     Starts the program and returns without waiting for it. The program gets no stdin, stdout or stderr from us
    ///     (they'd otherwise keep whoever ran ControlRoom waiting until the program exits), so anything it prints is
    ///     lost unless the program writes its own log file.
    /// </summary>
    public async Task StartDetached(params string[] args)
    {
        ProcessStartInfo processStartInfo;
        if (OperatingSystem.IsWindows())
        {
            // Shell execute doesn't hand our console handles to the new process
            processStartInfo = new ProcessStartInfo
            {
                FileName = _invokeString,
                UseShellExecute = true,
                WorkingDirectory = WorkingDirectory
            };

            foreach (var arg in args)
            {
                processStartInfo.ArgumentList.Add(arg);
            }
        }
        else
        {
            // Let a shell start it in the background with its output thrown away, so nothing is inherited
            processStartInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                WorkingDirectory = WorkingDirectory
            };

            processStartInfo.ArgumentList.Add("-c");
            processStartInfo.ArgumentList.Add("\"$0\" \"$@\" < /dev/null > /dev/null 2>&1 &");
            processStartInfo.ArgumentList.Add(_invokeString);
            foreach (var arg in args)
            {
                processStartInfo.ArgumentList.Add(arg);
            }
        }

        await OutPipe.LogRunCommand(
            $"🟦 Starting `{_invokeString} {string.Join(" ", args)}` at working directory {new DirectoryInfo(WorkingDirectory).FullName} (not waiting for it)",
            LogLevel);

        try
        {
            using var process = Process.Start(processStartInfo);
            if (process != null && !OperatingSystem.IsWindows())
            {
                // This is the shell, which exits as soon as the program is in the background
                await process.WaitForExitAsync();
            }
        }
        catch (Exception e)
        {
            throw new MissionFailedException($"Unable to start program {_invokeString} {string.Join(" ", args)}", e);
        }
    }

    private async Task RunInternal(string[] args, StringBuilder? stringBuilder)
    {
        var process = await BuildAndStartProcess(args);

        Task ReadToConsoleAndCapture(StreamReader reader)
        {
            var buffer = new char[1024];

            return Task.Run((Func<Task?>)(async () =>
            {
                int read;
                while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await OutPipe.WriteDirect(buffer, read, stringBuilder, LogLevel);
                }
            }));
        }

        await Task.WhenAll(
            ReadToConsoleAndCapture(process.StandardOutput),
            ReadToConsoleAndCapture(process.StandardError)
        );
        await process.WaitForExitAsync();
        MostRecentExitCode = process.ExitCode;
        if (MostRecentExitCode == 0)
        {
            await OutPipe.LogRunCommand($"🆗 {Nickname} finished", LogLevel);
        }
        else
        {
            await OutPipe.LogRunCommand(
                $"🔶 {Nickname} finished with nonzero exit code: {MostRecentExitCode}", LogLevel);
        }
    }

    private async Task<Process> BuildAndStartProcess(string[] args)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = _invokeString,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = WorkingDirectory
        };

        foreach (var (name, value) in EnvironmentVariables)
        {
            processStartInfo.Environment[name] = value;
        }

        if (args.Length == 1)
        {
            processStartInfo.Arguments = args[0];
        }
        else
        {
            foreach (var arg in args)
            {
                processStartInfo.ArgumentList.Add(arg);
            }
        }

        await OutPipe.LogRunCommand(
            $"🟦 Running `{_invokeString} {string.Join(" ", args)}` at working directory {new DirectoryInfo(WorkingDirectory).FullName}", LogLevel);

        var process = new Process
        {
            StartInfo = processStartInfo
        };

        try
        {
            process.Start();
        }
        catch (Exception e)
        {
            throw new MissionFailedException($"Unable to run program {_invokeString} {args}", e);
        }

        return process;
    }

    private static string NormalizeCapturedOutput(string raw)
    {
        // Split by real newlines for structure
        var lines = raw.Replace("\r", "\n").Split('\n');

        var cleaned = new StringBuilder();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            cleaned.AppendLine(line);
        }

        return cleaned.ToString().Trim();
    }

    public bool WasSuccessful()
    {
        return MostRecentExitCode == 0;
    }
}