namespace SuperPwsh;

internal sealed class LineHints(LineEditor editor, EditorOptions options, AutoResetEvent wake)
{
    private readonly object _gate = new();
    private CompletionRequest _document;
    private Insights? _local, _remote;
    private CompletionSnapshot? _merged;
    private long _showAt = long.MaxValue;
    private bool _changed;
    private bool _closed;

    internal void PublishLocal(Insights result) => Publish(result, ref _local);
    internal void PublishRemote(Insights result) => Publish(result, ref _remote);
    private void Publish(Insights result, ref Insights? destination)
    {
        lock (_gate)
        {
            if (_closed || result.Revision != _document.Revision || result.Cursor != _document.Cursor ||
                result.Text != _document.Text) return;
            destination = result;
            _changed = true;
            wake.Set();
        }
    }

    internal void Close()
    {
        lock (_gate) _closed = true;
    }

    internal void Update(CompletionEngine engine, LanguageService? language, string cwd)
    {
        var next = editor.Document;
        if (editor.Finished || next == _document) return;
        lock (_gate)
        {
            _document = next;
            _local = _remote = null;
            _merged = null;
            _changed = true;
        }
        _showAt = Environment.TickCount64 + options.HoverDelay;
        if (string.IsNullOrWhiteSpace(next.Text) || next.Text.Length > 65536)
        {
            language?.Clear();
            return;
        }
        engine.Inspect(next);
        language?.Update(next, cwd, options, PublishRemote);
    }

    internal bool Refresh()
    {
        bool changed;
        lock (_gate)
        {
            if (_remote?.Completion is { Items.Count: > 0 } completion && !ReferenceEquals(_merged, completion))
            {
                _merged = completion;
                editor.Merge(completion);
            }
            changed = _changed;
            _changed = false;
        }
        if (Environment.TickCount64 < _showAt) return changed;
        _showAt = long.MaxValue;
        return true;
    }

    internal DisplayHints Compose()
    {
        Insights? local, remote;
        lock (_gate) { local = _local; remote = _remote; }
        editor.TipVisible = false;
        if (editor.Buffer.Text != _document.Text || editor.Menu.Mode == MenuMode.HistoryList)
            return new([], [], "", "", editor.Expanded, "");
        Ink[] colors = options.SemanticHighlighting ? [.. remote?.Tokens ?? [], .. local?.Tokens ?? []] : [];
        Issue[] issues = !options.Diagnostics || editor.Dismissed ? [] :
            (local?.Diagnostics ?? []).Concat(remote?.Diagnostics ?? []).DistinctBy(issue => (issue.Start, issue.Message)).ToArray();
        bool help = (editor.Expanded || _showAt == long.MaxValue) && options.ShowTooltips && !editor.Dismissed && !editor.Menu.HasSelection;
        string hover = remote?.Hover is { Length: > 0 } text ? text : local?.Hover ?? "";
        if (local?.Hover.StartsWith('-') == true && !hover.StartsWith(local.Hover, StringComparison.OrdinalIgnoreCase))
            hover = local.Hover + "\n" + hover;
        string signature = remote?.Signature is { Length: > 0 } label ? label : local?.Signature ?? "";
        editor.TipVisible = issues.Length > 0 || help && (signature.Length > 0 || hover.Length > 0);
        return new(colors, issues, help ? hover : "", help ? signature : "", editor.Expanded, editor.Prediction);
    }
}
