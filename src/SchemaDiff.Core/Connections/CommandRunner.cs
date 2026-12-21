using System.ComponentModel;
using System.Diagnostics;

namespace SchemaDiff.Core.Connections;

/// <summary>Exit code and output of a finished command.</summary>
public sealed record CommandResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>A command that could not be started or did not finish in time.</summary>
    public static CommandResult NotRun(string reason) => new(-1, string.Empty, reason);
}

/// <summary>
/// Runs a command line tool. The secret stores of macOS and Linux are reached through their
/// command line tools, and tests replace this with a fake so they run on every platform.
/// </summary>
public interface ICommandRunner
{
    /// <summary>
    /// Runs the tool with the given arguments and writes <paramref name="input"/> to its standard
    /// input. A secret is always passed as input, never as an argument, because the arguments of a
    /// process are visible to every user of the machine.
    /// </summary>
    CommandResult Run(string fileName, IReadOnlyList<string> arguments, string? input = null);
}

public sealed class ProcessCommandRunner(TimeSpan? timeout = null) : ICommandRunner
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(15);

    public CommandResult Run(string fileName, IReadOnlyList<string> arguments, string? input = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start);
            if (process is null) return CommandResult.NotRun($"{fileName} could not be started.");

            // Both streams are read in the background, otherwise a full pipe blocks the tool.
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();

            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();

            if (!process.WaitForExit(_timeout))
            {
                process.Kill(entireProcessTree: true);
                return CommandResult.NotRun($"{fileName} did not finish within {_timeout.TotalSeconds:0} seconds.");
            }

            return new CommandResult(process.ExitCode, output.Result, error.Result);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return CommandResult.NotRun(ex.Message);
        }
    }

    /// <summary>True when the tool exists, either at the given path or in a folder of PATH.</summary>
    public static bool ToolExists(string fileName)
    {
        if (Path.IsPathRooted(fileName)) return File.Exists(fileName);

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, fileName)));
    }
}
