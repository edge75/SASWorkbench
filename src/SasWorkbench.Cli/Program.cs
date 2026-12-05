using SasWorkbench.Cli;
using SasWorkbench.Core.Scripting;

if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
{
    Help.Print();
    return 0;
}

if (args[0] is "--version" or "-v")
{
    Console.WriteLine(Help.Version);
    return 0;
}

// A failure the poll thread survives still prints its stack on stderr, as it did when it ended the process.
System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.ConsoleTraceListener(useErrorStream: true));

CommandLine line = CommandLine.Parse(args);

try
{
    int exit = line.Command switch
    {
        "run" => RunCommand.Execute(line),
        "probe" => ProbeCommand.Execute(line),
        "catalogue" or "catalog" => CatalogueCommand.Execute(line),
        "egm" => EgmCommand.Execute(line),
        "qpm" => QpmCommand.Execute(line),
        "nvram" => NvramCommand.Execute(line),
        "find" => FindCommand.Execute(line),
        "explain" => ExplainCommand.Execute(line),
        "import" => ImportCommand.Execute(line),
        "sweep" => SweepCommand.Execute(line),
        "replay" => ReplayCommand.Execute(line),
        "transactions" => TransactionsCommand.Execute(line),
        "record" => RecordCommand.Execute(line),
        "events" => EventsCommand.Execute(line),
        "floor" => FloorCommand.Execute(line),
        "log" => LogCommand.Execute(line),
        _ => Unknown(line.Command),
    };

    IReadOnlyList<string> unrecognised = line.Unrecognised();
    if (unrecognised.Count > 0)
    {
        // Reported after the command has run rather than before, so the run still happens and the
        // operator is told plainly that a flag they typed did nothing.
        Console.Error.WriteLine();

        // A command that refused early never read its later options, so only names sasctl does not know are called unknown.
        IReadOnlyList<string> unread = exit == 2 ? unrecognised.Where(IsDocumented).ToList() : [];
        if (unread.Count > 0)
        {
            Console.Error.WriteLine(
                $"note: {Listed(unread)} {(unread.Count == 1 ? "was" : "were")} not read before 'sasctl {line.Command}' stopped at the error above.");
        }

        IReadOnlyList<string> unknown = unrecognised.Except(unread).ToList();
        if (unknown.Count == 0)
            return exit;

        foreach (string option in unknown)
            Console.Error.WriteLine($"warning: '--{option}' is not an option of 'sasctl {line.Command}'");
        Console.Error.WriteLine("Run 'sasctl --help' for what is available.");
        return exit == 0 ? 2 : exit;
    }

    return exit;
}
catch (ScriptParseException parse)
{
    Console.Error.WriteLine($"error: {parse.Message}");
    return 2;
}
catch (FileNotFoundException missing)
{
    Console.Error.WriteLine($"error: {missing.Message}");
    return 2;
}
catch (DirectoryNotFoundException missing)
{
    Console.Error.WriteLine($"error: {missing.Message}");
    return 2;
}

static bool IsDocumented(string option)
{
    var help = new StringWriter();
    Help.Print(help);
    return System.Text.RegularExpressions.Regex.IsMatch(
        help.ToString(), $@"--{System.Text.RegularExpressions.Regex.Escape(option)}(?![\w-])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}

static string Listed(IReadOnlyList<string> options)
{
    string[] quoted = options.Select(option => $"'--{option}'").ToArray();
    return quoted.Length == 1 ? quoted[0] : $"{string.Join(", ", quoted[..^1])} and {quoted[^1]}";
}

static int Unknown(string? command)
{
    Console.Error.WriteLine($"error: '{command}' is not a command.");
    Console.Error.WriteLine();
    Help.Print(Console.Error);
    return 2;
}
