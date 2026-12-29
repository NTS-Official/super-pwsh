using System.Text.Json;
using System.Text.Json.Serialization;
using static SuperPwsh.Tests.Phase1A;

namespace SuperPwsh.Tests;

public static class StaticRules
{
    public static void CheckLazyCatalog()
    {
        var options = new EditorOptions { BuiltInSpecs = ["*"] };
        var registry = new SpecRegistry();
        var prompt = registry.Snapshot(options);
        var names = registry.List(options);
        var index = SpecCatalog.index.Value;
        Check(names.Length == index.Count && !index.Values.Any(e => e.Spec.IsValueCreated),
            "Listing commands or creating a prompt parsed a built-in rule");
        Check(ReferenceEquals(prompt["git"], registry.Snapshot(options)["GIT"]) &&
            index.Values.Count(e => e.Spec.IsValueCreated) == 1, "Expected a single cached rule");
    }

    public static void CheckInstalled(System.Management.Automation.EngineIntrinsics host)
    {
        var options = new EditorOptions { HistoryCompletion = false, HistoryMode = HistoryMode.Disabled };
        var specs = new SpecRegistry().Snapshot(options);
        var history = new HistoryStore(options: options);
        bool Offers(Func<string, bool> available, string text, string label) =>
            new FastCompletion(history, options, specs, available).Complete(new(text, text.Length, 1), out _)
                .Items.Any(item => item.ListItemText == label);
        Check(options.OnlyInstalledCommands && !Offers(_ => false, "dock", "docker"), "Missing command appeared");
        Check(!Offers(_ => false, "docker compose up --det", "--detach"), "Missing tool offered flags");
        options.OnlyInstalledCommands = false;
        Check(Offers(_ => false, "dock", "docker") && Offers(_ => false, "docker compose up --det", "--detach"),
            "Disabling installed-only filter did not restore rules");
        options.OnlyInstalledCommands = true;
        Check(Offers(n => n == "python", "python -m pip install --up", "--upgrade"), "pip requires only python");
        Check(Offers(n => n == "anyzig", "anyzig 0.14.1 build-exe -O Rel", "ReleaseFast"), "anyzig requires only wrapper");
        var index = new InstalledCommands();
        var original = Environment.GetEnvironmentVariable("PATH");
        var extensions = Environment.GetEnvironmentVariable("PATHEXT");
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var bin = root.CreateSubdirectory("bin").FullName;
            File.WriteAllText(Path.Join(bin, "gradlew.bat"), "");
            File.WriteAllText(Path.Join(bin, "Clang.EXE"), "");
            Environment.SetEnvironmentVariable("PATH", root.FullName);
            Environment.SetEnvironmentVariable("PATHEXT", ".EXE;.BAT");
            var first = index.Snapshot(host, root.FullName);
            Check(first("Get-Item") && first("Test-TemporaryCommand") && first("temporaryAlias"), "Session commands missing");
            Check(!first("clang") && !first(@".\gradlew.bat"), "PATH escaped test directory");
            Environment.SetEnvironmentVariable("PATH", bin);
            var second = index.Snapshot(null!, bin);
            Check(second("CLANG") && second("clang.exe"), "PATH change ignored");
            Check(Offers(second, @".\gradlew.bat assembleD", "assembleDebug"), "Explicit wrapper missing");
            Check(Offers(second, @".\gradlew --warning-mode sum", "summary"), "Wrapper extension missing");
            Check(!Offers(second, @".\missing\gradlew.bat assembleD", "assembleDebug"), "Missing path used PATH");
            Environment.SetEnvironmentVariable("PATHEXT", ".BAT");
            Check(!index.Snapshot(null!, bin)("clang"), "PATHEXT change ignored");
            Environment.SetEnvironmentVariable("PATH", ".");
            Check(index.Snapshot(null!, bin)("gradlew") && !index.Snapshot(null!, root.FullName)("gradlew"), "Stale relative PATH");
            File.WriteAllText(Path.Join(root.FullName, "newtool.bat"), "");
            index.Clear();
            Check(index.Snapshot(null!, root.FullName)("newtool"), "Manual refresh failed");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
            Environment.SetEnvironmentVariable("PATHEXT", extensions);
            root.Delete(true);
        }
    }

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

        var specDirectory = Path.Join(Path.GetDirectoryName(examplesPath), "..", "src", "Resources", "spec");
        var resources = Directory.EnumerateFiles(specDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(resources.SetEquals(SpecRegistry.BuiltIns.Keys), "Built-in command names differ from the spec files");
        foreach (var spec in SpecRegistry.BuiltIns.Values)
            VerifyDescriptions(spec, spec.Name);
        // An argument dumper accepts arbitrary text. Its meaningful completion is the command itself.
        var covered = examples.Select(example => example.Line.Contains(' ') ? example.Line.Split(' ', 2)[0] : example.Expected)
            .Select(command => command.ToLowerInvariant())
            .Select(command => Path.GetExtension(command) is ".exe" or ".cmd" or ".ps1" or ".bat" ? command[..^4] : command)
            .ToHashSet(StringComparer.Ordinal);
        var missing = SpecRegistry.BuiltIns.Keys.Where(name => !covered.Contains(name.ToLowerInvariant())).ToArray();
        Check(missing.Length == 0, $"Missing static examples for {string.Join(", ", missing)}");

        foreach (var example in examples)
        {
            var result = completion.Complete(new(example.Line, example.Line.Length, 1), out _);
            Check(result.Items.Any(item => item.ListItemText == example.Expected),
                $"Expected '{example.Expected}' for '{example.Line}', got {string.Join(", ", result.Items.Select(item => item.ListItemText))}");
        }

        CompletionSnapshot Complete(string line) => completion.Complete(new(line, line.Length, 2), out _);
        foreach (var name in new[] { "bazel", "buck2", "meson", "pipenv", "poetry", "deno" })
            Check(Complete(name[..^1]).Items.Any(item => item.ListItemText == name), $"Missing command {name}");
        foreach (var prefix in new[] { "bazel --bazelrc ", "buck2 build --config-file ", "meson setup ",
            "pipenv install --requirements ", "poetry build --output ", "deno run --config=", "deno run --allow-net " })
        {
            string line = prefix + @".\sr";
            completion.Complete(new(line, line.Length, 2), out var hint);
            Check(hint.Equals(NativePathHint.NewLookup(@".\sr", new(prefix.Length, 4))), $"Wrong path range for {line}");
        }
        Check(Complete("deno run main.ts --allow-n").Items.Count == 0, "Runtime flags leaked into script arguments");
        Check(Complete("sc query ").Items.Count == 0 && Complete("sc.exe qu").Items.Any(item => item.ListItemText == "query"), "sc.exe rules claimed an alias");
        Check(Complete("python -m pip install --").Items.Any(item => item.ListItemText == "--upgrade"), "Python module scope was not selected");
        Check(Complete("docker compose up --").Items.Any(item => item.ListItemText == "--detach"), "Nested command scope was not selected");
        registry.Register("""
            {"version":1,"name":"legacy","description":"Legacy tool","options":[
                {"name":"--simple","description":"Plain description"},
                {"name":"--partial","description":"Base description","descriptions":{"en-US":"English fallback"}}
            ]}
            """, false);
        foreach (string language in new[] { "zh-CN", "en-US" })
        {
            var localized = new EditorOptions { Language = language, HistoryCompletion = false };
            var engine = new FastCompletion(history, localized, registry.Snapshot(localized));
            const string line = "bazel bu";
            var build = engine.Complete(new(line, line.Length, 3), out _).Items.Single(item => item.ListItemText == "build");
            Check(build.ToolTip == (language == "zh-CN" ? "构建指定目标" : "Build the specified targets"),
                $"Wrong {language} tooltip from the shared spec catalog");
            var flags = engine.Complete(new("legacy --", 9, 4), out _).Items;
            Check(flags.Single(item => item.ListItemText == "--simple").ToolTip == "Plain description" &&
                  flags.Single(item => item.ListItemText == "--partial").ToolTip == "English fallback",
                $"Wrong v1 description fallback for {language}");
            foreach (var (input, candidate, owner, option) in new[]
            {
                ("cl /std:c++2", "c++20", "cl", "/std:"),
                ("clang++ -std=c++2", "c++20", "clang", "-std="),
                ("x86_64-w64-mingw32-g++ -std=c++2", "c++20", "g++", "-std="),
                ("anyzig 0.14.1 build --su", "--summary", "zig", "--summary")
            })
            {
                var spec = SpecRegistry.BuiltIns[owner];
                var node = owner == "zig" ? spec.Subcommands.Single(child => child.Name == "build") : spec;
                var expected = node.Options.Single(flag => flag.Name == option).Descriptions[language];
                var item = engine.Complete(new(input, input.Length, 5), out _).Items.Single(i => i.ListItemText == candidate);
                Check(item.ToolTip == expected, $"Wrong {language} tooltip for {input}");
            }
            const string management = "anyzig any list-";
            var list = engine.Complete(new(management, management.Length, 6), out _).Items.Single();
            Check(list.ToolTip == SpecRegistry.BuiltIns["anyzig"].Subcommands.Single().Subcommands
                .Single(child => child.Name == "list-installed").Descriptions[language], $"Wrong {language} Anyzig tooltip");
        }
        ReplayGrammar();
        ReplayToolchains();
        return [$"Static coverage for {SpecRegistry.BuiltIns.Count} tools with {examples.Length} examples",
            "Static syntax, saved command aliases, inherited options and precise edit ranges"];
    }

    private static void ReplayToolchains()
    {
        var options = new EditorOptions { HistoryCompletion = false, HistoryMode = HistoryMode.Disabled };
        var history = new HistoryStore(options: options);
        var registry = new SpecRegistry();
        FastCompletion NewPrompt() => new(history, options, registry.Snapshot(options));
        var engine = NewPrompt();
        CompletionSnapshot Complete(string line) => engine.Complete(new(line, line.Length, 0), out _);
        bool Offers(string line, string label) => Complete(line).Items.Any(item => item.ListItemText == label);

        foreach (string name in new[] { "clang++", "g++", "x86_64-w64-mingw32-gcc", "llvm-objdump", "anyzig" })
            Check(Offers(name[..^1], name), $"Missing command or alias {name}");
        foreach (string prefix in new[] { "g++ -std=", "clang++ -std=", "cl /std:", "clang-cl /std:", "clang-cl /clang:-std=" })
        {
            string line = prefix + "c++2 file.cpp";
            var snapshot = engine.Complete(new(line, prefix.Length + 4, 0), out _);
            var item = snapshot.Items.Single(i => i.ListItemText == "c++20");
            Check(item.CompletionText == "c++20" && snapshot.RangeOf(item).Equals(new EditRange(prefix.Length, 4)),
                $"Wrong C++ standard insertion or edit range for {line}");
        }
        foreach (string prefix in new[] { "clang++ -I", "gcc -I", "cl /Fo", "cl -Fo", "cl /I", "cl /FI", "cl /external:I",
                                         "ml64 /Fo", "clang-cl /I", "clang-cl -I", "clang-cl /clang:-I", "cl /analyze:log", "gcc -Xlinker --out-implib=", "link /OUT:", "llvm-objcopy --add-gnu-debuglink=" })
        {
            string line = prefix + @".\sr";
            engine.Complete(new(line, line.Length, 0), out var hint);
            Check(hint.Equals(NativePathHint.NewLookup(@".\sr", new(prefix.Length, 4))), $"Wrong toolchain path range for {line}");
        }
        Check(Offers("g++ -Iinclude -DDEBUG=1 -std=c++2", "c++20"), "Joined GCC options consumed the next switch");
        Check(Offers("cl /Foout.obj /DDEBUG /std:c++2", "c++20"), "Joined MSVC options consumed the next switch");
        Check(Offers("zig c++ -std=c++2", "c++20"), "Zig C++ lost the Clang command grammar");
        Check(Offers("cl app.cpp /link /MACHINE:AR", "ARM64"), "CL did not forward linker options");
        Check(Offers("clang-cl app.cpp /link /subsystem:win", "WINDOWS"), "clang-cl did not forward linker options");
        Check(Offers("lld -flavor link /machine:ar", "ARM64"), "LLD did not select the COFF linker");
        Check(!Offers("cl app.cpp /link /std:c++2", "c++20"), "Compiler options leaked into the linker");
        Check(!Offers("lld -flavor bad /machine:ar", "ARM64"), "An invalid LLD flavor selected a linker");
        Check(Offers("gcc -Xlinker --gc-sections -std=c1", "c17"), "Linker arguments captured later compiler flags");
        Check(Offers("clang-cl /clang:-O2 /std:c++2", "c++20"), "Clang arguments captured later CL flags");
        Check(!Offers("gcc -Xlinker -std=c1", "c17"), "Compiler options leaked into -Xlinker");
        var savedPath = Environment.GetEnvironmentVariable("PATH");
        var directory = Directory.CreateTempSubdirectory("SuperPwsh-Zig-");
        try
        {
            string wrapper = directory.CreateSubdirectory("AnyZig").FullName;
            string native = directory.CreateSubdirectory("zig").FullName;
            foreach (string folder in new[] { wrapper, native })
                File.WriteAllText(Path.Join(folder, "zig.exe"), "");
            Environment.SetEnvironmentVariable("PATH", $"\"{wrapper}\"{Path.PathSeparator}{native}");
            engine = NewPrompt();
            Check(Offers("zig a", "any") && Offers("zig.exe any list", "list-installed"), "Anyzig was not selected first");
            Check(Offers("zig build --sum", "--summary") && Offers("zig master build --sum", "--summary") &&
                  Offers("zig 0.14.1 build --sum", "--summary") && Offers("zig 0.17.0-dev.123+abc fmt --ch", "--check"),
                "Anyzig did not forward Zig commands");
            Check(!Offers("zig 0.14.1 a", "any") && !Offers($"& '{native}\\zig.exe' a", "any"),
                "Versioned or explicitly native Zig offered wrapper commands");
            Environment.SetEnvironmentVariable("PATH", $"{native}{Path.PathSeparator}{wrapper}");
            engine = NewPrompt();
            Check(!Offers("zig a", "any") && !Offers("zig.exe any l", "list-installed") && Offers("zig build --sum", "--summary"),
                "Changing PATH did not restore native Zig");
            Check(Offers("anyzig any v", "version") && Offers($"& '{wrapper}\\zig.exe' any v", "version"),
                "Explicit Anyzig should not depend on PATH precedence");
            string standalone = directory.CreateSubdirectory("standalone").FullName;
            File.WriteAllText(Path.Join(standalone, "anyzig.exe"), "");
            Environment.SetEnvironmentVariable("PATH", $"{standalone}{Path.PathSeparator}{native}");
            engine = NewPrompt();
            Check(!Offers("zig a", "any") && Offers("anyzig any v", "version"),
                "An unrelated anyzig.exe took precedence over a native zig.exe");
            string bin = Directory.CreateDirectory(Path.Join(wrapper, "BIN")).FullName;
            File.WriteAllText(Path.Join(bin, "zig.exe"), "");
            Environment.SetEnvironmentVariable("PATH", $"{bin}{Path.PathSeparator}{native}");
            engine = NewPrompt();
            Check(Offers("zig any set-ad-hoc", "set-ad-hoc-version"), "Anyzig in a BIN directory was missed");
            Check(!Offers("zig any set-ad-hoc-version ma", "master"), "Ad-hoc versions must be concrete");
            string zlsWrapper = directory.CreateSubdirectory("AnyZls").FullName;
            File.WriteAllText(Path.Join(zlsWrapper, "zls.exe"), "");
            File.WriteAllText(Path.Join(native, "zls.exe"), "");
            Environment.SetEnvironmentVariable("PATH", $"{zlsWrapper}{Path.PathSeparator}{bin}{Path.PathSeparator}{native}");
            engine = NewPrompt();
            Check(Offers("zls any v", "version") && Offers("zls 0.14.1 --log-level de", "debug") &&
                  !Offers($"& '{native}\\zls.exe' any v", "version"), "Anyzls resolution ignored PATH or an explicit executable");
            Check(Offers("zig master c++ -std=c++2", "c++20") && Offers("zig 2024.10.0-mach build --su", "--summary"),
                "Version prefixes lost nested tools or Zig build options");
            Environment.SetEnvironmentVariable("PATH", wrapper);
            registry.Register("""{"version":1,"name":"zig","subcommands":[{"name":"custom"}]}""", true);
            engine = NewPrompt();
            Check(Offers("zig cu", "custom") && !Offers("zig a", "any"), "Anyzig masked a session override");
            registry.Remove("zig");
            options.BuiltInSpecs = ["zig"];
            engine = NewPrompt();
            Check(!Offers("zig a", "any") && !Offers("anyzig any v", "version"), "Disabled Anyzig rules were used");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", savedPath);
            directory.Delete(true);
        }
    }

    private static void VerifyDescriptions(CliNode node, string path)
    {
        void CheckText(CliDescription item, string location)
        {
            Check(!string.IsNullOrWhiteSpace(item.Description), $"Missing base description for {location}");
            foreach (string locale in new[] { "zh-CN", "en-US" })
                Check(item.Descriptions.TryGetValue(locale, out var text) && !string.IsNullOrWhiteSpace(text),
                    $"Missing {locale} description for {location}");
        }
        CheckText(node, path);
        foreach (var option in node.Options) CheckText(option, $"{path} {option.Name}");
        for (int i = 0; i < node.Positionals.Length; i++) CheckText(node.Positionals[i], $"{path} argument {i}");
        foreach (var child in node.Subcommands) VerifyDescriptions(child, $"{path} {child.Name}");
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
