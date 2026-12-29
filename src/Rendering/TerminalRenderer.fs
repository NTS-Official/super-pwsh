namespace SuperPwsh

open System
open System.Collections.Generic
open System.Management.Automation
open System.Text
open TerminalFrame

[<Sealed>]
type internal TerminalRenderer(options: EditorOptions, history: HistoryStore) =
    let palette = options.Palette
    let ascii = options.GlyphMode = GlyphMode.Ascii
    let marker = match options.GlyphMode with GlyphMode.Ascii -> ">" | GlyphMode.NerdFont -> "\uf0da" | _ -> "▸"
    let selectedColor = palette["SelectionBackground"] + palette["SelectionText"] + "\x1b[1m"
    let origin = ConsoleOrigin()
    let mutable lastFilter: string = null
    let mutable matches: IReadOnlyList<string> = [||]
    let mutable grid, passiveGrid = (null: CompletionGridView), (null: CompletionGridView)
    let mutable focusedHistory: IReadOnlyList<string> = null
    let mutable firstGridBodyLine = Int32.MaxValue
    let mutable styledText: string = null
    let mutable highlighter: SyntaxHighlighter = null
    let mutable hints: DisplayHints option = None

    let styles text =
        if isNull highlighter || not (Object.ReferenceEquals(text, styledText)) then
            highlighter <- SyntaxHighlighter(text, palette)
            styledText <- text
        highlighter.SetHints(hints)
        highlighter

    let clip text width = TextWidth.Truncate(text, width, if ascii then "..." else "…")
    let display text = TextWidth.SingleLine(text, ascii)

    let header (label: string) accent width =
        let label =
            if not ascii then label
            else label.Replace("─", "-").Replace("↑", "Up").Replace("↓", "Down").Replace("←", "Left")
                      .Replace("→", "Right").Replace(" · ", " | ").Replace("…", "...")
        let used = TextWidth.GetDisplayWidth(label)
        if used >= width then accent + clip label width + Reset
        else accent + label + palette["Rule"] + String((if ascii then '-' else '─'), width - used) + Reset

    let itemColor kind =
        match kind with
        | CompletionResultType.History -> palette["Subtext"]
        | CompletionResultType.ProviderContainer -> palette["Command"]
        | CompletionResultType.ParameterName -> palette["Parameter"]
        | CompletionResultType.Command -> palette.CandidateCommand
        | CompletionResultType.Variable | CompletionResultType.Property | CompletionResultType.Method -> palette["Keyword"]
        | _ -> palette["Text"]

    let historyHeader count width = header ("─ " + options.Ui["History"] + " (" + count + ") ") palette["Keyword"] width
    let historyLabel entry width = clip (display entry) (width - 4)
    let historyLine entry width = palette["Subtext"] + "   " + historyLabel entry width + Reset

    let appendHistory (lines: ResizeArray<string>) (menu: MenuState) width rows =
        menu.VisibleRows <- rows
        let total = menu.HistoryItems.Count
        if options.ShowPanelHeaders then
            lines.Add(historyHeader (if total > 0 then string total else options.Ui["NoMatches"]) width)
        if total > 0 then
            menu.GridColumns <- 1
            menu.EnsureSelectedVisible()
            let first = Math.Clamp(menu.ScrollTopRow, 0, total - 1)
            for i in first .. min total (first + rows) - 1 do
                let entry = menu.HistoryItems[i]
                if i = menu.SelectedIndex then
                    let padded = TextWidth.PadRightDisplay(historyLabel entry width, width - 4)
                    lines.Add($"{selectedColor} {marker} {padded} {Reset}")
                else lines.Add(historyLine entry width)

    let appendGrid (lines: ResizeArray<string>) (view: CompletionGridView) (focus: MenuState option) busy width rows =
        let items = view.Snapshot.Items
        let total = items.Count
        let content = Math.Clamp(view.PreferredWidth, 8, min options.MaxColumnWidth (width - 3))
        let columns = Math.Clamp(width / (content + 3), 1, options.MaxColumns)
        let scroll, selected =
            match focus with
            | Some menu ->
                menu.VisibleRows <- rows
                menu.GridColumns <- columns
                menu.EnsureSelectedVisible()
                menu.ScrollTopRow, menu.SelectedIndex
            | None -> 0, -1
        let totalRows = (total + columns - 1) / columns
        let first = Math.Clamp(scroll, 0, max 0 (totalRows - 1))
        let last = min totalRows (first + rows)
        if options.ShowPanelHeaders then
            let range =
                if totalRows > rows then $" [{first * columns + 1}-{min total (last * columns)}/{total}]"
                else $" ({total})"
            let title = options.Ui[if view.Snapshot.IsCodeAction then "CodeActions" else "Completions"]
            let progress = if busy && not view.Snapshot.IsCodeAction then " …" else ""
            lines.Add(header $"─ {title}{range}{progress} " palette["Command"] width)
        if focus.IsSome then firstGridBodyLine <- lines.Count
        let line = StringBuilder(width * 2)
        for row in first .. last - 1 do
            line.Clear() |> ignore
            for index in row * columns .. min total ((row + 1) * columns) - 1 do
                let item = items[index]
                let padded = TextWidth.PadRightDisplay(view.Label(item, content), content)
                if index = selected then
                    line.Append(selectedColor).Append(' ').Append(padded).Append(' ').Append(Reset).Append(' ') |> ignore
                else line.Append(itemColor item.ResultType).Append(' ').Append(padded).Append("  ").Append(Reset) |> ignore
            lines.Add(line.ToString())
        if hints.IsNone && options.ShowTooltips && selected >= 0 && selected < total then
            let item = items[selected]
            if not (String.IsNullOrWhiteSpace(item.ToolTip)) then
                let tip = (display item.ToolTip).Trim()
                if tip <> item.ListItemText then
                    let arrow = if ascii then ">" else "↳"
                    lines.Add(palette["Muted"] + "  " + arrow + " " + palette["Subtext"] + clip tip (width - 4) + Reset)

    member _.Hints with get () = hints and set value = hints <- value
    member _.NeedsResizeRetry = origin.NeedsResizeRetry
    member _.CaptureOrigin() = origin.Capture(ConsoleModeScope.View())

    member _.BuildMenuLines(menu: MenuState, isBusy: bool, winW: int, winH: int, availableRows: int, filter: string, showHistory: bool) =
        firstGridBodyLine <- Int32.MaxValue
        let lines = ResizeArray<string>()
        if winW >= 12 && availableRows > 0 then
            let stacked = options.LayoutMode = LayoutMode.StackedSections
            let body = options.PanelRows(winH)
            let headerRows = if options.ShowPanelHeaders then 1 else 0
            let sectionMin = headerRows + 1
            let limit = min availableRows (body + headerRows + (if options.ShowTooltips && hints.IsNone then 1 else 0))
            let budget = if options.ShowPanelHeaders then limit else min availableRows body
            let previous = if isNull grid then null else grid.Snapshot
            if not (Object.ReferenceEquals(previous, menu.Completions)) then
                grid <- if isNull menu.Completions then null else CompletionGridView(menu.Completions, ascii)
                passiveGrid <- null
                focusedHistory <- null
                lastFilter <- null
            if stacked && menu.Mode <> MenuMode.HistoryList && showHistory && filter.Length > 0 then
                let room = min body (budget - (if menu.Mode = MenuMode.CompletionGrid then sectionMin else 0)) - headerRows
                if room > 0 && lastFilter <> filter then
                    lastFilter <- filter
                    // Exclude duplicates before limiting. A fourth hit means "3+".
                    matches <- history.Search(filter, 4, if isNull grid then null else grid.HistoryLines)
                let count = min 3 (min matches.Count room)
                if count > 0 then
                    if options.ShowPanelHeaders then
                        lines.Add(historyHeader (if matches.Count > 3 then "3+" else string matches.Count) winW)
                    for i in 0 .. count - 1 do lines.Add(historyLine matches[i] winW)
            let rows = min body (max 1 (budget - lines.Count - headerRows))
            if menu.Mode = MenuMode.HistoryList then
                let canPair = stacked && budget >= 2 * sectionMin && not (isNull grid)
                if canPair && not (Object.ReferenceEquals(focusedHistory, menu.HistoryItems)) then
                    focusedHistory <- menu.HistoryItems
                    let keep = grid.ExceptHistory(focusedHistory)
                    passiveGrid <-
                        if isNull keep then null
                        elif Object.ReferenceEquals(keep, grid.Snapshot) then grid
                        else CompletionGridView(keep, ascii)
                let hasGrid = canPair && not (isNull passiveGrid) && passiveGrid.Snapshot.Items.Count > 0
                appendHistory lines menu winW (if hasGrid then min rows (min 3 (budget - sectionMin - headerRows)) else rows)
                if hasGrid && lines.Count + sectionMin <= budget then
                    appendGrid lines passiveGrid None false winW (budget - lines.Count - headerRows)
            elif menu.Mode = MenuMode.CompletionGrid && not (isNull grid) then
                appendGrid lines grid (Some menu) isBusy winW rows
            if lines.Count > limit then lines.RemoveRange(limit, lines.Count - limit)
        lines

    member _.PanelWidths(width: int) =
        let minimumMenu, minimumTips, separator = 32, 24, 1
        let available = width - separator
        if available < minimumMenu + minimumTips then struct (width, width)
        else
            let menu = Math.Clamp(available * options.MenuWidthPercent / 100, minimumMenu, available - minimumTips)
            struct (menu, available - menu)

    member this.BuildPanels(editor: LineEditor, width: int, height: int, inputRows: int) =
        let struct (menuWidth, tipWidth) = this.PanelWidths(width)
        let paired = menuWidth < width
        let menu = editor.Menu
        let hasNavigation = editor.NavigationTargets.Count > 0
        let hasMenu = menu.Mode <> MenuMode.Hidden || (options.LayoutMode = LayoutMode.StackedSections && editor.ShowSecondaryHistory)
        let reserved =
            if hasNavigation then (if options.ShowPanelHeaders then 3 else 2)
            elif not hasMenu || width < 12 then 0
            elif options.ShowPanelHeaders then 2 else 1
        let remaining = max 0 (height - min inputRows 2)
        let shortcutRows = min 2 (max 0 (remaining - reserved - (if paired || hasNavigation then 0 else 1)))
        let shortcuts = ShortcutBar.Build(options, editor, width, shortcutRows)
        let budget = max 0 (remaining - shortcuts.Length)
        let lines =
            if hasNavigation then
                firstGridBodyLine <- Int32.MaxValue
                NavigationPanel.Build(options, editor, width, height, budget)
            else
                let tips =
                    match hints with
                    | Some value -> TipPanel.Build(options, value, menu.GetSelectedCompletion(), editor.Buffer.Cursor, tipWidth,
                                                   (if paired then budget else budget - reserved))
                    | _ -> ResizeArray<string>()
                let stackedTips = if paired then 0 else tips.Count
                let available = budget - stackedTips
                let menuRows = Math.Clamp(height - inputRows - shortcuts.Length - stackedTips, min reserved available, available)
                let lines = this.BuildMenuLines(menu, editor.AwaitingCompletion, menuWidth, height, menuRows, editor.FilterText, editor.ShowSecondaryHistory)
                if paired then
                    let rule = palette["Rule"] + (if ascii then "|" else "│") + Reset
                    for i in 0 .. max lines.Count tips.Count - 1 do
                        if i = lines.Count then lines.Add("")
                        let used = TextWidth.GetDisplayWidth(TextWidth.WithoutSgr(lines[i]))
                        lines[i] <- lines[i] + String(' ', max 0 (menuWidth - used)) + rule + (if i < tips.Count then tips[i] else "")
                else lines.AddRange(tips)
                lines
        struct (min inputRows (height - lines.Count - shortcuts.Length), lines, shortcuts)

    member this.Render(editor: LineEditor, resizeOnly: bool) =
        let buffer, menu = editor.Buffer, editor.Menu
        let view = ConsoleModeScope.View()
        if not (origin.Locate(view, buffer, false)) then false
        else
            let layout = InputLayout(buffer.Text, origin.Column, view.Width)
            let struct (row, initialCol) = layout.Position(buffer.Cursor)
            let struct (visible, lines, shortcuts) = this.BuildPanels(editor, view.Width, view.Height, layout.Rows.Count)
            let decorations, prediction =
                match hints with Some value -> value.Decorations, value.Prediction | _ -> [||], ""
            let predict = prediction.Length > 0 && not menu.HasSelection && not buffer.HasSelection &&
                          buffer.Cursor = buffer.Length && not (decorations |> Array.exists (fun item -> item.Offset = buffer.Cursor))
            let plain = shortcuts.Length = 0 && lines.Count = 0 && not predict && decorations.Length = 0 &&
                        visible = layout.Rows.Count && origin.Row + visible <= view.Height
            if resizeOnly && plain && origin.CanReuse(buffer, view, row, initialCol) then
                // ConPTY has already reflowed a fully visible draft with soft wraps.
                origin.Remember(buffer, layout, row, initialCol, 0, visible, plain)
                false
            else
                let unscrolled = origin.Row
                let frame = start ()
                origin.MakeRoom(frame, visible + lines.Count + shortcuts.Length)
                clearFrom frame layout.Rows[0].Column origin.Row
                let skip = max 0 (row - visible + 1)
                let colors = styles buffer.Text
                let mutable col, token = initialCol, 0
                for i in 0 .. visible - 1 do
                    let source = if i = 0 && visible > 1 then 0 else i + skip
                    // Explicit cursor positioning would turn a soft wrap into a hard newline.
                    if i = 0 || (i = 1 && skip > 0) || layout.Rows[source].Start <> layout.Rows[source - 1].End then
                        moveTo frame layout.Rows[source].Column (origin.Row + i)
                    let shift = layout.AppendRow(frame, source, colors, &token, buffer.SelectionStart, buffer.SelectionEnd,
                                                 decorations, buffer.Cursor)
                    if source = row then col <- col + shift
                if predict then
                    moveTo frame col (origin.Row + row - skip)
                    frame.Append(palette["Prediction"]).Append(layout.Prediction(prediction, col)).Append(Reset) |> ignore
                for i in 0 .. lines.Count + shortcuts.Length - 1 do
                    moveTo frame 0 (origin.Row + visible + i)
                    frame.Append(if i < lines.Count then lines[i] else shortcuts[i - lines.Count]) |> ignore
                moveTo frame col (origin.Row + row - skip)
                let output = finish frame
                if ConsoleModeScope.View() <> view then
                    origin.Retry(unscrolled)
                    false
                else
                    ConsoleModeScope.WriteFrame(output)
                    origin.Remember(buffer, layout, row, col, skip, visible, plain)
                    firstGridBodyLine < lines.Count

    member _.FinalizeLine(buffer: LineBuffer, writeNewLine: bool) =
        let view = ConsoleModeScope.View()
        origin.Locate(view, buffer, true) |> ignore
        let layout = InputLayout(buffer.Text, origin.Column, view.Width)
        let frame = start ()
        origin.MakeRoom(frame, min view.Height layout.Rows.Count)
        let mutable physical, token = origin.Row, 0
        clearFrom frame layout.Rows[0].Column physical
        let colors = styles buffer.Text
        for i in 0 .. layout.Rows.Count - 1 do
            let row = layout.Rows[i]
            let soft = i > 0 && row.Start = layout.Rows[i - 1].End && row.Start <> row.End
            if i > 0 && physical = view.Height - 1 then
                if not soft then
                    moveTo frame 0 physical
                    frame.Append("\r\n") |> ignore
            elif i > 0 then physical <- physical + 1
            if not soft then moveTo frame row.Column physical
            layout.AppendRow(frame, i, colors, &token, 0, 0) |> ignore
        let struct (_, col) = layout.Position(buffer.Length)
        moveTo frame col physical
        if writeNewLine then frame.Append("\r\n") |> ignore
        ConsoleModeScope.WriteFrame(finish frame)
