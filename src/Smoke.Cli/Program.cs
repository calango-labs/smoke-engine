using Smoke.Cli.Models;
using System.CommandLine;
using System.Globalization;
using System.Text.Json;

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
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException or NotSupportedException or JsonException)
        {
            Console.Error.WriteLine($"Input/argument error: {ex.Message}");
            return ExitCodes.InvalidArgumentsOrInput;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Operation cancelled.");
            return ExitCodes.OperationalFailure;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return ExitCodes.OperationalFailure;
        }
    }
}
