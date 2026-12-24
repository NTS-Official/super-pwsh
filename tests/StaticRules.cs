using System.Text.Json;
using System.Text.Json.Serialization;
using static SuperPwsh.Tests.Phase1A;

namespace SuperPwsh.Tests;

public static class StaticRules
{
    private sealed record Example(string Line, string Expected);

    public static string[] Replay(string examplesPath)
    {
        var options = new EditorOptions { BuiltInSpecs = ["*"], HistoryCompletion = false, HistoryMode = HistoryMode.Disabled };
        var registry = new SpecRegistry();
        var history = new HistoryStore(options: options);
        var completion = new FastCompletion(history, options, registry.Snapshot(options));

        var serializer = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var examples = new[] { examplesPath, Path.Join(Path.GetDirectoryName(examplesPath), "AgentExamples.json"),
            Path.Join(Path.GetDirectoryName(examplesPath), "MobileExamples.json") }
            .SelectMany(path => JsonSerializer.Deserialize<Example[]>(File.ReadAllText(path), serializer)
                ?? throw new InvalidDataException($"Missing static completion examples in {path}.")).ToArray();

        Check(SpecRegistry.BuiltIns.Count >= 70, "Expected original and mobile/agent built-ins");
        var covered = examples.Select(example => example.Line.Split(' ', 2)[0].ToLowerInvariant())
            .Select(command => Path.GetExtension(command) is ".exe" or ".cmd" or ".ps1" or ".bat" ? command[..^4] : command)
            .ToHashSet(StringComparer.Ordinal);
        Check(SpecRegistry.BuiltIns.Keys.All(covered.Contains), "A built-in tool is missing its static completion example");

        foreach (var example in examples)
        {
            var result = completion.Complete(new(example.Line, example.Line.Length, 1), out _);
            Check(result.Items.Any(item => item.ListItemText == example.Expected),
                $"Expected '{example.Expected}' for '{example.Line}', got {string.Join(", ", result.Items.Select(item => item.ListItemText))}");
        }

        CompletionSnapshot Complete(string line) => completion.Complete(new(line, line.Length, 2), out _);
        Check(Complete("sc query ").Items.Count == 0 && Complete("sc.exe qu").Items.Any(item => item.ListItemText == "query"), "sc.exe rules claimed an alias");
        Check(Complete("python -m pip install --").Items.Any(item => item.ListItemText == "--upgrade"), "Python module scope was not selected");
        Check(Complete("docker compose up --").Items.Any(item => item.ListItemText == "--detach"), "Nested command scope was not selected");
        ReplayGrammar();
        return [$"Static coverage for {SpecRegistry.BuiltIns.Count} tools with {examples.Length} examples",
            "Static syntax, saved command aliases, inherited options and precise edit ranges"];
    }

    public static void ReplayGrammar()
    {
        var options = new EditorOptions { BuiltInSpecs = [], HistoryCompletion = false, HistoryMode = HistoryMode.Disabled };
        var registry = new SpecRegistry();
        registry.Register("""
            {
              "version": 1,
              "name": "teamctl",
              "aliases": ["teamctl.cmd"],
              "ignoreCase": true,
              "options": [
                { "name": "--persistent", "aliases": ["-p"], "global": true, "value": "text", "repeatable": false },
                { "name": "--json", "global": true, "excludes": ["--yaml"] },
                { "name": "--yaml", "global": true }
              ],
              "subcommands": [
                {
                  "name": "deploy",
                  "aliases": ["d"],
                  "options": [
                    { "name": "/Target:", "choices": ["测试 环境", "production"] },
                    { "name": "-c:v", "value": "text" }
                  ],
                  "positionals": [
                    { "value": "path" },
                    { "choices": ["all", "active"] },
                    { "value": "native", "repeatable": true }
                  ]
                },
                {
                  "name": "exec",
                  "stopAtPositional": true,
                  "options": [{ "name": "--quiet" }],
                  "argument": "native"
                }
              ]
            }
            """, false);
        var completion = new FastCompletion(new HistoryStore(options: options), options, registry.Snapshot(options));
        CompletionSnapshot Complete(string line) => completion.Complete(new(line, line.Length, 2), out _);
        Check(Complete("teamctl.cmd d --pers").Items.Any(item => item.ListItemText == "--persistent"), "Wrapper or subcommand alias lost global option");
        Check(Complete("teamctl -P value deploy --p").Items.Count == 0, "Used non-repeatable alias resurfaced");
        Check(Complete("teamctl deploy --yaml --j").Items.Count == 0, "Mutually exclusive option reappeared");
        Check(Complete("teamctl deploy -c:v codec /t").Items.Any(item => item.ListItemText == "/Target:"),
            "An option name containing a colon was interpreted as a value");
        Check(Complete("teamctl exec app --q").Items.Count == 0, "Options continued past stopAtPositional");
        Check(Complete("teamctl deploy -- '目录 路径' ac").Items.Single().CompletionText == "active", "Quoted positional or -- scope was lost");
        Check(Complete("teamctl deploy '目录 路径' active name ac").Items.Count == 0, "Repeated positional fell back to previous choices");

        const string attachedLine = "teamctl deploy /target:'测试 X' unchanged";
        int cursor = attachedLine.IndexOf("X'", StringComparison.Ordinal);
        var attached = completion.Complete(new(attachedLine, cursor, 3), out var pathHint);
        var choice = attached.Items.Single();
        var range = attached.RangeOf(choice);
        string edited = attachedLine.Remove(range.Start, range.Length).Insert(range.Start, choice.CompletionText);
        Check(edited == "teamctl deploy /target:'测试 环境' unchanged" && pathHint == NativePathHint.Suppress,
            "Attached completion changed the flag, quotation or later arguments");

    }
}
