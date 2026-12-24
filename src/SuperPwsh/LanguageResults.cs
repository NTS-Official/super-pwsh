using System.Management.Automation;
using System.Text.Json;

namespace SuperPwsh;

internal sealed class LanguageDocument(string uri, string text)
{
    private readonly int[] _lineStarts = LineStarts(text);

    internal string Uri { get; } = uri;
    internal string Text { get; } = text;

    internal object Position(int offset)
    {
        int line = Array.BinarySearch(_lineStarts, offset);
        if (line < 0) line = ~line - 1;
        return new { line, character = Math.Min(offset - _lineStarts[line], LineLength(line)) };
    }

    internal EditRange? Range(int line, int column, int length)
    {
        if ((uint)line >= (uint)_lineStarts.Length || column < 0 || length < 0) return null;
        int lineLength = LineLength(line);
        if (column > lineLength || length > lineLength - column) return null;
        EditRange range = new(_lineStarts[line] + column, length);
        return range.Valid(Text) ? range : null;
    }

    internal EditRange? Range(JsonElement value)
    {
        var start = value.Field("start");
        var end = value.Field("end");
        if (Range(start.Field("line").Number(), start.Field("character").Number(), 0) is not { Start: var first }
            || Range(end.Field("line").Number(), end.Field("character").Number(), 0) is not { Start: var last }
            || last < first) return null;
        return new EditRange(first, last - first);
    }

    private int LineLength(int line)
    {
        int end = line + 1 < _lineStarts.Length ? _lineStarts[line + 1] : Text.Length;
        if (end > _lineStarts[line] && Text[end - 1] == '\n') end--;
        if (end > _lineStarts[line] && Text[end - 1] == '\r') end--;
        return end - _lineStarts[line];
    }

    private static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            if (text[index] is '\r' or '\n') starts.Add(index + 1);
        }
        return starts.ToArray();
    }
}

internal static class LanguageResults
{
    internal static JsonElement Field(this JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out JsonElement field) ? field : default;

    internal static string String(this JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    internal static int Number(this JsonElement value, int fallback = -1) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : fallback;

    internal static IEnumerable<JsonElement> Elements(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static Ink[] Tokens(JsonElement result, LanguageDocument document, string[] legend)
    {
        int[] data = result.Field("data").Elements().Select(value => value.Number()).ToArray();
        var tokens = new List<Ink>(data.Length / 5);
        int line = 0;
        int column = 0;
        for (int index = 0; index + 4 < data.Length; index += 5)
        {
            int lines = data[index];
            int columns = data[index + 1];
            int length = data[index + 2];
            int type = data[index + 3];
            if (lines < 0 || lines > int.MaxValue - line || columns < 0) break;
            line += lines;
            if (lines != 0) column = 0;
            if (columns > int.MaxValue - column) break;
            column += columns;
            if (length > 0 && (uint)type < (uint)legend.Length && document.Range(line, column, 0) is { } range
                && new EditRange(range.Start, length).Valid(document.Text))
                tokens.Add(new Ink(range.Start, length, legend[type]));
        }
        return tokens.ToArray();
    }

    internal static Issue[] Diagnostics(JsonElement parameters, LanguageDocument document)
    {
        var diagnostics = new List<Issue>();
        foreach (JsonElement value in parameters.Field("diagnostics").Elements())
        {
            if (document.Range(value.Field("range")) is not { } range) continue;
            string message = TextWidth.WithoutSgr(value.Field("message").String());
            if (message.Length != 0)
                diagnostics.Add(new Issue(range.Start, range.Length, message, value.Field("severity").Number(1)));
        }
        return diagnostics.ToArray();
    }

    internal static string Hover(JsonElement result) => FormatDocumentation(result.Field("contents"));

    internal static string Signature(JsonElement result)
    {
        JsonElement[] signatures = result.Field("signatures").Elements().ToArray();
        if (signatures.Length == 0) return "";
        int selected = result.Field("activeSignature").Number(0);
        if ((uint)selected >= (uint)signatures.Length) selected = 0;
        JsonElement signature = signatures[selected];
        string label = TextWidth.WithoutSgr(signature.Field("label").String()).Trim();
        int active = signature.Field("activeParameter").Number(result.Field("activeParameter").Number());
        var parameters = signature.Field("parameters").Elements().ToArray();
        if ((uint)active >= (uint)parameters.Length) return label;
        string docs = FormatDocumentation(parameters[active].Field("documentation"));
        return docs.Length == 0 ? label : label + "\n" + parameters[active].Field("label").String() + "  " + docs;
    }

    internal static CompletionSnapshot Completion(JsonElement result, LanguageDocument document, CompletionRequest request)
    {
        var items = new List<CompletionItem>();
        JsonElement candidates = result.ValueKind == JsonValueKind.Array ? result : result.Field("items");
        foreach (JsonElement candidate in candidates.Elements())
        {
            string label = TextWidth.WithoutSgr(candidate.Field("label").String());
            if (label.Length == 0 || candidate.Field("insertTextFormat").Number() == 2) continue;
            JsonElement edit = candidate.Field("textEdit");
            if (document.Range(edit.Field("range")) is not { } range) continue;
            string insertion = edit.Field("newText").String();
            if (insertion.Length == 0) continue;
            string tooltip = string.Join("\n", new[] { TextWidth.WithoutSgr(candidate.Field("detail").String()),
                FormatDocumentation(candidate.Field("documentation")) }.Where(value => value.Length != 0));
            CompletionResultType kind = candidate.Field("kind").Number() switch
            {
                2 or 5 or 10 => CompletionResultType.Property,
                3 => CompletionResultType.Command,
                6 when insertion.StartsWith('-') => CompletionResultType.ParameterName,
                6 => CompletionResultType.Variable,
                7 or 13 or 25 => CompletionResultType.Type,
                9 => CompletionResultType.Namespace,
                12 => CompletionResultType.ParameterValue,
                14 => CompletionResultType.Keyword,
                17 => CompletionResultType.ProviderItem,
                18 => CompletionResultType.History,
                19 => CompletionResultType.ProviderContainer,
                24 => CompletionResultType.ParameterName,
                _ => CompletionResultType.Text
            };
            items.Add(new CompletionItem(insertion, label, tooltip, kind, range));
        }
        return new CompletionSnapshot(request.Revision, request.Text, request.Cursor, request.Cursor, 0, items);
    }

    private static string FormatDocumentation(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return string.Join("\n", value.Elements().Select(FormatDocumentation).Where(part => part.Length != 0));
        string content = value.ValueKind == JsonValueKind.Object ? value.Field("value").String() : value.String();
        return string.Join("\n", TextWidth.WithoutSgr(content).Split('\n')
            .Where(line => !line.TrimStart().StartsWith("```", StringComparison.Ordinal))).Trim();
    }
}
