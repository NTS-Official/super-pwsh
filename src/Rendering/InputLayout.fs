namespace SuperPwsh

open System
open System.Globalization
open System.Text
open Terminal.Gui.Text

[<Struct>]
type internal InputRow =
    { Start: int; End: int; Column: int; HasPrompt: bool }
    static member Prompt = " >> "
    member row.TextColumn = row.Column + (if row.HasPrompt then InputRow.Prompt.Length else 0)

// Physical rows retain offsets into the unmodified UTF-16 input.
[<Sealed>]
type internal InputLayout(text: string, firstColumn: int, width: int) =
    let width = max 1 width
    let rows = ResizeArray<InputRow>()
    let cells (rune: Rune) col =
        let remaining = if rune.Value = int '\t' && col < width then width - col else width
        min (TextWidth.CellWidth(rune, col)) remaining

    do
        let mutable first = Math.Clamp(firstColumn, 0, width - 1)
        let mutable start, i, col = 0, 0, first
        let mutable prompt = false
        let addRow finish = rows.Add({ Start = start; End = finish; Column = first; HasPrompt = prompt })
        while i < text.Length do
            let mutable rune, count = Rune(), 0
            Rune.DecodeFromUtf16(text.AsSpan(i), &rune, &count) |> ignore
            if rune.Value = int '\n' then
                addRow i
                start <- i + count
                first <- 0
                prompt <- width >= InputRow.Prompt.Length + 2
                col <- if prompt then InputRow.Prompt.Length else 0
            else
                let mutable size = cells rune col
                if size > 0 && col + size > width then
                    addRow i
                    start <- i
                    first <- 0
                    col <- 0
                    prompt <- false
                    size <- cells rune col
                col <- col + size
            i <- i + count
        addRow text.Length
        if col = width then rows.Add({ Start = text.Length; End = text.Length; Column = 0; HasPrompt = false })

    member _.Rows = rows

    member _.Position(offset: int) =
        let offset = Math.Clamp(offset, 0, text.Length)
        let mutable lo, hi = 0, rows.Count - 1
        while lo < hi do
            let mid = (lo + hi + 1) / 2
            if rows[mid].Start <= offset then lo <- mid else hi <- mid - 1
        let row = rows[lo]
        let mutable col = row.TextColumn
        for rune in text.AsSpan(row.Start, min offset row.End - row.Start).EnumerateRunes() do
            col <- col + cells rune col
        struct (lo, min col (width - 1))

    static member ClipCells(text: string, columns: int, ellipsis: string) =
        let mutable length, beforeEllipsis, used = 0, 0, 0
        let markerWidth = TextWidth.GetDisplayWidth(ellipsis)
        let mutable clipped = false
        while length < text.Length && not clipped do
            let count = StringInfo.GetNextTextElementLength(text.AsSpan(length))
            let element = text.Substring(length, count)
            let size = max (TextWidth.GetDisplayWidth(element)) (element.GetColumns())
            if used + size > columns then clipped <- true
            else
                length <- length + count
                used <- used + size
                if used <= columns - markerWidth then beforeEllipsis <- length
        if not clipped then text
        elif markerWidth > columns then text.Substring(0, length)
        else text.Substring(0, beforeEllipsis) + ellipsis

    member _.Prediction(suffix: string, column: int) =
        let columns = width - column - 1
        if columns <= 0 || String.IsNullOrEmpty(suffix) then ""
        else
            let newline = suffix.AsSpan().IndexOfAny("\r\n\v\f\u0085\u2028\u2029".AsSpan())
            let line = if newline < 0 then suffix else suffix.Substring(0, newline)
            InputLayout.ClipCells(TextWidth.SingleLine(line), columns, "")

    // Extra cells before the caret are display-only. Tabs and soft wraps keep source coordinates.
    member _.AppendRow(target: StringBuilder, index: int, colors: SyntaxHighlighter, token: byref<int>,
                       selectionStart: int, selectionEnd: int, decorations: InlineDecoration[], cursor: int) =
        let row = rows[index]
        let mutable col, shift = row.TextColumn, 0
        if row.HasPrompt then target.Append(InputRow.Prompt) |> ignore
        let wraps = index + 1 < rows.Count && row.End = rows[index + 1].Start
        let mutable spare =
            if decorations.Length = 0 || wraps then 0
            else width - 1 - TextWidth.ColumnAfter(text.AsSpan(row.Start, row.End - row.Start), col)
        let mutable previous: string = null
        let mutable highlight, underlined, bold = false, false, false
        let mutable next, i = 0, row.Start
        while i <= row.End do
            while spare > 0 && next < decorations.Length && decorations[next].Offset <= i do
                let hint = decorations[next]
                next <- next + 1
                if hint.Offset = i then
                    let padding = (if hint.PaddingLeft then 1 else 0) + (if hint.PaddingRight then 1 else 0)
                    let label = InputLayout.ClipCells(hint.Text, spare - padding, "…")
                    if label.Length > 0 && (cursor < row.Start || cursor > row.End || label = hint.Text) then
                        let used = TextWidth.GetDisplayWidth(label) + padding
                        if i < cursor || (i = cursor && (i < row.End || not hint.PaddingLeft)) then shift <- shift + used
                        spare <- spare - used
                        target.Append("\x1b[0m").Append(colors.DecorationColor(hint.Kind)) |> ignore
                        if hint.PaddingLeft then target.Append(' ') |> ignore
                        target.Append(label) |> ignore
                        if hint.PaddingRight then target.Append(' ') |> ignore
                        previous <- null
                        highlight <- false
                        underlined <- false
                        bold <- false
            if i = row.End then i <- i + 1
            else
                let color = colors.At(i, &token)
                if previous <> color then
                    target.Append(color) |> ignore
                    previous <- color
                let selected = i >= selectionStart && i < selectionEnd
                if selected <> highlight then
                    target.Append(if selected then "\x1b[7m" else "\x1b[27m") |> ignore
                    highlight <- selected
                let diagnostic = colors.Underlined(i)
                if diagnostic <> underlined then
                    target.Append(if diagnostic then "\x1b[4m" else "\x1b[24m") |> ignore
                    underlined <- diagnostic
                let related = colors.Highlighted(i)
                if related <> bold then
                    target.Append(if related then "\x1b[1m" else "\x1b[22m") |> ignore
                    bold <- related
                let mutable rune, count = Rune(), 0
                Rune.DecodeFromUtf16(text.AsSpan(i), &rune, &count) |> ignore
                let size = cells rune col
                if rune.Value = int '\t' then target.Append(' ', size) |> ignore
                elif Rune.IsControl(rune) || TextWidth.GetRuneWidth(rune) > width then target.Append('�') |> ignore
                else target.Append(text, i, count) |> ignore
                col <- col + size
                i <- i + count
        target.Append("\x1b[0m") |> ignore
        shift

    member this.AppendRow(target, index, colors, token: byref<int>, selectionStart, selectionEnd) =
        this.AppendRow(target, index, colors, &token, selectionStart, selectionEnd, [||], -1)
