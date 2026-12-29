namespace SuperPwsh

open System
open System.Collections.Generic
open System.Globalization
open System.Linq
open System.Management.Automation

[<Sealed; AllowNullLiteral>]
type internal CompletionGridView(snapshot: CompletionSnapshot, ascii: bool) =
    // Only a displayed whole-command edit represents the same row as a history entry.
    let historyLine (item: CompletionItem) =
        if item.ResultType = CompletionResultType.History &&
           snapshot.RangeOf(item) = { Start = 0; Length = snapshot.InputText.Length } &&
           item.ListItemText = item.CompletionText then LineBuffer.NormalizeNewlines(item.CompletionText)
        else null

    let typedPrefix (line: string) =
        if line.StartsWith(snapshot.InputText, StringComparison.OrdinalIgnoreCase) then snapshot.InputText.Length else 0

    let history, preferredWidth, sharedPrefix =
        let mutable lines: HashSet<string> = null
        let mutable first: string = null
        let mutable common, count, regularWidth, historyWidth = 0, 0, 0, 0
        let width text = TextWidth.GetDisplayWidth(TextWidth.SingleLine(text, ascii))
        for item in snapshot.Items do
            match historyLine item with
            | null ->
                if count < 80 then regularWidth <- max regularWidth (width item.ListItemText)
                count <- count + 1
            | line ->
                if isNull lines then lines <- HashSet(StringComparer.Ordinal)
                if lines.Add(line) then
                    if isNull first then
                        first <- line
                        common <- line.Length
                    else common <- first.AsSpan(0, common).CommonPrefixLength(line.AsSpan())
                    if count = 0 && lines.Count <= 80 then historyWidth <- max historyWidth (width line)
        let prefix = if not (isNull lines) && lines.Count = 1 then typedPrefix first else common
        lines, (if count > 0 then regularWidth else historyWidth), prefix

    member _.Snapshot = snapshot
    member _.HistoryLines = history :> IReadOnlySet<string>
    member _.PreferredWidth = preferredWidth

    member _.Label(item: CompletionItem, width: int) =
        let label = TextWidth.SingleLine(item.ListItemText, ascii)
        let dots = if ascii then "..." else "…"
        let line = historyLine item
        let mutable cut = 0
        if sharedPrefix > 0 && not (isNull line) && TextWidth.GetDisplayWidth(label) > width then
            cut <- if sharedPrefix < line.Length then sharedPrefix else typedPrefix line
            if cut > 0 && cut < line.Length then
                // Keep a short word stem when the first differing character still fits.
                let mutable word = cut
                while word > 0 && not (Char.IsWhiteSpace(line[word - 1])) do word <- word - 1
                if TextWidth.GetDisplayWidth(line.AsSpan(word, cut - word)) <= width / 3 then cut <- word
                if cut > 0 && not (Char.IsAscii(line[cut - 1]) && Char.IsAscii(line[cut])) then
                    let starts = StringInfo.ParseCombiningCharacters(line)
                    let index = Array.BinarySearch(starts, cut)
                    if index < 0 then cut <- starts[~~~index - 1]
            else cut <- 0
        if cut = 0 then TextWidth.Truncate(label, width, dots)
        else (if ascii then "<" else "…") + TextWidth.Truncate(TextWidth.SingleLine(line.Substring(cut), ascii), width - 1, dots)

    // Filter only the read-only lower grid. Selection indexes always use the original.
    member _.ExceptHistory(active: IReadOnlyList<string>) =
        if isNull history || not (history.Overlaps(active)) then snapshot
        else
            let excluded = HashSet<string>(active, StringComparer.Ordinal)
            let items = snapshot.Items.Where(fun item -> not (excluded.Contains(historyLine item))).ToArray()
            if items.Length = 0 then null else snapshot.WithItems(items)
