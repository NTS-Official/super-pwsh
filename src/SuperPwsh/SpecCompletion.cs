using System.Management.Automation;
using System.Management.Automation.Language;

namespace SuperPwsh;

internal record NativePathHint
{
    private NativePathHint() { }
    internal sealed record Lookup(string Prefix, EditRange Range) : NativePathHint;
    internal static readonly NativePathHint Suppress = new();
}

internal static class SpecCompletion
{
    internal static NativePathHint? Add(IReadOnlyDictionary<string, CliSpec> specs, CompletionRequest request, List<CompletionItem> items)
    {
        if (specs.Count == 0 || request.Cursor <= 0 || request.Cursor > request.Text.Length) return null;
        var command = CommandAtCursor(request);
        if (command?.GetCommandName() is not { } commandName) return null;
        var head = command.CommandElements[0].Extent;
        if (request.Cursor <= head.EndOffset)
        {
            string prefix = request.Text[head.StartOffset..request.Cursor];
            if (prefix.Length == 0) return null;
            foreach (var spec in specs.Values.Distinct())
            {
                string name = spec.ExecutableOnly ? spec.Name + ".exe" : spec.Name;
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name != head.Text && items.Count < 64)
                    items.Add(new(name, name, spec.Description, CompletionResultType.Command,
                        new(head.StartOffset, head.EndOffset - head.StartOffset)));
            }
            return null;
        }

        commandName = commandName[(commandName.LastIndexOfAny(['\\', '/']) + 1)..];
        bool executable = commandName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (executable) commandName = commandName[..^4];
        if (!specs.TryGetValue(commandName, out var root) || (root.ExecutableOnly && !executable)) return null;

        var scope = new CliScope(root);
        int offset = request.Cursor;
        string raw = "";
        for (int index = 1; index < command.CommandElements.Count; index++)
        {
            var element = command.CommandElements[index];
            var extent = element.Extent;
            if (extent.StartOffset > request.Cursor) break;
            if (element is not (ConstantExpressionAst or CommandParameterAst { Argument: null or ConstantExpressionAst })
                || extent.Text.Contains('\u0060') || extent.Text == "--%") return null;
            if (request.Cursor <= extent.EndOffset)
            {
                offset = extent.StartOffset;
                raw = extent.Text;
                break;
            }
            string word = element is StringConstantExpressionAst literal ? literal.Value : extent.Text;
            if (!scope.Accept(word, specs)) return null;
        }

        int caret = request.Cursor - offset;
        var value = scope.Pending?.Option;
        var (attachedFlag, separator) = scope.RecognizesOptions && value == null ? scope.ParseFlag(raw) : (null, -1);
        char suffix = '\0';
        if (separator >= 0)
        {
            if (caret <= separator)
            {
                suffix = raw[separator];
                raw = raw[..(separator + 1)];
            }
            else
            {
                if (attachedFlag?.Option is not { TakesValue: true } attachedValue) return null;
                value = attachedValue;
                offset += separator + 1;
                caret -= separator + 1;
                raw = raw[(separator + 1)..];
            }
        }
        string prefixSource = suffix == '\0' ? raw : raw[..^1];
        var range = new EditRange(offset, raw.Length);
        if (!LiteralPrefix(prefixSource, caret, out string prefixText, out bool quoted)) return null;

        void Offer(string name, string description, CompletionResultType type, char attachedSeparator = '\0')
        {
            if (items.Count >= 64 || !name.StartsWith(prefixText, scope.Spec.Comparison)) return;
            string insertion = type == CompletionResultType.ParameterName && !quoted ? name : Encode(name, quoted);
            if (attachedSeparator != '\0' && insertion[^1] != attachedSeparator) insertion += attachedSeparator;
            if (insertion != raw || caret < raw.Length) items.Add(new(insertion, name, description, type, range));
        }

        if (value != null)
        {
            foreach (string choice in value.Choices) Offer(choice, value.Description, CompletionResultType.ParameterValue);
            if (value.Choices.Length != 0) return NativePathHint.Suppress;
            return value.Value == "path" ? new NativePathHint.Lookup(prefixText, range) : null;
        }

        if (scope.RecognizesOptions)
        {
            if (scope.PositionalIndex == 0 && suffix == '\0')
                foreach (var child in scope.Node.Subcommands)
                    foreach (var name in child.Aliases.Prepend(child.Name))
                        Offer(name, child.Description, CompletionResultType.ParameterValue);

            foreach (var flag in scope.Node.EffectiveOptions)
            {
                if (items.Count >= 64) break;
                if (!flag.Spelling.StartsWith(prefixText, scope.Spec.Comparison)) continue;
                if (!scope.OfferFlag(flag)) continue;
                if (suffix != '\0' && (!flag.Option.TakesValue || (flag.AttachedOnly && flag.Spelling[^1] != suffix))) continue;
                Offer(flag.Spelling, flag.Option.Description, CompletionResultType.ParameterName, suffix);
            }
        }

        if (scope.RecognizesOptions && scope.LooksLikeOption(prefixText)) return null;
        var positional = scope.Positional;
        if (positional is { Choices.Length: > 0 })
        {
            foreach (string choice in positional.Choices) Offer(choice, positional.Description, CompletionResultType.ParameterValue);
            return NativePathHint.Suppress;
        }
        if ((positional?.Value ?? scope.Node.Argument) != "path") return null;
        if (!scope.Node.ShowPathsOnEmpty && !scope.EndOfOptions && scope.PositionalIndex == 0 && raw.Length == 0)
            return NativePathHint.Suppress;
        return new NativePathHint.Lookup(prefixText, range);
    }

    private static CommandAst? CommandAtCursor(CompletionRequest request)
    {
        var ast = Parser.ParseInput(request.Text, out var tokens, out _);
        if (tokens.Any(token => token.Kind == TokenKind.Comment && token.Extent.StartOffset <= request.Cursor &&
            request.Cursor <= token.Extent.EndOffset)) return null;
        CommandAst? result = null;
        foreach (CommandAst command in ast.FindAll(node => node is CommandAst, true))
        {
            int start = command.Extent.StartOffset, end = command.Extent.EndOffset;
            if (start > request.Cursor ||
                (end < request.Cursor && request.Text.AsSpan(end, request.Cursor - end).ContainsAnyExcept(' ', '\t'))) continue;
            if (result == null || start > result.Extent.StartOffset) result = command;
        }
        return result is { Redirections.Count: 0, CommandElements.Count: > 0 } ? result : null;
    }

    private static bool LiteralPrefix(string raw, int caret, out string prefix, out bool quoted)
    {
        quoted = raw.Length > 0 && raw[0] is '\'' or '"';
        if (!quoted)
        {
            prefix = raw[..caret];
            return raw.IndexOfAny(['\'', '"', '\u0060', '$']) < 0;
        }
        char quote = raw[0];
        int end = raw.Length > 1 && raw[^1] == quote ? raw.Length - 1 : raw.Length;
        prefix = raw[1..Math.Clamp(caret, 1, end)];
        if (quote == '\'')
        {
            prefix = prefix.Replace("''", "'");
            return true;
        }
        return !raw.Contains('$') && !raw.Contains('\u0060');
    }

    private static string Encode(string value, bool quoted) =>
        !quoted && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-' or '/' or '\\' or ':')
            ? value : "'" + CodeGeneration.EscapeSingleQuotedStringContent(value) + "'";

    private sealed class CliScope(CliSpec root)
    {
        private static readonly HashSet<string> PythonTools = new(StringComparer.Ordinal)
            { "pip", "pipx", "pytest", "uvicorn", "flask", "fastapi", "twine" };

        private readonly HashSet<CliOption> _used = [];
        private readonly HashSet<CliOption> _excluded = [];
        public CliSpec Spec { get; private set; } = root;
        public CliNode Node { get; private set; } = root;
        public CliFlag? Pending { get; private set; }
        public int PositionalIndex { get; private set; }
        public bool EndOfOptions { get; private set; }
        public bool RecognizesOptions => !EndOfOptions && !(Node.StopAtPositional && PositionalIndex > 0);
        public CliPositional? Positional => PositionalIndex < Node.Positionals.Length ? Node.Positionals[PositionalIndex]
            : Node.Positionals.LastOrDefault() is { Repeatable: true } repeated ? repeated : null;

        public bool Accept(string word, IReadOnlyDictionary<string, CliSpec> specs)
        {
            if (Pending is { } pending)
            {
                Pending = null;
                if (Spec.Name != "python" || pending.Spelling != "-m") return true;
                if (!PythonTools.Contains(word) || !specs.TryGetValue(word, out var module)) return false;
                Spec = module;
                Node = module;
                _used.Clear();
                _excluded.Clear();
                return true;
            }
            if (RecognizesOptions)
            {
                if (word == "--")
                {
                    EndOfOptions = true;
                    return true;
                }
                if (PositionalIndex == 0 && Node.Children.TryGetValue(word, out var child))
                {
                    Node = child;
                    return true;
                }
                var (flag, separator) = ParseFlag(word);
                if (flag != null)
                {
                    _used.Add(flag.Option);
                    foreach (string exclusion in flag.Option.Excludes)
                        if (Node.Flags.TryGetValue(CliOption.Key(exclusion), out var excluded)) _excluded.Add(excluded.Option);
                    if (flag.Option.TakesValue && (!flag.AttachedOnly && separator < 0 ||
                        flag.SeparateValue && separator == word.Length - 1)) Pending = flag;
                    return true;
                }
                if (LooksLikeOption(word)) return false;
            }
            if (!EndOfOptions && Node.Children.Count > 0 && Node.Argument == null && Positional == null) return false;
            PositionalIndex++;
            return true;
        }

        public (CliFlag? Flag, int Separator) ParseFlag(string word)
        {
            if (Node.Flags.TryGetValue(word, out var exact)) return (exact, -1);
            for (int index = 1; index < word.Length; index++)
            {
                char delimiter = word[index];
                if (delimiter is not ('=' or ':') || !Node.Flags.TryGetValue(word[..index], out var flag)) continue;
                if (flag.AttachedOnly && flag.Spelling[^1] != delimiter) continue;
                if (!flag.AttachedOnly && (delimiter == ':' ? flag.Spelling[0] != '/' : flag.Spelling[0] != '-')) continue;
                return (flag, index);
            }
            return (null, -1);
        }

        public bool LooksLikeOption(string word) =>
            word.StartsWith('-') || (Node.SlashOptions && word.StartsWith('/') && word.AsSpan(1).IndexOfAny('/', '\\') < 0);

        public bool OfferFlag(CliFlag flag)
        {
            var option = flag.Option;
            if (!option.Repeatable && _used.Contains(option)) return false;
            return !_excluded.Contains(option) &&
                !option.Excludes.Any(key => Node.Flags.TryGetValue(CliOption.Key(key), out var other) && _used.Contains(other.Option));
        }
    }
}
