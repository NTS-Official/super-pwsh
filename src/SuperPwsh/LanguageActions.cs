using System.Management.Automation;
using System.Text;
using System.Text.Json;

namespace SuperPwsh;

internal static class LanguageActions
{
    private const int DocumentLimit = 65536;

    internal static IEnumerable<CompletionItem> CodeActions(JsonElement result, LanguageDocument document)
    {
        foreach (JsonElement action in result.Elements().Take(64))
        {
            string title = Clean(action.Field("title").String());
            if (title.Length == 0 || action.Field("disabled").ValueKind == JsonValueKind.Object) continue;
            string kind = action.Field("kind").String();
            string label = kind.StartsWith("refactor", StringComparison.Ordinal) ? "Refactor" : "Quick fix";
            if (WorkspaceEdits(action.Field("edit"), document) is { } edits
                && Build(document, edits, $"{label}: {title}") is { } item)
                yield return item;
        }
    }

    internal static CompletionItem? Format(JsonElement result, LanguageDocument document)
        => Build(document, result, "Format PowerShell input");

    internal static CompletionItem? Rename(JsonElement result, LanguageDocument document, string name)
        => WorkspaceEdits(result, document) is { } edits ? Build(document, edits, $"Rename to {Clean(name)}") : null;

    private static JsonElement? WorkspaceEdits(JsonElement workspace, LanguageDocument document)
    {
        JsonElement changes = workspace.Field("changes");
        JsonElement documentChanges = workspace.Field("documentChanges");
        if (documentChanges.ValueKind == JsonValueKind.Array)
        {
            if (documentChanges.GetArrayLength() != 1
                || changes.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                return null;
            JsonElement entry = documentChanges[0];
            JsonElement target = entry.Field("textDocument");
            JsonElement version = target.Field("version");
            if (entry.Field("kind").ValueKind != JsonValueKind.Undefined
                || target.Field("uri").String() != document.Uri
                || (version.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && version.Number() != 1))
                return null;
            return entry.Field("edits");
        }

        if (changes.ValueKind != JsonValueKind.Object
            || documentChanges.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return null;
        using JsonElement.ObjectEnumerator targets = changes.EnumerateObject();
        if (!targets.MoveNext() || targets.Current.Name != document.Uri) return null;
        JsonElement edits = targets.Current.Value;
        return targets.MoveNext() ? null : edits;
    }

    private static CompletionItem? Build(LanguageDocument document, JsonElement changes, string title)
    {
        if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() is 0 or > 512
            || document.Text.Length > DocumentLimit)
            return null;
        var edits = new List<(EditRange Range, string Text)>(changes.GetArrayLength());
        int length = document.Text.Length;
        foreach (JsonElement change in changes.EnumerateArray())
        {
            JsonElement replacement = change.Field("newText");
            if (document.Range(change.Field("range")) is not { } range
                || replacement.ValueKind != JsonValueKind.String
                || change.Field("annotationId").ValueKind == JsonValueKind.String)
                return null;
            string insertion = LineBuffer.NormalizeNewlines(replacement.String());
            if (insertion.Length > DocumentLimit || insertion.Any(character => char.IsControl(character) && character is not ('\t' or '\n')))
                return null;
            length += insertion.Length - range.Length;
            if (length > DocumentLimit || length < 0) return null;
            edits.Add((range, insertion));
        }

        edits.Sort((left, right) => left.Range.Start.CompareTo(right.Range.Start));
        int offset = 0;
        int previousStart = -1;
        var output = new StringBuilder(length);
        foreach (var (range, insertion) in edits)
        {
            if (range.Start < offset || range.Start == previousStart) return null;
            output.Append(document.Text, offset, range.Start - offset);
            output.Append(insertion);
            offset = range.Start + range.Length;
            previousStart = range.Start;
        }
        output.Append(document.Text, offset, document.Text.Length - offset);
        string revised = output.ToString();
        return revised == document.Text ? null : new CompletionItem(revised, title, revised, CompletionResultType.Text,
            new EditRange(0, document.Text.Length));
    }

    private static string Clean(string text)
        => new string(TextWidth.WithoutSgr(text).Where(character => !char.IsControl(character)).Take(200).ToArray()).Trim();
}
