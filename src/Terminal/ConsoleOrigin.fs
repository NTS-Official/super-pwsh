namespace SuperPwsh

open System
open System.Text

module internal TerminalFrame =
    [<Literal>]
    let Reset = "\x1b[0m"

    let start () = StringBuilder("\x1b[?2026h\x1b[?25l")
    let finish (frame: StringBuilder) = frame.Append("\x1b[?25h\x1b[?2026l").ToString()
    let moveTo (frame: StringBuilder) (col: int) (row: int) =
        frame.Append("\x1b[").Append(row + 1).Append(';').Append(col + 1).Append('H') |> ignore

    let clearFrom frame col row =
        moveTo frame col row
        frame.Append("\x1b[J") |> ignore

// Reflow depends on the frame that was actually drawn, even when an edit triggered the resize.
[<Sealed>]
type internal ConsoleOrigin() =
    let mutable col, row, width, height = 0, 0, 0, 0
    let mutable caretRows, drawnCursor = 0, 0
    let mutable attachedText, drawnText = "", ""
    let mutable prefixUnits, distance = 0, 0
    let mutable unresolved: struct (int * int) voption = ValueNone
    let mutable retry, detached, plainFrame = false, false, false
    let mutable selection = struct (0, 0)
    let mutable promptTail: string = null
    let mutable afterPromptRow = false

    let encodeCells (text: string) count =
        let cells = StringBuilder(128)
        let mutable used = 0
        while used < count && used >= 0 do
            let mutable rune, consumed = Rune(), 0
            Rune.DecodeFromUtf16(text.AsSpan(used, count - used), &rune, &consumed) |> ignore
            let size = TextWidth.GetRuneWidth(rune)
            if not rune.IsBmp || Rune.IsControl(rune) || size < 1 || size > 2 || cells.Length + size > 128 then used <- -1
            else
                cells.Append(char rune.Value) |> ignore
                if size = 2 then cells.Append(ConsoleModeScope.TrailingCell) |> ignore
                used <- used + consumed
        cells.ToString(), used = count

    let matchCells (cells: ReadOnlySpan<char>) position (witness: string) width =
        let mutable p, i = position, 0
        while i < witness.Length && p >= 0 do
            // A double-cell glyph at the right margin leaves one padding cell before it wraps.
            if i + 1 < witness.Length && witness[i + 1] = ConsoleModeScope.TrailingCell &&
               p % width = width - 1 && p < cells.Length && cells[p] = ' ' then p <- p + 1
            p <- if p >= cells.Length || cells[p] <> witness[i] then -1 else p + 1
            i <- i + 1
        p

    let findAnchor (view: ConsoleView) =
        let w = view.Width
        let first = max 0 (view.Row + 1 - ConsoleModeScope.MaxReadCells / w)
        let cells =
            if String.IsNullOrEmpty(promptTail) then null
            else ConsoleModeScope.ReadCells(view.Left, view.Top + first, w, view.Row - first + 1)
        let mutable found = -1
        if not (isNull cells) then
            let before = cells.AsSpan(0, (view.Row - first) * w + view.Col)
            let prefix, _ = encodeCells attachedText prefixUnits
            let mutable count = before.Length
            while count > 0 && found < 0 do
                count <- before.Slice(0, count).LastIndexOf(promptTail[0])
                if count >= 0 then
                    let mutable p = matchCells before count promptTail w
                    if p >= 0 && afterPromptRow then p <- ((p - 1) / w + 1) * w
                    if p >= 0 && p <= before.Length &&
                       ((prefix.Length > 0 && matchCells (cells.AsSpan()) p prefix w >= 0) ||
                        (not detached && distance >= 0 && p = before.Length - distance)) then
                        detached <- false
                        found <- first * w + p
            // If the prompt was clipped, the whole previous prefix must end at the hardware caret.
            if found < 0 && drawnCursor > 0 && drawnCursor <= 64 then
                let witness, complete = encodeCells drawnText drawnCursor
                if complete then
                    let mutable p = before.Length - witness.Length
                    while found < 0 && p >= max 0 (before.Length - 2 * witness.Length) do
                        if matchCells before p witness w = before.Length then found <- first * w + p
                        p <- p - 1
        found

    member _.Row = row
    member _.Column = col
    member _.NeedsResizeRetry = retry

    member _.Capture(view: ConsoleView) =
        width <- view.Width
        height <- view.Height
        row <- view.Row
        col <- view.Col
        let left, top = view.Left + col, view.Top + row
        // Read only a local suffix of the existing prompt. Never re-run or log it.
        let count = min 64 col
        afterPromptRow <- col = 0
        if count > 0 then promptTail <- ConsoleModeScope.ReadCells(left - count, top, count, 1)
        elif row > 0 then
            match ConsoleModeScope.ReadCells(view.Left, top - 1, width, 1) with
            | null -> ()
            | cells ->
                let previous = cells.TrimEnd(' ')
                promptTail <- previous.Substring(max 0 (previous.Length - 64))

    member _.Locate(view: ConsoleView, buffer: LineBuffer, finishing: bool) =
        let w, h = view.Width, view.Height
        if unresolved.IsNone && w = width then
            if h <> height then row <- max 0 (view.Row - caretRows)
            height <- h
            true
        else
            let mutable anchor = findAnchor view
            if anchor < 0 && (detached || String.IsNullOrEmpty(promptTail)) then
                let first = if detached then 0 else col % w
                let old = InputLayout(drawnText, first, w)
                let struct (r, c) = old.Position(drawnCursor)
                if c = view.Col then anchor <- max 0 (view.Row - r) * w + first
            if anchor < 0 then
                let fresh = unresolved <> ValueSome(struct (w, h))
                unresolved <- ValueSome(struct (w, h))
                retry <- fresh
                let edited = buffer.Cursor <> drawnCursor || not (Object.ReferenceEquals(buffer.Text, drawnText))
                if finishing || (not fresh && edited) then
                    if detached then anchor <- max 0 (view.Row - caretRows) * w
                    else
                        anchor <- (view.Row + 1) * w
                        detached <- true
            if anchor < 0 then false
            else
                row <- anchor / w
                col <- anchor % w
                width <- w
                height <- h
                unresolved <- ValueNone
                retry <- false
                true

    member _.CanReuse(buffer: LineBuffer, view: ConsoleView, caretRow, caretCol) =
        not detached && plainFrame && Object.ReferenceEquals(buffer.Text, drawnText) &&
        buffer.Cursor = drawnCursor && selection = struct (buffer.SelectionStart, buffer.SelectionEnd) &&
        view.Col = caretCol && view.Row = row + caretRow

    member _.Remember(buffer: LineBuffer, layout: InputLayout, caretRow, caretCol, skip, visible, plain) =
        plainFrame <- plain && not detached
        drawnText <- buffer.Text
        selection <- struct (buffer.SelectionStart, buffer.SelectionEnd)
        drawnCursor <- buffer.Cursor
        caretRows <- caretRow - skip
        if not detached then
            distance <- if caretRow = 0 then caretCol - col else -1
            attachedText <- buffer.Text
            prefixUnits <- if skip > 0 && visible = 1 then 0 else min 16 layout.Rows[0].End

    member _.MakeRoom(frame: StringBuilder, rows: int) =
        let scroll = max 0 (row + rows - height)
        if scroll > 0 then
            TerminalFrame.moveTo frame 0 (height - 1)
            for _ in 1 .. scroll do frame.Append("\r\n") |> ignore
            row <- row - scroll

    member _.Retry(unscrolled) =
        row <- unscrolled
        unresolved <- ValueSome(struct (width, height))
        retry <- true
