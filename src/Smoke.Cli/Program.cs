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

        var root = new RootCommand("Smoke Engine command line. Exits with 0 on success, 1 when the input does not pass, 2 for invalid arguments or input, 3 for operational failures and 4 for valid input that the engine does not support.")
        {
            NewCommand.Create(),
            UpdateCommand.Create(),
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
            var kind = exitCode switch
            {
                ExitCodes.Unsupported => "Unsupported input",
                ExitCodes.InvalidArgumentsOrInput => "Input/argument error",
                _ => "Error"
            };
            Console.Error.WriteLine($"{kind}: {ex.Message}");
            return exitCode;
        }
    }
}
