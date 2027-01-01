using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;

namespace RefTrace.Cli;

internal static class CliHelp
{
    // Whoever reads the overview has a question and looks for its command, so it goes by questions: the packages of a
    // project, one package or DLL, the code, a running program, ref itself.
    internal static readonly (string Command, string Question)[] Questions =
    [
        ("why", "Why is a package here, and who brings it in?"),
        ("packages", "Which packages and versions does a project use?"),
        ("outdated", "Which packages, tools and SDKs have a newer version?"),
        ("unused", "Which packages can go?"),
        ("check", "Fail when a forbidden package is there."),
        ("review", "What would each update change?"),
        ("api", "Which API does a package have, or what changed in it?"),
        ("diff", "What changed between two builds, packages or folders?"),
        ("assembly", "What is in this DLL?"),
        ("effects", "Which methods touch the clock, files or statics?"),
        ("shapes", "Which methods are dead, which DI wiring is a trap?"),
        ("layers", "Do namespaces reach where they must not?"),
        ("reflection", "Which calls need reflection or dynamic code?"),
        ("aot", "Does it work as Native AOT?"),
        ("warnings", "Which warnings do the build and Rider report?"),
        ("suppressions", "Which suppressions can go?"),
        ("cleanup", "Format the files you name the way Rider does."),
        ("sdk", "Which SDK does a folder use, and why?"),
        ("processes", "Which .NET programs are running?"),
        ("runtime", "Which DLLs has one of them loaded, and from where?"),
        ("assets", "The packages and referenced projects as one list."),
        ("update", "Update ref itself."),
        ("version", "Which version of ref is this?"),
        ("help", "How is a command used?")
    ];

    internal static void Configure(RootCommand root, Option<bool> json, TextWriter output, TextWriter error)
    {
        var details = new HelpAction { MaxWidth = 88 };
        root.Options.OfType<HelpOption>().Single().Action = new InformationalAction(parse =>
        {
            if (!ReferenceEquals(parse.CommandResult.Command, root)) return details.Invoke(parse);
            WriteOverview(root, output);
            return 0;
        });
        var help = new Command("help", "Show command help.");
        var path = new Argument<string[]>("command") { Arity = ArgumentArity.ZeroOrMore };
        help.Arguments.Add(path);
        help.Action = new InformationalAction(parse =>
        {
            Command command = root;
            foreach (var name in parse.GetValue(path) ?? [])
            {
                var child = command.Subcommands.FirstOrDefault(candidate => candidate.Name == name || candidate.Aliases.Contains(name));
                if (child is null)
                {
                    var message = $"Unknown command '{name}'. Use 'ref help'.";
                    if (parse.GetValue(json))
                        return CliApplication.Error(message, json: true, output, error);
                    error.WriteLine(message);
                    return 2;
                }
                command = child;
            }
            if (ReferenceEquals(command, root)) { WriteOverview(root, output); return 0; }
            return command.Parse(["--help"]).Invoke(new InvocationConfiguration
            {
                Output = output, Error = error, EnableDefaultExceptionHandler = false
            });
        });
        root.Subcommands.Add(help);
        // System.CommandLine's --version prints the informational version of the entry assembly: the package
        // version and the commit. The command runs that option, as help runs --help.
        var version = new Command("version", "Show the version and the commit it was built from.");
        version.SetAction(parse => root.Parse(["--version"]).Invoke(parse.InvocationConfiguration));
        root.Subcommands.Add(version);
    }

    private static void WriteOverview(RootCommand root, TextWriter output)
    {
        output.WriteLine("ref — answers questions about .NET packages, DLLs and builds");
        output.WriteLine("Usage: ref <command> [options]");
        output.WriteLine();
        // A command without a question comes last, with the first line of its description.
        var questions = Questions.ToDictionary(static item => item.Command, static item => item.Question, StringComparer.Ordinal);
        // `versions` reads a saved NuGet index for scripts. To hide it would leave `ref help versions` empty.
        var rows = root.Subcommands.Where(static command => command.Name != "versions")
            .OrderBy(command => Array.FindIndex(Questions, item => item.Command == command.Name) is var place && place < 0 ? int.MaxValue : place)
            .Select(command => (Label: string.Join(' ', command.Arguments.Select(ArgumentLabel).Prepend(command.Name)),
                Description: questions.GetValueOrDefault(command.Name) ?? (command.Description ?? "").Split('\n')[0].TrimEnd())).ToArray();
        var width = rows.Max(item => item.Label.Length) + 2;
        foreach (var item in rows) output.WriteLine("  " + item.Label.PadRight(width) + item.Description);
        output.WriteLine();
        output.WriteLine("Options: --json  --plain  --version  --update");
        output.WriteLine("Details: ref help <command>");
    }

    private static string ArgumentLabel(Argument argument)
    {
        var label = "<" + argument.Name + ">" + (argument.Arity.MaximumNumberOfValues > 1 ? "..." : "");
        return argument.Arity.MinimumNumberOfValues == 0 ? "[" + label + "]" : label;
    }

    private sealed class InformationalAction(Func<ParseResult, int> invoke) : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;
        public override int Invoke(ParseResult parseResult) => invoke(parseResult);
    }
}
