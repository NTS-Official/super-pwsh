using Terminal.Gui.Text;

namespace SuperPwsh;

internal static class TipPanel
{
    private const string Reset = "\x1b[0m";

    internal static List<string> Build(EditorOptions options, DisplayHints hints, CompletionItem? selected,
                                       int cursor, int width, int availableRows)
    {
        var lines = new List<string>();
        if (width < 3 || availableRows <= 0) return lines;
        int rowLimit = Math.Min(availableRows, hints.Expanded ? 8 : 3);
        bool ascii = options.GlyphMode == GlyphMode.Ascii;
        string indent = width >= 8 ? "  " : string.Empty;
        int columns = width - indent.Length - 1;
        string ellipsis = ascii ? "..." : "…";
        string separator = ascii ? " - " : " · ";
        var sections = new List<(string Text, string Color)>();
        var diagnostic = hints.Diagnostics.Where(issue => !string.IsNullOrWhiteSpace(issue.Message))
            .OrderByDescending(issue => cursor >= issue.Start && (long)cursor - issue.Start <= Math.Max(0, issue.Length))
            .ThenBy(issue => issue.Severity is >= 1 and <= 4 ? issue.Severity : 4);
        foreach (Issue issue in diagnostic.Take(hints.Expanded ? 2 : 1))
        {
            var (label, role) = issue.Severity switch
            {
                1 => ("Error", "Error"),
                2 => ("Warning", "DiagnosticWarning"),
                _ => ("Info", "DiagnosticInfo")
            };
            sections.Add((columns >= 14 ? label + separator + issue.Message : issue.Message, options.Palette[role]));
        }

        string candidate = selected?.ToolTip.Trim() ?? string.Empty;
        if (selected != null && (candidate == selected.ListItemText.Trim() || candidate == selected.CompletionText.Trim()))
            candidate = string.Empty;
        if (!options.ShowTooltips && hints.Expanded && hints.Signature.Length > 0)
            sections.Add((hints.Signature, options.Palette["Signature"]));
        if (options.ShowTooltips)
        {
            if (candidate.Length > 0) sections.Add((candidate, options.Palette["Tooltip"]));
            if (!string.IsNullOrWhiteSpace(hints.Signature) && hints.Signature.Trim() != candidate &&
                !(hints.Expanded && hints.Hover.Contains(hints.Signature, StringComparison.Ordinal)))
                sections.Add((hints.Signature, options.Palette["Signature"]));
            if (!string.IsNullOrWhiteSpace(hints.Hover) && hints.Hover.Trim() != candidate && hints.Hover.Trim() != hints.Signature.Trim())
                sections.Add((hints.Hover, options.Palette["Tooltip"]));
        }

        for (int index = 0; index < sections.Count && lines.Count < rowLimit; index++)
        {
            var (text, color) = sections[index];
            int budget = hints.Expanded ? Math.Max(1, rowLimit - lines.Count - (sections.Count - index - 1)) : 1;
            var formatted = new List<string>();
            foreach (string part in TextWidth.WithoutSgr(text).ReplaceLineEndings("\n").Split('\n'))
            {
                string safe = TextWidth.SingleLine(part, ascii).Trim();
                if (safe.Length == 0) continue;
                safe = InputLayout.ClipCells(safe, columns * (budget + 2), ellipsis);
                foreach (string line in TextFormatter.WordWrapText(safe, columns))
                {
                    if (formatted.Count > budget) break;
                    formatted.Add(line);
                }
                if (formatted.Count > budget) break;
            }
            for (int row = 0; row < Math.Min(budget, formatted.Count); row++)
            {
                bool more = row == budget - 1 && formatted.Count > budget;
                string line = more
                    ? InputLayout.ClipCells(formatted[row] + ellipsis, columns, ellipsis)
                    : InputLayout.ClipCells(formatted[row], columns, ellipsis);
                if (line.Length != 0) lines.Add(indent + color + line + Reset);
            }
        }
        return lines;
    }
}
