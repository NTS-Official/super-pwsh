namespace SuperPwsh;

internal enum ActionMode { Closed, TypingName, Waiting, Preview, Message }

internal sealed partial class LineEditor
{
    internal ActionMode ActionState { get; private set; }
    internal string RenameText { get; private set; } = "";
    internal string ActionPrompt => ActionState switch
    {
        ActionMode.TypingName => $"Rename (current input only) > {RenameText}▏",
        ActionMode.Waiting => "PSES…",
        ActionMode.Preview => _options.ShowPanelHeaders ? "" : "Code Actions",
        ActionMode.Message => _notice,
        _ => ""
    };
    private string _notice = "";

    private void CloseActions()
    {
        UndoPreview();
        Invalidate(request: false);
        Dismissed = true;
    }

    private void AppendName(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var name = RenameText + value;
        if (name.Length <= 128 && name.All(character => char.IsLetterOrDigit(character) || character is '_' or '-'))
            RenameText = name;
    }

    private bool ActionKey(KeyEventRecord key)
    {
        var code = key.wVirtualKeyCode;
        if (!key.Alt && !key.Shift && (key.Ctrl ? code == 190 : code is 113 or 114))
        {
            UndoPreview();
            _recall = null;
            Invalidate(request: false);
            if (string.IsNullOrWhiteSpace(Buffer.Text) || Buffer.Length > 65536) return true;
            _journal.BreakTyping();
            ActionState = code == 114 ? ActionMode.TypingName : ActionMode.Waiting;
            return true;
        }
        if (ActionState == ActionMode.Closed) return false;
        if (code == 27 || key.IsCtrl('C') || key.IsCtrl('Z'))
        {
            CloseActions();
            return true;
        }
        if (ActionState == ActionMode.TypingName)
        {
            if (code == 13 && RenameText.Length > 0 && (char.IsLetter(RenameText[0]) || RenameText[0] == '_'))
            {
                _revision++;
                ActionState = ActionMode.Waiting;
            }
            else if (code == 8 && RenameText.Length > 0) RenameText = RenameText[..^1];
            else if (key.IsCtrl('V')) AppendName(clipboard?.Read()?.TrimStart('$'));
            else if (!key.Alt && !key.Ctrl) AppendName(key.UnicodeChar.ToString());
            return true;
        }
        if (code is 13 or 9 && !key.Alt && !key.Ctrl && !key.Shift)
        {
            if (ActionState == ActionMode.Preview && Menu.HasSelection) Confirm();
            else if (ActionState == ActionMode.Message) CloseActions();
            return true;
        }
        if (ActionState == ActionMode.Preview && !key.Ctrl && !key.Alt)
        {
            bool moved = code switch
            {
                38 or 37 => Menu.PickPrevious(),
                40 or 39 => Menu.MoveRight() || Menu.PickCompletion(false),
                9 => Menu.PickPrevious(),
                _ => false
            };
            if (moved) { Preview(); return true; }
        }
        CloseActions();
        return false;
    }

    internal void ShowActions(CompletionSnapshot actions, string emptyMessage)
    {
        if (ActionState != ActionMode.Waiting || !actions.Matches(_revision, Buffer.Text, Buffer.Cursor)) return;
        var valid = actions.Validated() with { IsCodeAction = true };
        if (valid.Items.Count == 0)
        {
            ActionState = ActionMode.Message;
            _notice = emptyMessage;
            return;
        }
        ActionState = ActionMode.Preview;
        Publish(valid, false);
        Menu.PickCompletion(false);
        Preview();
    }
}
