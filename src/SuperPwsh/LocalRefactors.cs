using System.Management.Automation;
using System.Management.Automation.Language;

namespace SuperPwsh;

internal static class LocalRefactors
{
    internal static CompletionSnapshot ForSelection(CompletionRequest request, int start, int end)
    {
        var items = new List<CompletionItem>();
        var text = request.Text;
        var result = new CompletionSnapshot(request.Revision, text, request.Cursor, 0, text.Length, items);
        var tree = Parser.ParseInput(text, out var tokens, out var errors);
        if (errors.Length > 0) return result;
        bool Target(Ast node) => node.Extent.StartOffset <= start && node.Extent.EndOffset >= end;
        if (tree.Find(node => node is StringConstantExpressionAst && Target(node), true) is StringConstantExpressionAst literal &&
            literal.StringConstantType is StringConstantType.DoubleQuoted or StringConstantType.SingleQuoted &&
            !literal.Value.Any(char.IsControl))
        {
            var quoted = literal.StringConstantType == StringConstantType.DoubleQuoted
                ? "'" + CodeGeneration.EscapeSingleQuotedStringContent(literal.Value) + "'"
                : "\"" + literal.Value.Replace("\u0060", "\u0060\u0060").Replace("$", "\u0060$").Replace("\"", "\u0060\"") + "\"";
            string changed = text[..literal.Extent.StartOffset] + quoted + text[literal.Extent.EndOffset..];
            var reparsed = Parser.ParseInput(changed, out _, out var issues);
            if (issues.Length == 0 && reparsed.Find(node => node is StringConstantExpressionAst value &&
                value.Extent.StartOffset == literal.Extent.StartOffset && value.Extent.Text == quoted &&
                value.Value == literal.Value, true) != null)
                items.Add(new(changed, "Convert string quotes", "Refactor · preserve literal value", CompletionResultType.Text));
        }
        if (tree.EndBlock.Statements is [PipelineAst { PipelineElements: [CommandAst command] }] &&
            Target(command) && command.GetCommandName() is { } name && name.Contains('-') &&
            command.InvocationOperator == TokenKind.Unknown && command.Redirections.Count == 0 &&
            text.Trim() == command.Extent.Text && !tokens.Any(token => token.Kind == TokenKind.Comment) &&
            ParameterTable(command) is { } table)
        {
            string changed = "$commandParams = @{\n" + table + "}\n" + command.CommandElements[0].Extent.Text + " @commandParams";
            items.Add(new(changed, "Splat parameters", "Refactor · creates $commandParams when run", CompletionResultType.Text));
        }
        return result;
    }

    private static string? ParameterTable(CommandAst command)
    {
        var elements = command.CommandElements;
        if (elements.Count < 5 || elements.Count % 2 == 0) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var table = new System.Text.StringBuilder();
        for (int index = 1; index < elements.Count; index += 2)
        {
            if (elements[index] is not CommandParameterAst { Argument: null } parameter ||
                !parameter.ParameterName.All(char.IsLetterOrDigit) || !names.Add(parameter.ParameterName)) return null;
            var value = elements[index + 1];
            if (value is not ConstantExpressionAst) return null;
            string expression = value is StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } bare
                ? "'" + CodeGeneration.EscapeSingleQuotedStringContent(bare.Value) + "'"
                : value.Extent.Text;
            table.Append("    ").Append(parameter.ParameterName).Append(" = ").Append(expression).Append('\n');
        }
        return table.ToString();
    }
}
