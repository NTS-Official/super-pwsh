using System.Management.Automation.Language;

namespace SuperPwsh;

internal sealed class SyntaxHighlighter
{
    private readonly Palette _palette;
    private readonly List<(int Start, int End, string Color, bool Error)> _spans = [];
    private readonly int _length;
    private Ink[]? _tokens;
    private Issue[]? _issues;
    private string?[]? _semantic;
    private bool[]? _underlines;

    public SyntaxHighlighter(string input, Palette? palette = null)
    {
        _palette = palette ?? Palette.Default;
        _length = input.Length;
        // Large literal pastes remain editable without running the parser on the input thread.
        if (input.Length is 0 or > 65536) return;
        try
        {
            Parser.ParseInput(input, out Token[] tokens, out ParseError[] errors);
            foreach (var token in tokens)
            {
                if (token.Kind == TokenKind.EndOfInput) break;
                int start = token.Extent.StartOffset, end = token.Extent.EndOffset;
                bool error = errors.Any(e => start < e.Extent.EndOffset && end > e.Extent.StartOffset);
                if (end > start) _spans.Add((start, end, error ? _palette["Error"] : GetTokenColor(token), error));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _spans.Clear(); }
    }

    // The renderer visits source offsets in ascending order, even for a clipped viewport.
    public string At(int offset, ref int index)
    {
        while (index < _spans.Count && _spans[index].End <= offset) index++;
        string? semantic = (uint)offset < (uint)_length ? _semantic?[offset] : null;
        if (semantic is "ValidCommand" or "InvalidCommand") return _palette[semantic];
        if (index < _spans.Count && _spans[index].Start <= offset && _spans[index].Error)
            return _spans[index].Color;
        if (semantic != null) return _palette[semantic];
        return index < _spans.Count && _spans[index].Start <= offset ? _spans[index].Color : _palette["Text"];
    }

    internal bool Underlined(int offset) => (uint)offset < (uint)_length && _underlines?[offset] == true;

    internal void SetHints(DisplayHints? hints)
    {
        if (_length is 0 or > 65536) return;
        if (!ReferenceEquals(_tokens, hints?.Tokens))
        {
            _tokens = hints?.Tokens;
            _semantic = _tokens is { Length: > 0 } ? new string?[_length] : null;
            if (_semantic != null)
            {
                foreach (Ink ink in _tokens!)
                {
                    string? role = ink.Kind switch
                    {
                        "command" or "function" or "method" or "cmdlet" => "Command",
                        "parameter" or "commandParameter" or "number" or "enumMember" => "Parameter",
                        "variable" or "keyword" or "type" or "typeParameter" or "class" or "namespace"
                            or "struct" or "enum" or "interface" or "property" => "Keyword",
                        "string" or "regexp" => "String",
                        "operator" => "Operator",
                        "comment" => "Muted",
                        _ => null
                    };
                    if (role != null && ink.Length > 0 && (uint)ink.Start < (uint)_length)
                        _semantic.AsSpan(ink.Start, Math.Min(ink.Length, _length - ink.Start)).Fill(role);
                }
                foreach (Ink ink in _tokens!)
                {
                    string? role = ink.Kind switch
                    {
                        "validCommand" => "ValidCommand",
                        "invalidCommand" => "InvalidCommand",
                        _ => null
                    };
                    if (role != null && ink.Length > 0 && (uint)ink.Start < (uint)_length)
                        _semantic.AsSpan(ink.Start, Math.Min(ink.Length, _length - ink.Start)).Fill(role);
                }
            }
        }
        if (!ReferenceEquals(_issues, hints?.Diagnostics))
        {
            _issues = hints?.Diagnostics;
            _underlines = _issues is { Length: > 0 } ? new bool[_length] : null;
            if (_underlines != null)
                foreach (Issue issue in _issues!)
                {
                    if (issue.Start < 0 || issue.Start > _length || issue.Length < 0) continue;
                    int start = Math.Min(issue.Start, _length - 1);
                    _underlines.AsSpan(start, Math.Clamp(issue.Length, 1, _length - start)).Fill(true);
                }
        }
    }

    private string GetTokenColor(Token token)
    {
        if ((token.TokenFlags & TokenFlags.CommandName) != 0)
            return _palette["Command"];
        if ((token.TokenFlags & TokenFlags.Keyword) != 0)
            return _palette["Keyword"];
        if ((token.TokenFlags & (TokenFlags.BinaryOperator | TokenFlags.UnaryOperator | TokenFlags.AssignmentOperator)) != 0)
            return _palette["Operator"];

        return token.Kind switch
        {
            TokenKind.Parameter => _palette["Parameter"],
            TokenKind.Number => _palette["Parameter"],
            TokenKind.StringLiteral or TokenKind.StringExpandable or TokenKind.HereStringLiteral or TokenKind.HereStringExpandable => _palette["String"],
            TokenKind.Variable or TokenKind.SplattedVariable => _palette["Keyword"],
            TokenKind.Comment => _palette["Muted"],
            TokenKind.Pipe or TokenKind.Semi or TokenKind.Ampersand => _palette["Operator"],
            _ => _palette["Text"],
        };
    }
}
