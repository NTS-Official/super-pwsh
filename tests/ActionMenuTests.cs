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
        return "Code action preview, Escape, stale results, Enter, undo, rename, and literal-only refactors";
    }
}
