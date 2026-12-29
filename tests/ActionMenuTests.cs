using static SuperPwsh.Tests.Phase1A;

namespace SuperPwsh.Tests;

public static class ActionMenuTests
{
    public static string Replay()
    {
        var options = new EditorOptions { HistoryMode = HistoryMode.Disabled, EnterBehaviorWhenSelected = EnterBehavior.ConfirmAndExecute };
        var editor = new LineEditor(new HistoryStore(options: options), options: options);
        const string command = "Get-ChildItem -Path 'src' -Filter '*.cs'";
        Type(editor, command);
        Press(editor, 190, ctrl: true);
        Check(editor.ActionState == ActionMode.Waiting, "Ctrl+. did not open actions");
        var snapshot = LocalRefactors.ForSelection(editor.Document, command.Length, command.Length);
        Check(snapshot.Items.Count == 2, "Expected quote conversion and parameter splatting");
        editor.ShowActions(snapshot, "");
        Check(editor.Buffer.Text.EndsWith("\"*.cs\""), "String preview missing");
        Press(editor, Down);
        Check(editor.Buffer.Text.Contains("@commandParams"), "Splat preview missing");
        Press(editor, Esc);
        Check(editor.Buffer.Text == command && !editor.Finished, "Esc lost original command");
        Press(editor, 113);
        editor.ShowActions(snapshot, "");
        Check(editor.ActionState == ActionMode.Waiting, "Stale actions accepted");
        Press(editor, Enter);
        Check(!editor.Finished, "Enter executed a pending code action");
        editor.ShowActions(LocalRefactors.ForSelection(editor.Document, 0, command.Length), "");
        Press(editor, Enter);
        Check(editor.Buffer.Text.Contains("@commandParams") && !editor.Finished, "Action confirmed and executed");
        Press(editor, 'Z', ctrl: true);
        Check(editor.Buffer.Text == command, "Undo failed after applying action");
        Press(editor, 114);
        Type(editor, "NewName");
        Press(editor, Enter);
        Check(editor.RenameText == "NewName" && editor.ActionState == ActionMode.Waiting && editor.Buffer.Text == command, "Rename changed document");
        Press(editor, Esc);
        var interpolated = new CompletionRequest("Write-Output \"$env:USERPROFILE\"", 16, 1);
        Check(LocalRefactors.ForSelection(interpolated, 16, 16).Items.Count == 0, "Converted an interpolated string");
        ReplayNavigation(options);
        ReplayPowerShell(options);
        ReplayDisabledServer();
        return "Code action previews, navigation and formatting shortcuts, cancellation, stale actions, and undo";
    }

    private static void ReplayDisabledServer()
    {
        using var session = new EditorSession();
        session.Configure("""{"LanguageServerEnabled":false,"HistoryMode":"Disabled","Language":"en-US"}""");
        var options = session.Options;
        var editor = new LineEditor(new HistoryStore(options: options), options: options);
        using var engine = new CompletionEngine();
        using var signal = new AutoResetEvent(false);
        var hints = new LineHints(editor, options, signal);
        const string command = "Write-Output 'hello'";
        Type(editor, command);
        foreach (var (key, ctrl, shift) in new[] { (114, false, false), (123, false, false), (119, false, true),
            (115, false, true), (112, false, true), (113, false, true), (113, true, false), (120, false, false) })
        {
            Press(editor, key, ctrl, shift);
            Check(editor.ActionState == ActionMode.Message && editor.ActionPrompt == options.Ui["LanguageServerDisabled"],
                $"Server-only key {key} waited for a disabled server");
            Press(editor, Esc);
        }
        Press(editor, 113);
        hints.Update(engine, null!, Environment.CurrentDirectory);
        hints.Refresh();
        Check(editor.ActionState == ActionMode.Preview && editor.Buffer.Text == "Write-Output \"hello\"",
            "Disabled language service lost the local quote conversion");
        Press(editor, Esc);
        Check(editor.Buffer.Text == command, "Local refactor cancellation lost the draft");
        hints.Close();
    }

    private static void ReplayPowerShell(EditorOptions options)
    {
        var history = new HistoryStore(options: options);
        var editor = new LineEditor(history, options: options);
        var vt = new VtInputDecoder(editor);
        Type(editor, "gci");
        foreach (char ch in "\x1b[1;2Q") vt.Feed(Key(0, ch), out _);
        Check(editor.Action.IsExpandAlias && editor.ActionState == ActionMode.Waiting, "Shift+F2 did not request alias expansion");
        editor.ShowActions(new CompletionSnapshot(editor.Document.Revision, "gci", 3, 0, 3,
            [new("Get-ChildItem", "Expand aliases", "", System.Management.Automation.CompletionResultType.Text)]), "");
        Press(editor, Enter);
        Check(!editor.Finished && editor.Buffer.Text == "Get-ChildItem", "Alias expansion submitted the command");
        Press(editor, 'Z', ctrl: true);
        Check(editor.Buffer.Text == "gci", "Alias expansion was not a single undoable edit");
        Press(editor, 114);
        Type(editor, "part");
        editor.ShowActions(new CompletionSnapshot(editor.Document.Revision, "gci", 3, 0, 3, []), "Cannot rename");
        Type(editor, "ial");
        Check(editor.ActionState == ActionMode.Message && editor.ActionPrompt == "Cannot rename" && editor.Buffer.Text == "gci",
            "A delayed rejection leaked part of a proposed name into the input");
        Press(editor, Esc);
        foreach (char ch in "\x1b[1;5Q") vt.Feed(Key(0, ch), out _);
        Check(editor.Action.IsCommentHelp && editor.ActionState == ActionMode.Waiting, "Ctrl+F2 did not request comment help");
        foreach (var (sequence, kind) in new[]
        {
            ("\x1b[1;2P", NavigationKind.CommandHelp), ("\x1b[20~", NavigationKind.Commands),
            ("\x1b[20;2~", NavigationKind.ModuleDetails)
        })
        {
            foreach (char ch in sequence) vt.Feed(Key(0, ch), out _);
            Check(editor.Navigation == kind && editor.ActionState == ActionMode.Waiting, $"VT did not recognize {kind}");
            editor.ShowNavigation(Enumerable.Range(0, 20).Select(i => new NavigationTarget($"Row {i}", "detail", null)).ToArray(), "");
            new TerminalRenderer(options, history).BuildPanels(editor, 60, 12, 1);
            Press(editor, 34);
            Check(editor.NavigationIndex == editor.Menu.VisibleRows, $"PageDown skipped rows in {kind}");
            Press(editor, 35);
            Check(editor.NavigationIndex == 19, $"End did not reach last row in {kind}");
            Press(editor, 36);
            Press(editor, Enter);
            Check(editor.NavigationIndex == 0 && !editor.Finished && editor.Buffer.Text == "gci", $"Read-only {kind} changed the input");
            Press(editor, Esc);
        }
        var disabled = new LineEditor(history, options: new EditorOptions { LanguageServerEnabled = false });
        Type(disabled, "gci");
        Press(disabled, 113, shift: true);
        Check(disabled.ActionState == ActionMode.Message && disabled.Buffer.Text == "gci", "Disabled PSES accepted an alias request");
    }

    private static void ReplayNavigation(EditorOptions options)
    {
        var history = new HistoryStore(options: options);
        var editor = new LineEditor(history, options: options);
        const string command = "Write-Output 'hello'";
        var local = new NavigationTarget("hello", "Current input", new EditRange(13, 7));
        var external = new NavigationTarget("Other", "Other.ps1:5", null);
        Type(editor, command);
        Press(editor, Left, shift: true);
        Press(editor, 123, shift: true);
        Check(editor.Navigation == NavigationKind.References && editor.ActionState == ActionMode.Waiting, "Shift+F12 did not request references");
        editor.ShowNavigation([local, external], "");
        var renderer = new TerminalRenderer(options, history);
        Press(editor, Down);
        var (visible, rows, shortcuts) = renderer.BuildPanels(editor, 60, 6, 1);
        string details = TextWidth.WithoutSgr(string.Join("\n", rows));
        Check(details.Contains("Other") && details.Contains("Other.ps1:5") && visible + rows.Count + shortcuts.Length <= 6,
            "Navigation did not draw the selected result and its details");
        Press(editor, Enter);
        Check(editor.ActionState == ActionMode.Preview && editor.Buffer.SelectedText == "'" && editor.Buffer.Text == command && !editor.Finished,
            "Confirming an external reference changed the draft or selection");
        Press(editor, Esc);
        Check(editor.ActionState == ActionMode.Closed && editor.Navigation == NavigationKind.None && editor.Buffer.SelectedText == "'",
            "Escape lost the draft selection");
        Press(editor, 123, shift: true);
        editor.ShowNavigation([local, external], "");
        Press(editor, Right);
        Press(editor, Up);
        Press(editor, Enter);
        Check(editor.Buffer.Cursor == 13 && !editor.Buffer.HasSelection && !editor.Finished, "Confirming a local reference did not move the caret");
        Press(editor, 35);
        Press(editor, 123);
        editor.ShowNavigation([local], "");
        Check(editor.ActionState == ActionMode.Closed && editor.Buffer.Cursor == 13 && !editor.Buffer.HasSelection,
            "Single local definition did not jump directly to the target");
        Press(editor, 117);
        editor.ShowNavigation([local], "");
        Press(editor, Tab);
        Check(editor.Buffer.SelectedText == "'hello'" && editor.Buffer.Text == command && !editor.Finished, "Folding range did not select the original text");
        Press(editor, 119, shift: true);
        Check(editor.FormatRequested && editor.ActionState == ActionMode.Waiting && editor.Buffer.SelectedText == "'hello'",
            "Shift+F8 did not request formatting with the original selection");
        var request = editor.Document;
        editor.ShowActions(new CompletionSnapshot(request.Revision, request.Text, request.Cursor, 13, 7,
            [new("\"hello\"", "Format", "", System.Management.Automation.CompletionResultType.Text)]), "");
        Press(editor, Enter);
        Check(editor.Buffer.Text == "Write-Output \"hello\"" && !editor.Finished && !editor.FormatRequested,
            "Format preview did not confirm as an edit");
        Press(editor, 'Z', ctrl: true);
        Check(editor.Buffer.Text == command && editor.Buffer.SelectedText == "'hello'", "Undo lost the original formatting selection");

        var vtEditor = new LineEditor(history, options: options);
        var vt = new VtInputDecoder(vtEditor);
        foreach (char ch in "\x1b[1;2S") vt.Feed(Key(0, ch), out _);
        Check(vtEditor.Navigation == NavigationKind.WorkspaceSymbols, "VT Shift+F4 did not request workspace symbols from an empty prompt");
        vtEditor.ShowNavigation([], "No results");
        Check(vtEditor.ActionState == ActionMode.Message && vtEditor.ActionPrompt == "No results", "Empty navigation result not shown");
        Press(vtEditor, Esc);
        Type(vtEditor, command);
        foreach (var (sequence, expected) in new[]
        {
            ("\x1bOS", NavigationKind.Symbols), ("\x1b[24~", NavigationKind.Definition), ("\x1b[24;2~", NavigationKind.References),
            ("\x1b[17~", NavigationKind.FoldingRanges), ("\x1b[18~", NavigationKind.CodeLens)
        })
        {
            foreach (char ch in sequence) vt.Feed(Key(0, ch), out _);
            Check(vtEditor.Navigation == expected && vtEditor.ActionState == ActionMode.Waiting, $"VT did not recognize {expected}");
        }
        foreach (char ch in "\x1b[19;2~") vt.Feed(Key(0, ch), out _);
        Check(vtEditor.FormatRequested && vtEditor.ActionState == ActionMode.Waiting && !vtEditor.Buffer.HasSelection,
            "VT Shift+F8 did not request whole-input formatting");

        using var session = new EditorSession();
        session.Configure("""{"KeyMap":{"Ctrl+G":"References","Shift+F12":"Ignore","F9":"FormatSelection"}}""");
        var remapped = new LineEditor(history, options: session.Options);
        Type(remapped, command);
        Press(remapped, 123, shift: true);
        Check(remapped.ActionState == ActionMode.Closed, "Custom binding did not replace Shift+F12");
        Press(remapped, 'G', ctrl: true);
        Check(remapped.Navigation == NavigationKind.References, "Remapped Ctrl+G did not request references");
        Press(remapped, 120);
        Check(remapped.FormatRequested && remapped.Navigation == NavigationKind.None, "Remapped F9 did not request formatting");
    }
}
