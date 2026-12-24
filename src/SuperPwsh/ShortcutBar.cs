using System.Text;

namespace SuperPwsh;

internal static class ShortcutBar
{
    internal static string[] Build(EditorOptions options, LineEditor editor, int width, int availableRows)
    {
        if (!options.ShowHints || width < 9 || availableRows < 1) return [];
        var entries = new List<(string Key, string Caption)>();
        void Add(string action, string caption)
        {
            if (options.Bindings.Label(action) is { } key) entries.Add((key, caption));
        }

        var menu = editor.Menu;
        string navigation = options.LiveInsertOnNavigate ? "Preview" : "Select";
        switch (editor.ActionState)
        {
            case ActionMode.TypingName:
                Add("AcceptLine", "Preview");
                Add("Escape", "Cancel");
                Add("Backspace", "Erase");
                Add("Paste", "Paste");
                break;
            case ActionMode.Preview:
                Add("AcceptLine", "Apply");
                Add("Escape", "Cancel");
                Add("Down", "Next");
                Add("Up", "Previous");
                Add("Complete", "Apply");
                break;
            case ActionMode.Waiting:
                Add("Escape", "Cancel");
                break;
            case ActionMode.Message:
                Add("Escape", "Close");
                Add("AcceptLine", "Close");
                break;
            default:
                if (menu.HasSelection)
                {
                    Add("AcceptLine", editor.EnterRunsSelection ? "Run" : "Confirm");
                    Add("Escape", "Back");
                    Add("Complete", "Confirm");
                    Add("Down", navigation);
                    Add("Up", "Previous");
                    Add("PageDown", "Page");
                }
                else if (menu.Mode == MenuMode.HistoryList)
                {
                    if (menu.CurrentItemCount > 0) Add("Down", navigation);
                    Add("Escape", "Back");
                    Add("History", "Back");
                }
                else
                {
                    Add("Complete", "Complete");
                    Add("History", "History");
                    if (menu.Mode == MenuMode.CompletionGrid)
                    {
                        Add("Down", navigation);
                        Add("Escape", "Dismiss");
                    }
                    if (options.ShowTooltips) Add("Help", "Help");
                    Add("CodeActions", "Actions");
                    Add("Rename", "Rename");
                }
                Add("Undo", "Undo");
                Add("Redo", "Redo");
                Add("CopyOrCancel", editor.Buffer.HasSelection ? "Copy" : "Cancel");
                Add("Paste", "Paste");
                Add("DeleteToEnd", "Delete end");
                break;
        }

        int rows = Math.Min(availableRows, 2);
        int columns = Math.Max(1, Math.Min(width / 14, (entries.Count + rows) / rows));
        int stride = width / columns;
        entries.RemoveAll(item => item.Key.Length + item.Caption.Length + 2 > stride);
        int count = Math.Min(entries.Count, rows * columns - 1);
        entries.Insert(count, (@"^\", "Hints"));
        var lines = new string[Math.Min(rows, count + 1)];
        for (int row = 0; row < lines.Length; row++)
        {
            var line = new StringBuilder();
            for (int index = row; index <= count; index += rows)
            {
                var (key, caption) = entries[index];
                line.Append(options.Palette["Command"]).Append("\x1b[7m").Append(key).Append("\x1b[0m ")
                    .Append(options.Palette["Subtext"]).Append(caption).Append("\x1b[0m");
                if (index + rows <= count) line.Append(' ', stride - key.Length - caption.Length - 1);
            }
            lines[row] = line.ToString();
        }
        return lines;
    }
}
