namespace SuperPwsh

open System
open System.Text
open Terminal.Gui.Text

module internal ShortcutBar =
    let Build(options: EditorOptions, editor: LineEditor, width: int, availableRows: int) =
        if not options.ShowHints || width < 9 || availableRows < 1 then [||]
        else
            let entries = ResizeArray<string * string>()
            let menu, ui = editor.Menu, options.Ui
            let add action caption =
                match options.Bindings.Label(action) with
                | null -> ()
                | key -> entries.Add(key, ui[caption])
            let navigation = if options.LiveInsertOnNavigate then "Preview" else "Select"
            match editor.ActionState with
            | ActionMode.TypingName ->
                add "AcceptLine" "Preview"
                add "Escape" "Cancel"
                add "Backspace" "Erase"
                add "Paste" "Paste"
            | ActionMode.Preview when editor.NavigationTargets.Count > 0 ->
                if editor.NavigationTargets[editor.NavigationIndex].Range.HasValue then
                    let caption = if editor.Navigation = NavigationKind.FoldingRanges then "Select" else "GoTo"
                    add "AcceptLine" caption
                    add "Complete" caption
                add "Escape" "Close"
                if editor.NavigationTargets.Count > 1 then
                    add "Down" "Next"
                    add "Up" "Previous"
                    if editor.NavigationTargets.Count > editor.Menu.VisibleRows then add "PageDown" "Page"
            | ActionMode.Preview ->
                add "AcceptLine" "Apply"
                add "Escape" "Cancel"
                add "Down" "Next"
                add "Up" "Previous"
                add "Complete" "Apply"
            | ActionMode.Waiting -> add "Escape" "Cancel"
            | ActionMode.Message ->
                add "Escape" "Close"
                add "AcceptLine" "Close"
            | _ ->
                if menu.HasSelection then
                    add "AcceptLine" (if editor.EnterRunsSelection then "Run" else "Confirm")
                    add "Escape" "Back"
                    add "Complete" "Confirm"
                    add "Down" navigation
                    add "Up" "Previous"
                    add "PageDown" "Page"
                elif menu.Mode = MenuMode.HistoryList then
                    if menu.CurrentItemCount > 0 then add "Down" navigation
                    add "Escape" "Back"
                    add "History" "Back"
                else
                    add "Complete" "Complete"
                    add "History" "History"
                    if menu.Mode = MenuMode.CompletionGrid then
                        add "Down" navigation
                        add "Escape" "Dismiss"
                    if options.ShowTooltips then add "Help" "Help"
                    add "CodeActions" "Actions"
                    add "Rename" "Rename"
                    add "Definition" "Definition"
                add "Undo" "Undo"
                add "Redo" "Redo"
                add "CopyOrCancel" (if editor.Buffer.HasSelection then "Copy" else "Cancel")
                add "Paste" "Paste"
                add "DeleteToEnd" "DeleteEnd"

            let rows = min availableRows 2
            let columns = max 1 (min (width / 14) ((entries.Count + rows) / rows))
            let stride = width / columns
            entries.RemoveAll(fun (key, caption) -> key.Length + TextWidth.GetDisplayWidth(caption) + 2 > stride) |> ignore
            let count = min entries.Count (rows * columns - 1)
            entries.Insert(count, ("^\\", ui["Hints"]))
            Array.init (min rows (count + 1)) (fun row ->
                let line = StringBuilder()
                for index in row .. rows .. count do
                    let key, caption = entries[index]
                    line.Append(options.Palette["Command"]).Append("\x1b[7m").Append(key).Append("\x1b[0m ")
                        .Append(options.Palette["Subtext"]).Append(caption).Append("\x1b[0m") |> ignore
                    if index + rows <= count then
                        line.Append(' ', stride - key.Length - TextWidth.GetDisplayWidth(caption) - 1) |> ignore
                line.ToString())

module internal NavigationPanel =
    let Build(options: EditorOptions, editor: LineEditor, width: int, height: int, availableRows: int) =
        let lines = ResizeArray<string>()
        let targets, selected = editor.NavigationTargets, editor.NavigationIndex
        if width >= 5 && availableRows > 0 && targets.Count > 0 then
            let ascii = options.GlyphMode = GlyphMode.Ascii
            let reset = "\x1b[0m"
            let marker = if ascii then "> " else "▸ "
            let clean text =
                if String.IsNullOrEmpty(text) then "" else TextWidth.SingleLine(TextWidth.WithoutSgr(text), ascii)
            let clip (text: string) indent = TextWidth.Truncate(text, width - indent - 1, if ascii then "..." else "…")
            let detail = clean targets[selected].Detail
            let showDetail = detail.Length > 0 && availableRows >= 2
            let showTitle = options.ShowPanelHeaders && availableRows > (if showDetail then 2 else 1)
            let titleRows = if showTitle then 1 else 0
            let label = clean targets[selected].Label
            let wrap (text: string) limit =
                let layout = InputLayout(text, 0, width - 3)
                layout.Rows
                |> Seq.filter (fun row -> row.End > row.Start)
                |> Seq.truncate limit
                |> Seq.mapi (fun index row ->
                    if index = limit - 1 && row.End < text.Length then clip (text.Substring(row.Start)) 2
                    else text.Substring(row.Start, row.End - row.Start))
                |> Seq.toArray
            let detailLines =
                if not showDetail then [||]
                elif editor.Navigation = NavigationKind.ModuleDetails || editor.Navigation = NavigationKind.Commands then
                    wrap detail (min options.ExpandedTipRows (availableRows - titleRows - 1))
                else [| clip detail 2 |]
            let body = availableRows - titleRows - detailLines.Length
            let selectedLines =
                if editor.Navigation = NavigationKind.CommandHelp && label.Length > 0 then
                    wrap label (min options.ExpandedTipRows body)
                else [| clip label 2 |]
            let rows = min targets.Count (min (options.PanelRows(height)) (body - selectedLines.Length + 1))
            editor.Menu.VisibleRows <- rows
            let start = Math.Clamp(selected - rows + 1, 0, targets.Count - rows)
            let palette = options.Palette
            if showTitle then
                let caption = if editor.Navigation = NavigationKind.Symbols then "DocumentSymbols" else string editor.Navigation
                lines.Add(palette["Command"] + clip $"{options.Ui[caption]} ({selected + 1}/{targets.Count})" 0 + reset)
            for i in start .. start + rows - 1 do
                if i = selected then
                    for row in 0 .. selectedLines.Length - 1 do
                        let prefix = if row = 0 then marker else "  "
                        lines.Add(palette["SelectionBackground"] + palette["SelectionText"] + prefix + selectedLines[row] + reset)
                else lines.Add(palette["Subtext"] + "  " + clip (clean targets[i].Label) 2 + reset)
            for line in detailLines do lines.Add(palette["Tooltip"] + "  " + line + reset)
        lines

module internal TipPanel =
    let Build(options: EditorOptions, hints: DisplayHints, selected: CompletionItem, cursor: int, width: int, availableRows: int) =
        let lines = ResizeArray<string>()
        if width >= 3 && availableRows > 0 then
            let limit = min availableRows (if hints.Expanded then options.ExpandedTipRows else options.TipRows)
            let ascii = options.GlyphMode = GlyphMode.Ascii
            let indent = if width >= 8 then "  " else ""
            let columns = width - indent.Length - 1
            let ellipsis, separator = if ascii then "...", " - " else "…", " · "
            let sections = ResizeArray<string * string>()
            let add text role = sections.Add(text, options.Palette[role])
            let diagnostics =
                hints.Diagnostics
                |> Seq.filter (fun issue -> not (String.IsNullOrWhiteSpace(issue.Message)))
                |> Seq.sortBy (fun issue ->
                    let inside = cursor >= issue.Start && int64 cursor - int64 issue.Start <= int64 (max 0 issue.Length)
                    not inside, (if issue.Severity >= 1 && issue.Severity <= 4 then issue.Severity else 4))
                |> Seq.truncate (if hints.Expanded then 2 else 1)
            for issue in diagnostics do
                let label, role =
                    match issue.Severity with
                    | 1 -> "SeverityError", "Error"
                    | 2 -> "SeverityWarning", "DiagnosticWarning"
                    | 4 -> "SeverityHint", "DiagnosticInfo"
                    | _ -> "SeverityInfo", "DiagnosticInfo"
                add (if columns >= 14 then options.Ui[label] + separator + issue.Message else issue.Message) role

            let candidate =
                if isNull selected then ""
                else
                    let tip = selected.ToolTip.Trim()
                    if tip = selected.ListItemText.Trim() || tip = selected.CompletionText.Trim() then "" else tip
            if options.ShowTooltips then
                if candidate.Length > 0 then add candidate "Tooltip"
                if not (String.IsNullOrWhiteSpace(hints.Signature)) && hints.Signature.Trim() <> candidate &&
                   not (hints.Expanded && hints.Hover.Contains(hints.Signature, StringComparison.Ordinal)) then
                    add hints.Signature "Signature"
                if not (String.IsNullOrWhiteSpace(hints.Hover)) && hints.Hover.Trim() <> candidate &&
                   hints.Hover.Trim() <> hints.Signature.Trim() then add hints.Hover "Tooltip"
            elif hints.Expanded && hints.Signature.Length > 0 then add hints.Signature "Signature"

            for index in 0 .. sections.Count - 1 do
                if lines.Count < limit then
                    let text, color = sections[index]
                    let budget = max 1 (limit - lines.Count - (sections.Count - index - 1))
                    let formatted =
                        TextWidth.WithoutSgr(text).ReplaceLineEndings("\n").Split('\n')
                        |> Seq.map (fun part -> TextWidth.SingleLine(part, ascii).Trim())
                        |> Seq.filter (fun part -> part.Length > 0)
                        |> Seq.collect (fun part -> TextFormatter.WordWrapText(InputLayout.ClipCells(part, columns * (budget + 2), ellipsis), columns))
                        |> Seq.truncate (budget + 1)
                        |> Seq.toArray
                    for row in 0 .. min budget formatted.Length - 1 do
                        let marker = if row = budget - 1 && formatted.Length > budget then ellipsis else ""
                        let line = InputLayout.ClipCells(formatted[row] + marker, columns, ellipsis)
                        if line.Length > 0 then lines.Add(indent + color + line + "\x1b[0m")
        lines
