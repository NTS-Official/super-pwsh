using System.Text.Json;
using System.Threading.Channels;
using static SuperPwsh.Tests.Phase1A;

namespace SuperPwsh.Tests;

public static class LanguageFeatures
{
    public static void Verify()
    {
        VerifyDecorations();
        VerifyRenameEdits();
        var keys = LanguageNavigation.DataKeys("sample.psd1", "@{ Target = 'private'; Nested = @{ Target = 1 } }", "tar").ToArray();
        Check(keys.Length == 1 && keys[0].Label == "1:4  Target" && keys[0].Detail == "sample.psd1" && !keys[0].Range.HasValue,
            "Data-file search should expose matching top-level keys only");
        Check(!LanguageNavigation.DataKeys("sample.psd1", "@{ Target = 1 }; Get-Date", "").Any(),
            "A script was treated as a PowerShell data file");
        VerifyPowerShellQueries();
        VerifySignatureContext();
        VerifyProtocol();
    }

    private static void VerifyDecorations()
    {
        var document = new LanguageDocument("untitled:current.ps1", "😀x\r\ny");
        InlineDecoration[] hints = LanguageResults.InlayHints(Parse("""
            [
                {"position":{"line":0,"character":2},"label":" name:","kind":2,"tooltip":"parameter"},
                {"position":{"line":1,"character":1},"label":[{"value":" : ","tooltip":{"kind":"markdown","value":"Type"}},{"value":"int"}],"kind":1,"paddingLeft":true,"paddingRight":true},
                {"position":{"line":0,"character":1},"label":"split surrogate"},
                {"position":{"line":0,"character":4},"label":"inside newline"},
                {"position":{"line":2,"character":0},"label":"missing line"},
                {"position":{"line":0,"character":0},"label":"wrong input","uri":"untitled:other.ps1"},
                {"position":{"line":0,"character":0},"label":"old version","version":0},
                {"position":{"line":0,"character":0},"label":"\ud800"},
                {"position":{"line":0,"character":0},"label":[{"value":"partial"},{}]},
                {"position":{"line":0,"character":0},"label":"\u001b[2J"},
                {"position":{"line":0,"character":0},"label":"a\nb"}
            ]
            """), document);
        Check(hints.SequenceEqual(new InlineDecoration[]
        {
            new(2, " name:", DecorationKind.Parameter, false, false, "parameter"),
            new(6, " : int", DecorationKind.Type, true, true, "Type")
        }), "Invalid inlay labels, padding, tooltip, terminal control or UTF-16 offset");
        Check(LanguageResults.InlayHints(JsonSerializer.SerializeToElement(new[]
        {
            new { position = new { line = 0, character = 0 }, label = new string('x', 1000) }
        }), document).Length == 0, "Overlong inlay label accepted");
        var parts = new[] { "a", "b" }.Select(value => new { value, tooltip = new string(value[0], 1500) });
        var combined = LanguageResults.InlayHints(JsonSerializer.SerializeToElement(new[]
        {
            new { position = new { line = 0, character = 0 }, label = parts }
        }), document).Single();
        Check(combined.Text == "ab" && combined.Tooltip == "", "Multipart tooltip exceeded the display limit");

        InlineDecoration[] values = LanguageResults.InlineValues(Parse("""
            [
                {"range":{"start":{"line":0,"character":0},"end":{"line":1,"character":0}},"text":"$value = 42"},
                {"range":{"start":{"line":0,"character":2},"end":{"line":1,"character":1}},"text":"overlapping"},
                {"range":{"start":{"line":1,"character":1},"end":{"line":0,"character":0}},"text":"reversed"},
                {"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":1}},"text":"bad\u0007"},
                {"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":1}},"text":"wrong input","textDocument":{"uri":"untitled:other.ps1"}},
                {"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":1}},"variableName":"value","caseSensitiveLookup":false},
                {"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":1}},"expression":"42"}
            ]
            """), document);
        Check(values.SequenceEqual(new InlineDecoration[] { new(5, "$value = 42", DecorationKind.InlineValue, true, false, "") }),
            "Invalid inline value, range overlap, or debugger value accepted");
        Check(LanguageResults.InlineValues(Parse("null"), document).Length == 0, "Null inline value response should be empty");
        var point = Parse("""
            {"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":0}},"text":"value"}
            """);
        Check(LanguageResults.InlineValues(JsonSerializer.SerializeToElement(new[] { point, point }), document).Length == 1,
            "Duplicate zero-width inline value was displayed twice");

        JsonElement diagnostics = Parse("""
            {"uri":"untitled:current.ps1","version":1,"diagnostics":[
                {"range":{"start":{"line":0,"character":0},"end":{"line":1,"character":1}},"severity":2,"message":"Look\nagain"},
                {"range":{"start":{"line":0,"character":1},"end":{"line":0,"character":2}},"message":"split surrogate"}
            ]}
            """);
        Issue[] issues = LanguageResults.Diagnostics(diagnostics, document);
        Check(issues.SequenceEqual(new Issue[] { new(0, 6, "Look\nagain", 2) }), "Diagnostics lost the original highlight range");
        InlineDecoration[] decorations = LanguageResults.DiagnosticDecorations(document,
            [.. issues, new Issue(1, 1, "split pair", 1), new Issue(3, 1, "split CRLF", 1),
                new Issue(0, 0, "malformed\u001b[2J", 1)]);
        Check(decorations.SequenceEqual(new InlineDecoration[] { new(6, "Look again", DecorationKind.Warning, true, false, "") }),
            "Diagnostic decoration has an invalid offset, severity or text");
        Check(LanguageResults.Diagnostics(diagnostics, new LanguageDocument("untitled:another.ps1", document.Text)).Length == 0,
            "Diagnostics from another document accepted");
        Check(LanguageResults.Diagnostics(Parse("""{"uri":"untitled:current.ps1","version":2}"""), document).Length == 0
            && !LanguageResults.IsCurrentDocument(Parse("""{"uri":"untitled:current.ps1","version":2}"""), document),
            "Diagnostics from a different document version accepted");
    }

    private static void VerifyRenameEdits()
    {
        const string uri = "untitled:current.ps1";
        var document = new LanguageDocument(uri, "abc😀xyz");
        static object Edit(int first, int last) => new
        {
            range = new { start = new { line = 0, character = first }, end = new { line = 0, character = last } },
            newText = "replacement"
        };
        CompletionItem? Rename(Dictionary<string, object[]> changes) =>
            LanguageActions.Rename(JsonSerializer.SerializeToElement(new { changes }), document, "replacement");
        Check(Rename(new() { [uri] = [Edit(3, 5)] })?.CompletionText == "abcreplacementxyz", "Valid UTF-16 rename rejected");
        Check(Rename(new() { [uri] = [Edit(0, 1)], ["file:///C:/another.ps1"] = [Edit(0, 1)] }) is null, "Cross-document edit accepted");
        Check(Rename(new() { [uri] = [Edit(0, 2), Edit(1, 3)] }) is null, "Overlapping edits accepted");
        Check(Rename(new() { [uri] = [Edit(0, 0), Edit(0, 3)] })?.CompletionText == "replacementreplacement😀xyz",
            "An insertion preceding a replacement at the same position was rejected");
        Check(Rename(new() { [uri] = [Edit(0, 3), Edit(0, 0)] }) is null, "An insertion inside a consumed range was accepted");
        Check(Rename(new() { [uri] = [Edit(4, 5)] }) is null, "Edit splitting a surrogate pair accepted");
        var range = JsonSerializer.SerializeToElement(Edit(0, 3)).GetProperty("range");
        Check(LanguageActions.CanRename(range, document, 1)
            && LanguageActions.CanRename(JsonSerializer.SerializeToElement(new { range, placeholder = "abc" }), document, 1)
            && LanguageActions.CanRename(Parse("""{"defaultBehavior":true}"""), document, 1),
            "A valid prepareRename result was rejected");
        Check(!LanguageActions.CanRename(range, document, 7)
            && !LanguageActions.CanRename(Parse("""{"defaultBehavior":false}"""), document, 1)
            && !LanguageActions.CanRename(Parse("null"), document, 1)
            && !LanguageActions.CanRename(JsonSerializer.SerializeToElement(Edit(0, 4)).GetProperty("range"), document, 1),
            "Invalid prepareRename result was accepted");
        Check(!new LanguageCapabilities(Parse("""{"renameProvider":true}""")).PrepareRename,
            "A rename-only server was assumed to support prepareRename");
    }

    private static void VerifyPowerShellQueries()
    {
        var document = new LanguageDocument("untitled:alias.ps1", "gci; echo '😀'");
        var selection = new EditRange(0, 3);
        Check(LanguageActions.ExpandAlias(Parse("""{"text":"Get-ChildItem"}"""), document, selection).CompletionText
              == "Get-ChildItem; echo '😀'", "Expanding a selection replaced its surroundings");
        foreach (var invalid in new[] { "null", "{}", """{"text":"gci"}""", """{"text":"\u001b[H"}""", """{"text":"\ud800"}""" })
            Check(LanguageActions.ExpandAlias(Parse(invalid), document, selection) is null, "Invalid expansion was offered");
        Check(LanguageActions.ExpandAlias(Parse("""{"text":"a"}"""), document, new EditRange(0, 12)) is null,
            "An expansion split a surrogate pair");

        const string source = "function Get-A { function Get-B { param($Item) } }";
        var function = new LanguageDocument("untitled:help.ps1", source);
        var target = LanguageActions.CommentTarget(function, 10).Value;
        foreach (var invalid in new[] { "null", """{"content":["<#","oops"]}""",
                     """{"content":["<#","#>","Write-Output 1","#>"]}""", """{"content":["<#","\u0007","#>"]}""",
                     """{"content":["# heading","Write-Output 1","# end"]}""", """{"content":["<#",42,"#>"]}""" })
            Check(LanguageActions.CommentHelp(Parse(invalid), function, target) is null, "Invalid comment block was offered");
        Check(LanguageActions.CommentTarget(document, 1) is null, "A command was treated as a function definition");
        const string query = "Get-Date | Write-Output (Get-Item .)";
        Check(LanguageNavigation.Query(new(query, query.Length - 2, 1), "", NavigationKind.CommandHelp).Value == "Get-Item",
            "Nested command did not take precedence");
        foreach (var invalid in new[] { "*", @"\\server\files", "Get-Date; foo", "$env:PATH" })
            Check(LanguageNavigation.Query(new(query, 3, 1), invalid, NavigationKind.Commands) is null,
                "A non-command selection became a command query");
        var help = LanguageNavigation.Targets(NavigationKind.CommandHelp,
            Parse("""{"helpText":"Get-Item\r\n\u001b[31mSyntax\u001b[0m\nGet-Item"}"""), document);
        Check(help.Select(item => item.Label).SequenceEqual(new[] { "Get-Item", "Syntax", "Get-Item" })
            && help.All(item => item.Range is null), "Help lost repeated lines, retained terminal escapes, or changed input");
    }

    private static void VerifySignatureContext()
    {
        var capabilities = new LanguageCapabilities(Parse("""
            {"inlayHintProvider":{},"inlineValueProvider":true,
             "signatureHelpProvider":{"triggerCharacters":["("],"retriggerCharacters":[","]}}
            """));
        Check(capabilities.InlayHints && capabilities.InlineValues && capabilities.SignatureHelp
            && !new LanguageCapabilities(Parse("""{"inlayHintProvider":false}""")).InlayHints
            && !new LanguageCapabilities(Parse("{}")).InlineValues, "Invalid server capability detection");
        var before = new CompletionRequest("demo(", 5, 1);
        var after = new CompletionRequest("demo(,", 6, 2);
        Check(SignatureHelpContext.ForRequest(before, new("demo", 4, 0), capabilities, default)
            is { TriggerKind: 2, TriggerCharacter: "(", IsRetrigger: false }, "Initial signature trigger was lost");
        Check(SignatureHelpContext.ForRequest(after, before, capabilities, default)
            is { TriggerKind: 3, TriggerCharacter: null, IsRetrigger: false }, "Inactive signature used a retrigger character");
        JsonElement active = Parse("""
            {"signatures":[{"label":"demo(😀, value)","parameters":[{"label":[5,7]},{"label":[9,14],"documentation":"second"}]}],"activeParameter":1}
            """);
        var context = SignatureHelpContext.ForRequest(after, before, capabilities, active);
        Check(context is { TriggerKind: 2, IsRetrigger: true, TriggerCharacter: "," }
            && context.ActiveSignatureHelp.Field("activeParameter").Number() == 1, "Signature retrigger did not carry active help");
        Check(LanguageResults.Signature(active).EndsWith("\nvalue  second", StringComparison.Ordinal),
            "Signature help lost the active parameter label or documentation");
        var moved = SignatureHelpContext.ForRequest(new CompletionRequest(after.Text, 5, after.Revision), after, capabilities, active);
        Check(moved is { TriggerKind: 1, IsRetrigger: true, TriggerCharacter: null }, "Moving the cursor falsely reported typing a trigger");
    }

    private static void VerifyProtocol()
    {
        var directory = Directory.CreateTempSubdirectory("super-pwsh-lsp-test-");
        string script = Path.Combine(directory.FullName, "Server.ps1");
        try
        {
            File.WriteAllText(script, ServerScript);
            using var service = new LanguageService(script);
            var options = new EditorOptions();
            var results = Channel.CreateUnbounded<Insights>();
            void Publish(Insights result) => results.Writer.TryWrite(result);
            void Send(string text, long revision) => service.Update(new(text, text.Length, revision), directory.FullName, options, Publish);

            Insights Expect(long revision, Func<Insights, bool> condition)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    while (true)
                    {
                        Insights result = results.Reader.ReadAsync(deadline.Token).AsTask().GetAwaiter().GetResult();
                        Check(result.Revision <= revision, $"Received future revision {result.Revision} while waiting for {revision}");
                        if (result.Revision != revision) continue;
                        Check(result.Decorations.All(item => item.Text != "stale") && result.Diagnostics.All(issue => issue.Message != "stale"),
                            "Published cancelled results or diagnostics from another document");
                        if (condition(result)) return result;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Waiting for LSP revision {revision}. Server status: {service.Status}");
                }
            }

            var disabled = new EditorOptions { AutoSignatureHelp = false, InlayHints = false, InlineValues = false };
            service.UpdateDebugFrame(new("demo", 4, 0), directory.FullName, disabled,
                new LanguageDebugFrame(3, new EditRange(0, 4)), Publish);
            Expect(0, result => result.Completion is not null && result.Signature == "" && result.Decorations.Length == 0);
            Send("demo(", 1);
            Expect(1, result => result.Signature.Contains("first", StringComparison.Ordinal) && result.Completion is not null);
            service.UpdateDebugFrame(new("demo(,", 6, 2), directory.FullName, options,
                new LanguageDebugFrame(3, new EditRange(0, 4)), Publish);
            Insights decorated = Expect(2, result => result.Signature.Contains("second", StringComparison.Ordinal)
                && result.Decorations.Length == 2 && result.Completion is not null && result.Diagnostics.Length == 1);
            Check(decorated.Decorations.Select(item => item.Text).SequenceEqual(new[] { "name:", "$item = 42" }),
                "One LSP decoration response replaced another");

            Send("retire", 3);
            Expect(3, result => result.Completion is not null);
            Send("after", 4);
            Expect(4, result => result.Completion is not null && result.Decorations.Length == 0);
            service.Clear();
            Send("after", 5);
            Expect(5, result => result.Completion is not null && result.Diagnostics.Length == 1);

            service.RequestActions(new("demo", 4, 6), directory.FullName, options, 0, 4, Publish);
            var formatted = Expect(6, result => result.Actions is not null);
            Check(formatted.Actions.Items.Single().CompletionText == "demo()", "Formatting-only server lost its edit");
            service.RequestRename(new("demo", 2, 7), directory.FullName, options, "example", Publish);
            Check(Expect(7, result => result.Actions is not null).Actions.Items.Count == 0,
                "A rejected prepareRename must finish with no edits");
            Send("still ready", 8);
            Expect(8, result => result.Completion is not null);
            Check(service.PowerShellVersion == "7.6.1", "The host version was cancelled on a document change");
            service.RequestRename(new("old", 1, 9), directory.FullName, options, "fresh", Publish);
            Check(Expect(9, result => result.Actions is not null).Actions.Items.Single().CompletionText == "fresh",
                "Valid prepareRename did not lead to rename");
            service.RequestRename(new("old", 1, 10), directory.FullName, options, "legacy", Publish);
            Check(Expect(10, result => result.Actions is not null).Actions.Items.Single().CompletionText == "legacy",
                "A missing prepareRename method disabled ordinary rename");
            service.RequestRename(new("old", 1, 11), directory.FullName, options, "again", Publish);
            Check(Expect(11, result => result.Actions is not null).Actions.Items.Single().CompletionText == "again",
                "The missing method was retried");
            foreach (long revision in new long[] { 12, 13 })
            {
                service.RequestExpandAlias(new("gci", 3, revision), directory.FullName, options, default, Publish);
                Check(Expect(revision, result => result.Actions is not null).Actions.Items.Count == 0,
                    "An unsupported alias expansion must finish without edits");
            }
            service.Update(new("manual", 6, 14), directory.FullName, disabled, Publish);
            Expect(14, result => result.Completion is not null && result.Signature == "");
            service.RequestSignature();
            Expect(14, result => result.Signature.Contains("first") && result.Completion is not null);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private const string ServerScript = """
        $ErrorActionPreference = 'Stop'
        $source = [Console]::OpenStandardInput()
        $target = [Console]::OpenStandardOutput()
        $utf8 = [Text.Encoding]::UTF8
        $ascii = [Text.Encoding]::ASCII
        $uri = ''
        $added = -1
        $pending = $null
        $completion = $null
        $inlay = $null
        $prepared = 0
        $diagnostic = @{
            range = @{ start = @{ line = 0; character = 0 }; end = @{ line = 0; character = 1 } }
            severity = 2
            message = 'current'
        }
        function Send-Message([hashtable] $message) {
            $message.jsonrpc = '2.0'
            $body = $utf8.GetBytes(($message | ConvertTo-Json -Depth 20 -Compress))
            $header = $ascii.GetBytes("Content-Length: $($body.Length)`r`n`r`n")
            $target.Write($header, 0, $header.Length)
            $target.Write($body, 0, $body.Length)
            $target.Flush()
        }
        while ($true) {
            $header = [Text.StringBuilder]::new()
            do {
                $next = $source.ReadByte()
                if ($next -eq -1) { return }
                $null = $header.Append([char]$next)
            } until ($header.ToString().EndsWith("`r`n`r`n"))
            $length = [int]($header.ToString() -replace '^Content-Length:\s*(\d+)\s*$', '$1')
            $bytes = [byte[]]::new($length)
            $source.ReadExactly($bytes, 0, $length)
            $message = ConvertFrom-Json -AsHashtable ($utf8.GetString($bytes))
            $id = $message.id
            $parameters = $message.params
            switch -CaseSensitive ($message.method) {
                'initialize' {
                    $capabilities = $parameters.capabilities.textDocument
                    if (!$capabilities.signatureHelp.contextSupport -or !$capabilities.Contains('inlayHint') -or !$capabilities.Contains('inlineValue') -or
                        !$capabilities.rename.prepareSupport -or !$capabilities.completion.contextSupport) {
                        throw 'Missing client capabilities.'
                    }
                    Send-Message @{ id = $id; result = @{ capabilities = @{
                        completionProvider = @{ triggerCharacters = @('(') }
                        renameProvider = @{ prepareProvider = $true }
                        documentFormattingProvider = $true
                        semanticTokensProvider = @{ range = $true; legend = @{ tokenTypes = @('string') } }
                        inlayHintProvider = @{}
                        inlineValueProvider = $true
                        signatureHelpProvider = @{ triggerCharacters = @('('); retriggerCharacters = @(',') }
                    } } }
                }
                'textDocument/didOpen' {
                    $old = $uri
                    $uri = $parameters.textDocument.uri
                    $added++
                    if ($added -eq 2) {
                        Send-Message @{ id = $versionRequest; result = @{ version = '7.6.1' } }
                        $stale = $diagnostic.Clone()
                        $stale.message = 'stale'
                        Send-Message @{ method = 'textDocument/publishDiagnostics'; params = @{ uri = $old; diagnostics = @($stale) } }
                        Send-Message @{ method = 'textDocument/publishDiagnostics'; params = @{ uri = $uri; version = 2; diagnostics = @($stale) } }
                        Send-Message @{ id = $pending; result = @(@{ position = @{ line = 0; character = 0 }; label = 'stale' }) }
                    }
                    if ($added -in 2, 5) {
                        Send-Message @{ method = 'textDocument/publishDiagnostics'; params = @{ uri = $uri; version = 1; diagnostics = @($diagnostic) } }
                    }
                }
                '$/cancelRequest' {
                    if ($parameters.id -eq $pending) { $cancelled = $true }
                    if ($parameters.id -eq $versionRequest) { throw 'Version query belongs to the server.' }
                }
                'powerShell/getVersion' { $versionRequest = $id }
                'powerShell/expandAlias' {
                    if ($unsupportedAlias) { throw 'Repeated unsupported alias request.' }
                    $unsupportedAlias = $true
                    Send-Message @{ id = $id; error = @{ code = -32601; message = 'Method not found' } }
                }
                'textDocument/completion' {
                    $completionDocument = $parameters.textDocument.uri
                    if ($added -eq 1) {
                        if ($parameters.context.triggerKind -ne 2 -or $parameters.context.triggerCharacter -ne '(') { throw 'Invalid trigger character.' }
                        Send-Message @{ id = $id; result = @{ isIncomplete = $true; items = @() } }
                    }
                    elseif ($added -eq 2 -and $parameters.context.triggerKind -ne 3) { throw 'Incomplete completion was not retriggered.' }
                    elseif ($added -eq 3) { $completion = $id }
                    else { Send-Message @{ id = $id; result = @() } }
                }
                'textDocument/hover' { throw 'Undeclared hover request.' }
                'textDocument/semanticTokens/full' { throw 'Only range tokens are supported.' }
                'textDocument/codeAction' { throw 'Undeclared code action request.' }
                'textDocument/prepareRename' {
                    $prepared++
                    switch ($prepared) {
                        1 { Send-Message @{ id = $id; result = $null } }
                        2 { Send-Message @{ id = $id; result = @{ defaultBehavior = $true } } }
                        3 { Send-Message @{ id = $id; error = @{ code = -32601; message = 'Method not found' } } }
                        default { throw 'Repeated unsupported prepareRename.' }
                    }
                }
                'textDocument/rename' {
                    if ($prepared -lt 2) { throw 'Rename without a successful prepareRename.' }
                    $edit = @{ range = @{ start = @{line=0;character=0}; end = @{line=0;character=3} }; newText = $parameters.newName }
                    Send-Message @{ id = $id; result = @{ changes = @{ $uri = @($edit) } } }
                }
                'textDocument/formatting' {
                    Send-Message @{ id = $id; result = @(@{
                        range = @{ start = @{line = 0; character = 4}; end = @{line = 0; character = 4} }
                        newText = '()'
                    }) }
                }
                'textDocument/signatureHelp' {
                    if ($completionDocument -ne $parameters.textDocument.uri) {
                        throw 'PSES can cancel a signature sent before the completion for the same document.'
                    }
                    if ($added -eq 0) { throw 'Automatic signature help is disabled.' }
                    if ($added -eq 1 -and ($parameters.context.triggerKind -ne 2 -or $parameters.context.triggerCharacter -ne '(' -or $parameters.context.isRetrigger)) {
                        throw 'Wrong initial signature trigger.'
                    }
                    $active = 0
                    if ($added -eq 2) {
                        if (!$parameters.context.isRetrigger -or $parameters.context.triggerKind -ne 2 -or
                            $parameters.context.triggerCharacter -ne ',' -or !$parameters.context.activeSignatureHelp) {
                            throw 'Missing signature retrigger context.'
                        }
                        $active = 1
                    }
                    Send-Message @{ id = $id; result = @{
                        signatures = @(@{ label = 'demo(a, b)'; parameters = @(
                            @{ label = 'a'; documentation = 'first' }, @{ label = 'b'; documentation = 'second' }
                        ) })
                        activeParameter = $active
                    } }
                }
                'textDocument/inlayHint' {
                    if ($added -eq 1) { $pending = $id }
                    elseif ($added -eq 2) {
                        if (!$cancelled) { throw 'Previous inlay request was not cancelled.' }
                        $inlay = $id
                    }
                    elseif ($added -eq 3) {
                        Send-Message @{ id = $id; error = @{ code = -32601; message = 'Method not found' } }
                        Send-Message @{ id = $completion; result = @() }
                    }
                    else { throw 'Request sent after method was reported missing.' }
                }
                'textDocument/inlineValue' {
                    if ($added -ne 2 -or $parameters.context.frameId -ne 3 -or
                        $parameters.context.stoppedLocation.end.character -ne 4 -or $parameters.range.end.character -ne 6) {
                        throw 'Inline value request lacks a valid frame or range.'
                    }
                    Send-Message @{ id = $id; result = @(@{ range = $diagnostic.range; text = '$item = 42' }) }
                    Send-Message @{ id = $inlay; result = @(@{ position = @{ line = 0; character = 1 }; label = 'name:' }) }
                }
            }
        }
        """;
}
