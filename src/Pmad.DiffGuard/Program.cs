using System.CommandLine;
using Pmad.DiffGuard.Cli;

namespace Pmad.DiffGuard;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var rootCommand = CommandLineConfiguration.CreateRootCommand();
        return await rootCommand.Parse(args).InvokeAsync();
    }
}

