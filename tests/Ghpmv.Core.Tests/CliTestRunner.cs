using System.Diagnostics;

namespace Ghpmv.Core.Tests;

internal static class CliTestRunner
{
    internal static async Task<(int ExitCode, string Output, string Error)> RunCliAsync(
        string directory,
        IEnumerable<string> arguments,
        bool clearTokens = false)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (clearTokens)
        {
            startInfo.Environment.Remove("GITHUB_TOKEN");
            startInfo.Environment.Remove("GHPMV_TOKEN");
        }

        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ghpmv.dll"));
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start CLI.");
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await output, await error);
    }
}
