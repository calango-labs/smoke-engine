using Smoke.Cli.Models;
using System.CommandLine;
using System.Globalization;

namespace Smoke.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Keep messages and reports identical on every machine.
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        var root = new RootCommand("Smoke Engine command line. Exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input and 3 for operational failures.")
        {
            NewCommand.Create(),
            WorldCommand.Create(),
            ModelCommand.CreateModel(),
            ModelCommand.CreateCharacter(),
            ModelCommand.CreateAnimation(),
            CaptureCommand.Create(),
            ShaderCommand.Create()
        };

        try
        {
            var parsed = root.Parse(args);
            if (parsed.Errors.Count > 0)
            {
                foreach (var error in parsed.Errors)
                    Console.Error.WriteLine(error.Message);
                Console.Error.WriteLine("Run with --help to list the commands and options.");
                return ExitCodes.InvalidArgumentsOrInput;
            }
            return await parsed.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Operation cancelled.");
            return ExitCodes.OperationalFailure;
        }
        catch (Exception ex)
        {
            var exitCode = ExitCodes.For(ex);
            Console.Error.WriteLine($"{(exitCode == ExitCodes.OperationalFailure ? "Error" : "Input/argument error")}: {ex.Message}");
            return exitCode;
        }
    }
}
