param(
    [Parameter(Mandatory)][string] $ServerScript,
    [string] $AssemblyPath = (Join-Path $PSScriptRoot '../bin/Debug/SuperPwsh/SuperPwsh.dll')
)

$ErrorActionPreference = 'Stop'
$assemblyPath = (Resolve-Path -LiteralPath $AssemblyPath).Path
$manifest = [IO.Path]::ChangeExtension($assemblyPath, '.psd1')
if (Test-Path -LiteralPath $manifest) {
    # Use the module's dependency loader without replacing the caller's line reader.
    $shell = [powershell]::Create()
    $config = Join-Path $PSScriptRoot "../.tmp/language-$([guid]::NewGuid()).yml"
    try {
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $config))
        [IO.File]::WriteAllText($config, '{}')
        $assembly = $shell.AddScript({
            param($path, $config)
            $global:SuperPwshConfigPath = $config
            Import-Module -Name $path -ErrorAction Stop
            try { [SuperPwsh.EditorSession].Assembly } finally { Remove-Module SuperPwsh }
        }).AddArgument($manifest).AddArgument($config).Invoke()[0]
        if ($shell.HadErrors) { throw $shell.Streams.Error[0] }
    } finally { $shell.Dispose(); [IO.File]::Delete($config) }
} else {
    # Raw dotnet output has its dependencies beside the assembly.
    $assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)
}
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;

public static class LanguageIntegration
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run(Assembly assembly, string serverScript, string cwd, IDisposable ownedService, Action disable)
    {
        Type language = assembly.GetType("SuperPwsh.LanguageService", true);
        Type optionsType = assembly.GetType("SuperPwsh.EditorOptions", true);
        Type requestType = assembly.GetType("SuperPwsh.CompletionRequest", true);
        Type insightsType = assembly.GetType("SuperPwsh.Insights", true);
        object options = Activator.CreateInstance(optionsType, true);
        using var service = ownedService ?? (IDisposable)Activator.CreateInstance(language, Members, null, new object[] { serverScript }, null);
        var results = Channel.CreateUnbounded<object>();
        object publish = typeof(LanguageIntegration).GetMethod(nameof(Collector), BindingFlags.NonPublic | BindingFlags.Static)
            .MakeGenericMethod(insightsType).Invoke(null, new object[] { results.Writer });
        MethodInfo update = language.GetMethod("Update", Members);
        MethodInfo requestActions = language.GetMethod("RequestActions", Members);
        MethodInfo requestRename = language.GetMethod("RequestRename", Members);
        MethodInfo requestNavigation = language.GetMethod("RequestNavigation", Members);
        Type navigationKind = assembly.GetType("SuperPwsh.NavigationKind", true);
        Type editRange = assembly.GetType("SuperPwsh.EditRange", true);

        object Request(string text, int cursor, long version) => Activator.CreateInstance(requestType, Members, null,
            new object[] { text, cursor, version, false, null }, null);

        void Send(long version, string text, string directory, int? cursor = null)
        {
            object request = Request(text, cursor ?? text.Length, version);
            update.Invoke(service, new[] { request, directory, options, publish });
        }

        object Expect(long version, Func<object, bool> success, string feature)
        {
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var seen = new List<string>();
            try
            {
                while (true)
                {
                    object next = results.Reader.ReadAsync(time.Token).AsTask().GetAwaiter().GetResult();
                    long revision = (long)Property(next, "Revision");
                    if (revision > version) throw new InvalidOperationException($"Unexpected revision {revision} in {feature}.");
                    if (revision != version) continue;
                    if (success(next)) return next;
                    seen.Add($"tokens={ArrayProperty(next, "Tokens").Length}, diagnostics={ArrayProperty(next, "Diagnostics").Length}, hover={Property(next, "Hover")}, signature={Property(next, "Signature")}, completions={Completions(next).Count()}");
                }
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Waiting for {feature}. Server status: {Property(service, "Status")}. Updates: {string.Join(" | ", seen)}");
            }
        }

        object[] Navigate(long version, string text, int cursor, string directory, string kind, string query = "")
        {
            requestNavigation.Invoke(service, new[] { Request(text, cursor, version), directory, options, Enum.Parse(navigationKind, kind), query, publish });
            object result = Expect(version, value => Property(value, "Navigation") != null, kind);
            return ArrayProperty(result, "Navigation").Cast<object>().ToArray();
        }

        if (ownedService == null) language.GetMethod("WarmUp", Members).Invoke(service, new object[] { cwd });
        Send(1, "Get-Chil", cwd);
        object completed = Expect(1, value => Completions(value).Any(item => (string)Property(item, "CompletionText") == "Get-ChildItem"), "command completion");
        object childItem = Completions(completed).First(item => (string)Property(item, "CompletionText") == "Get-ChildItem");
        if (!Version.TryParse((string)Property(service, "PowerShellVersion"), out var hostVersion) || hostVersion.Major < 7)
            throw new InvalidOperationException("PSES did not report the PowerShell host version.");
        language.GetMethod("ResolveCompletion", Members).Invoke(service, new[] { Property(completed, "Completion"), childItem, Property(childItem, "Range") });
        Expect(1, value => Property(value, "Resolved") != null, "selected completion documentation");

        Send(2, "Get-ChildItem -Path ", cwd);
        Expect(2, value => ((string)Property(value, "Signature")).StartsWith("Get-ChildItem", StringComparison.Ordinal)
            && ArrayProperty(value, "Tokens").Length > 0
            && Property(value, "Completion") != null, "cumulative signature, tokens and completion");

        Send(3, "Get-ChildItem -Path .", cwd, 6);
        Expect(3, value => ((string)Property(value, "Hover")).Contains("Get-ChildItem", StringComparison.OrdinalIgnoreCase), "hover");

        Send(4, "if (", cwd);
        Expect(4, value => ArrayProperty(value, "Diagnostics").Length > 0, "syntax diagnostics");

        const string draft = "gci\nif($true){'文字😀'}";
        object editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { draft, 1, 5L, false, null }, null);
        requestActions.Invoke(service, new object[] { editRequest, cwd, options, 0, 3, publish });
        object edited = Expect(5, value => Property(value, "Actions") != null, "alias quick fix and formatting");
        if (Actions(edited).Count() != 2
            || !Actions(edited).Any(item => ((string)Property(item, "CompletionText")).StartsWith("Get-ChildItem", StringComparison.Ordinal))
            || !Actions(edited).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
                .Contains("\n{", StringComparison.Ordinal)))
            throw new InvalidOperationException("PSES provided unexpected alias fix or formatting edits: "
                + string.Join(" | ", Actions(edited).Select(item => $"{Property(item, "ListItemText")}: [{Property(item, "CompletionText")}]")));

        const string rename = "$before = '文字😀'\nWrite-Output $before";
        editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { rename, 3, 6L, false, null }, null);
        requestRename.Invoke(service, new object[] { editRequest, cwd, options, "after", publish });
        object renamed = Expect(6, value => Property(value, "Actions") != null, "variable rename");
        if (!Actions(renamed).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
            == "$after = '文字😀'\nWrite-Output $after"))
            throw new InvalidOperationException("PSES did not rename all current-input references.");

        const string function = "function Get-Before { 'hello' }\nGet-Before";
        editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { function, function.IndexOf("Get-Before", StringComparison.Ordinal) + 2, 7L, false, null }, null);
        requestRename.Invoke(service, new object[] { editRequest, cwd, options, "Get-After", publish });
        object functionRename = Expect(7, value => Property(value, "Actions") != null, "function rename");
        if (!Actions(functionRename).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
            == function.Replace("Get-Before", "Get-After")))
            throw new InvalidOperationException("PSES did not rename the function and its invocation.");

        language.GetMethod("Clear", Members).Invoke(service, null);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("super-pwsh-language-test-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "super-pwsh-target.txt"), "");
            Send(8, "Get-Item ./super-pwsh-tar", directory.FullName);
            Expect(8, value => Completions(value).Any(item => ((string)Property(item, "CompletionText"))
                .Contains("super-pwsh-target.txt", StringComparison.Ordinal)), "completion in the new working directory");

            optionsType.GetProperty("SemanticHighlighting", Members).SetValue(options, false);
            optionsType.GetProperty("Diagnostics", Members).SetValue(options, false);
            optionsType.GetProperty("ShowTooltips", Members).SetValue(options, false);
            language.GetMethod("Restart", Members).Invoke(service, null);
            Send(9, "Get-Chil", directory.FullName);
            Expect(9, value => Completions(value).Any() && ArrayProperty(value, "Tokens").Length == 0
                && ArrayProperty(value, "Diagnostics").Length == 0 && (string)Property(value, "Hover") == ""
                && (string)Property(value, "Signature") == "", "restart and disabled options");

            optionsType.GetProperty("SemanticHighlighting", Members).SetValue(options, true);
            const string script = "function Get-Example {\n    $x = '示例😀'\n    $x\n}\nGet-Example";
            int call = script.LastIndexOf("Get-Example", StringComparison.Ordinal);
            Send(10, script, directory.FullName, call + 4);
            Expect(10, value => ArrayProperty(value, "Highlights").Length == 2 && ArrayProperty(value, "Tokens").Length > 0,
                "definition and use highlights");
            Send(11, script + "\n42", directory.FullName, call + 4);
            Expect(11, value => ArrayProperty(value, "Tokens").Cast<object>().Any(t => (int)Property(t, "Start") == script.Length + 1),
                "tokens after a document change");

            int Start(object target) => (int)Property(Property(target, "Range"), "Start");
            object[] definitions = Navigate(12, script, call + 4, directory.FullName, "Definition");
            if (definitions.Length != 1 || Start(definitions[0]) != 9) throw new InvalidOperationException("Incorrect definition location");
            object[] refs = Navigate(13, script, call + 4, directory.FullName, "References");
            if (!refs.Select(Start).OrderBy(i => i).SequenceEqual(new[] { 9, call })) throw new InvalidOperationException("Incorrect references");
            object[] symbols = Navigate(14, script, call + 4, directory.FullName, "Symbols");
            if (!symbols.Any(s => Start(s) == 9) || !symbols.Any(s => Start(s) == script.IndexOf("$x", StringComparison.Ordinal)))
                throw new InvalidOperationException("Missing function or nested variable in the document symbols");
            object[] folds = Navigate(15, script, call + 4, directory.FullName, "FoldingRanges");
            if (!folds.Any(s => Start(s) == script.IndexOf('{') && (int)Property(Property(s, "Range"), "Length") == script.IndexOf('}') + 1 - script.IndexOf('{')))
                throw new InvalidOperationException("Incorrect fold range");
            object[] lenses = Navigate(16, script, call + 4, directory.FullName, "CodeLens");
            if (!lenses.Any(s => Start(s) == 9 && ((string)Property(s, "Label")).Contains("1 ")))
                throw new InvalidOperationException("Missing resolved reference count");

            const string selection = "if($true){'one'}\n";
            const string tail = "if($true){'two'}";
            object range = Activator.CreateInstance(editRange, Members, null, new object[] { 0, selection.Length }, null);
            language.GetMethod("RequestFormatting", Members).Invoke(service,
                new[] { Request(selection + tail, selection.Length, 17), directory.FullName, options, range, publish });
            object formatted = Expect(17, value => Property(value, "Actions") != null, "format selection");
            if (!Actions(formatted).Any(item => ((string)Property(item, "CompletionText")).EndsWith("\n" + tail, StringComparison.Ordinal)))
                throw new InvalidOperationException("Range formatting failed or changed unselected text");

            const string file = "sample.ps1";
            File.WriteAllText(Path.Combine(directory.FullName, file), "function Get-WorkspaceTarget {}");
            object[] workspace = Navigate(18, "", 0, directory.FullName, "WorkspaceSymbols", "WorkspaceTarget");
            if (!workspace.Any(s => Property(s, "Range") == null && ((string)Property(s, "Detail")).EndsWith(file, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Workspace search did not return a read-only file location");

            const string aliases = "gci -Path . | select -First 1\n'echo'\n# gci";
            MethodInfo expandAlias = language.GetMethod("RequestExpandAlias", Members);
            object Expand(long revision, int start, int length)
            {
                object selectionRange = Activator.CreateInstance(editRange, Members, null, new object[] { start, length }, null);
                expandAlias.Invoke(service, new[] { Request(aliases, start + length, revision), directory.FullName, options, selectionRange, publish });
                return Expect(revision, value => Property(value, "Actions") != null, "alias expansion");
            }
            if ((string)Property(Actions(Expand(19, 0, 0)).Single(), "CompletionText") !=
                "Get-ChildItem -Path . | Select-Object -First 1\n'echo'\n# gci")
                throw new InvalidOperationException("Expansion changed quoted text or comments, or missed an alias.");
            if ((string)Property(Actions(Expand(20, 0, 3)).Single(), "CompletionText") != "Get-ChildItem" + aliases.Substring(3))
                throw new InvalidOperationException("Alias expansion modified unselected input.");

            const string definition = "    function Get-Greeting { param([string]$Name) $Name }";
            const string withFunction = "# 示例😀\n" + definition + "\nGet-Greeting";
            MethodInfo insertHelp = language.GetMethod("RequestCommentHelp", Members);
            object CommentHelp(long revision, string text)
            {
                insertHelp.Invoke(service, new[] { Request(text, text.IndexOf("Get-Greeting", StringComparison.Ordinal), revision),
                    directory.FullName, options, publish });
                return Expect(revision, value => Property(value, "Actions") != null, "comment-based help");
            }
            string documented = (string)Property(Actions(CommentHelp(21, withFunction)).Single(), "CompletionText");
            if (!documented.StartsWith("# 示例😀\n\n    <#\n    .SYNOPSIS") || !documented.Contains("\n    .PARAMETER Name\n")
                || !documented.EndsWith("\n    #>\n" + definition + "\nGet-Greeting") || documented.Contains("\u0024{"))
                throw new InvalidOperationException($"Invalid comment-based help: {documented}");
            if (Actions(CommentHelp(22, documented)).Any())
                throw new InvalidOperationException("A second help block was inserted for a documented function.");

            const string pipeline = "Get-Item . | Get-Date -Format y";
            object[] help = Navigate(23, pipeline, pipeline.Length, directory.FullName, "CommandHelp");
            if (help.Any(item => Property(item, "Range") != null) ||
                !help.Any(item => ((string)Property(item, "Label")).Contains("Get-Date")))
                throw new InvalidOperationException("Missing read-only help for the current pipeline command.");
            object[] commands = Navigate(24, "Get-Dat", 7, directory.FullName, "Commands");
            if (!commands.Any(item => (string)Property(item, "Label") == "Get-Date"
                && ((string)Property(item, "Detail")).StartsWith("Microsoft.PowerShell.Utility ")))
                throw new InvalidOperationException("Missing command or module name in command search.");
            const string module = "Microsoft.PowerShell.Utility";
            foreach (var entry in new[] { (25L, "Get-Date", ""), (26L, "Import-Module " + module, module) })
            {
                var details = Navigate(entry.Item1, entry.Item2, entry.Item2.Length, directory.FullName, "ModuleDetails", entry.Item3);
                if (!details.Any(item => ((string)Property(item, "Label")).StartsWith(module + " "))
                    || !details.Any(item => ((string)Property(item, "Detail")).EndsWith(".psd1", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Missing module metadata.");
            }
            requestRename.Invoke(service, new[] { Request("Get-Date", 2, 27), directory.FullName, options, "Get-New", publish });
            if (Actions(Expect(27, value => Property(value, "Actions") != null, "rejected rename")).Any())
                throw new InvalidOperationException("A built-in cmdlet should not be renamed.");
            optionsType.GetProperty("ShowTooltips", Members).SetValue(options, true);
            Send(28, "Get-ChildItem -", directory.FullName);
            Expect(28, value => ((string)Property(value, "Signature")).Contains("[-Path]")
                && Completions(value).Any(), "signature alongside parameter completion");
            optionsType.GetProperty("AutoSignatureHelp", Members).SetValue(options, false);
            Send(29, "Get-ChildItem -Path ", directory.FullName);
            Expect(29, value => Property(value, "Completion") != null && (string)Property(value, "Signature") == "", "manual signature disabled until F1");
            language.GetMethod("RequestSignature", Members).Invoke(service, null);
            Expect(29, value => ((string)Property(value, "Signature")).Contains("[-Path]")
                && Property(value, "Completion") != null, "manual signature without dropping completion");

            const string renamedFile = "renamed #示例.psm1";
            string originalPath = Path.Combine(directory.FullName, file);
            string renamedPath = Path.Combine(directory.FullName, renamedFile);
            using var observedChanges = new FileSystemWatcher(directory.FullName) { EnableRaisingEvents = true };
            var changes = Channel.CreateUnbounded<WatcherChangeTypes>();
            observedChanges.Changed += (_, args) => changes.Writer.TryWrite(args.ChangeType);
            observedChanges.Renamed += (_, args) => changes.Writer.TryWrite(args.ChangeType);
            observedChanges.Deleted += (_, args) => changes.Writer.TryWrite(args.ChangeType);
            observedChanges.Created += (_, args) => changes.Writer.TryWrite(args.ChangeType);

            object[] WorkspaceAfter(long revision, Action change, WatcherChangeTypes kind)
            {
                change();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (changes.Reader.ReadAsync(deadline.Token).AsTask().GetAwaiter().GetResult() != kind) { }
                return Navigate(revision, "", 0, directory.FullName, "WorkspaceSymbols", "WorkspaceTarget");
            }

            object[] updated = WorkspaceAfter(30, () => File.WriteAllText(originalPath, "function Get-UpdatedWorkspaceTarget {}"), WatcherChangeTypes.Changed);
            if (!updated.Any(s => ((string)Property(s, "Label")).Contains("Get-UpdatedWorkspaceTarget")) ||
                updated.Any(s => ((string)Property(s, "Label")).Contains("Get-WorkspaceTarget")))
                throw new InvalidOperationException("Workspace search kept the original symbol after a file edit.");

            object[] moved = WorkspaceAfter(31, () => File.Move(originalPath, renamedPath), WatcherChangeTypes.Renamed);
            if (!moved.Any(s => ((string)Property(s, "Detail")).EndsWith(renamedFile, StringComparison.OrdinalIgnoreCase)) ||
                moved.Any(s => ((string)Property(s, "Detail")).EndsWith(file, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Expected " + renamedFile + " after rename, got: "
                    + string.Join(" | ", moved.Select(s => Property(s, "Detail"))));

            if (WorkspaceAfter(32, () => File.Delete(renamedPath), WatcherChangeTypes.Deleted).Length != 0)
                throw new InvalidOperationException("Workspace search returned a symbol from a deleted file.");

            const string dataFile = "data.psd1";
            object[] created = WorkspaceAfter(33,
                () => File.WriteAllText(Path.Combine(directory.FullName, dataFile), "@{ WorkspaceTarget = 1; Nested = @{ WorkspaceTargetNested = 2 } }"), WatcherChangeTypes.Created);
            if (!created.Any(s => ((string)Property(s, "Detail")).EndsWith(dataFile, StringComparison.OrdinalIgnoreCase)
                    && ((string)Property(s, "Label")).Contains("WorkspaceTarget") && Property(s, "Range") == null))
                throw new InvalidOperationException("Workspace search did not index a newly created PowerShell data file.");
            optionsType.GetProperty("BlockCommentHelp", Members).SetValue(options, false);
            string lines = (string)Property(Actions(CommentHelp(34, withFunction)).Single(), "CompletionText");
            if (!lines.Contains("\n    #.SYNOPSIS\n") || lines.Contains("<#") || lines.Contains("\u0024{"))
                throw new InvalidOperationException($"Invalid line comments: {lines}");
            if (Actions(CommentHelp(35, lines)).Any())
                throw new InvalidOperationException("Line-comment help was duplicated.");

            const string parameter = "function Get-Test {\nparam($Name)\n$Name\n}\nGet-Test -Name demo";
            optionsType.GetProperty("RenameParameterAlias", Members).SetValue(options, true);
            requestRename.Invoke(service, new[] { Request(parameter, parameter.IndexOf("$Name") + 1, 36),
                directory.FullName, options, "Other", publish });
            string renamedParameter = (string)Property(Actions(Expect(36, value => Property(value, "Actions") != null,
                "rename with parameter alias")).Single(), "CompletionText");
            if (!renamedParameter.Contains("[Alias('Name')]$Other") || !renamedParameter.EndsWith("Get-Test -Other demo"))
                throw new InvalidOperationException($"Missing parameter alias or call update: {renamedParameter}");

            optionsType.GetProperty("FormatTabSize", Members).SetValue(options, 2);
            foreach (var (revision, spaces, indent) in new[] { (37L, true, "  "), (38L, false, "\t") })
            {
                optionsType.GetProperty("FormatInsertSpaces", Members).SetValue(options, spaces);
                language.GetMethod("RequestFormatting", Members).Invoke(service,
                    new[] { Request(parameter, 0, revision), directory.FullName, options, Activator.CreateInstance(editRange), publish });
                string formattedText = (string)Property(Actions(Expect(revision, value => Property(value, "Actions") != null,
                    "format indentation")).Single(), "CompletionText");
                if (!formattedText.Contains("\n" + indent + "param($Name)"))
                    throw new InvalidOperationException($"Wrong indentation: {formattedText}");
            }
            disable?.Invoke();
        }
        finally
        {
            service.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static object Collector<T>(ChannelWriter<object> writer) => new Action<T>(value => writer.TryWrite(value));

    private static object Property(object instance, string name) => instance.GetType().GetProperty(name, Members).GetValue(instance);

    private static Array ArrayProperty(object instance, string name) => (Array)Property(instance, name);

    private static IEnumerable<object> Completions(object result) => Property(result, "Completion") is object snapshot
        ? ((System.Collections.IEnumerable)Property(snapshot, "Items")).Cast<object>() : Enumerable.Empty<object>();

    private static IEnumerable<object> Actions(object result) => Property(result, "Actions") is object snapshot
        ? ((System.Collections.IEnumerable)Property(snapshot, "Items")).Cast<object>() : Enumerable.Empty<object>();
}
'@

$entry = (Resolve-Path -LiteralPath $ServerScript).Path
$moduleDir = [IO.FileInfo]::new($entry).Directory.Parent.Parent.FullName
$session = $service = $disable = $null
try {
    # An installed service also exercises the same lifetime as the interactive reader.
    if ($entry -eq (Join-Path $moduleDir 'PSES/PowerShellEditorServices/Start-EditorServices.ps1')) {
        $session = [SuperPwsh.EditorSession]::new($moduleDir, $ExecutionContext)
        $getService = $session.GetType().GetMethod('GetOrCreateLanguageService', [Reflection.BindingFlags]'NonPublic,Instance')
        $children = { @(Get-Process -Name pwsh | Where-Object { $_.Parent.Id -eq $PID }).Id }
        $prior = @(& $children)
        $session.Configure('{"LanguageServerEnabled":false}')
        if ($null -ne $getService.Invoke($session, $null) -or $session.LanguageStatus -ne 'Disabled' -or
            @(& $children | Where-Object { $_ -notin $prior }).Count) { throw 'Disabled editor created a service or process' }
        $session.Configure('{"LanguageServerEnabled":true}')
        if ($session.LanguageStatus -ne 'Stopped') { throw 'Re-enabling started PSES before editing' }
        $service = $getService.Invoke($session, $null)
        if ($session.LanguageStatus -ne 'Stopped' -or @(& $children | Where-Object { $_ -notin $prior }).Count) {
            throw 'Idle editor started PSES'
        }
        $disable = [Action]{
            $active = @(& $children | Where-Object { $_ -notin $prior })
            if ($active.Count -ne 1 -or $session.LanguageStatus -ne 'Ready') { throw 'Missing active PSES process' }
            $session.Configure('{"LanguageServerEnabled":false}')
            if ($session.LanguageStatus -ne 'Disabled' -or $null -ne $getService.Invoke($session, $null) -or
                (Get-Process -Id $active -ErrorAction Ignore)) { throw 'Disabling did not release PSES' }
            $session.Configure('{"LanguageServerEnabled":true}')
            if ($session.LanguageStatus -ne 'Stopped' -or [object]::ReferenceEquals($service, $getService.Invoke($session, $null))) {
                throw 'Re-enabling retained a disposed service'
            }
        }
    }
    [LanguageIntegration]::Run($assembly, $entry, $PSScriptRoot, $service, $disable)
    if ($session) { 'PASS disabled service, on-demand PSES launch, child exit and re-enable' }
} finally { if ($session) { $session.Dispose() } }
Write-Output 'PowerShell Editor Services integration passed.'
