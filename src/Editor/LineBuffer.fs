namespace SuperPwsh

open System
open System.Globalization
open System.Text

[<Struct>]
type internal EditPoint =
    { Text: string
      Cursor: int
      Anchor: Nullable<int> }

[<Sealed>]
type internal LineBuffer() =
    let sb = StringBuilder()
    let mutable textCache: string option = None
    let mutable elementStarts: int[] option = None
    let mutable cursor = 0
    let mutable anchor = Nullable<int>()

    member _.Cursor = cursor
    member _.Anchor = anchor
    member _.Length = sb.Length
    member _.Text =
        match textCache with
        | Some text -> text
        | None ->
            let text = sb.ToString()
            textCache <- Some text
            text
    member this.HasSelection = anchor.HasValue && anchor.Value <> cursor
    member this.SelectionStart = Math.Min(cursor, if anchor.HasValue then anchor.Value else cursor)
    member this.SelectionEnd = Math.Max(cursor, if anchor.HasValue then anchor.Value else cursor)
    member this.SelectedText = this.Text.Substring(this.SelectionStart, this.SelectionEnd - this.SelectionStart)
    member this.Capture() = { Text = this.Text; Cursor = cursor; Anchor = anchor }

    member this.Restore(state: EditPoint) =
        this.SetText(state.Text, Nullable(state.Cursor))
        if state.Anchor.HasValue then
            let left, _ = this.ElementEdges(Math.Clamp(state.Anchor.Value, 0, this.Length))
            anchor <- Nullable(left)

    // Only terminal CR/CRLF are newlines here. Other Unicode separators may be command data.
    static member NormalizeNewlines(value: string) =
        if value.Contains('\r') then value.Replace("\r\n", "\n").Replace('\r', '\n') else value

    member this.Clear() = this.SetText(String.Empty)

    member this.SetText(value: string) = this.SetText(value, Nullable())

    member this.SetText(value: string, requestedCursor: Nullable<int>) =
        sb.Clear().Append(value) |> ignore
        textCache <- Some value
        elementStarts <- None
        let requested = if requestedCursor.HasValue then requestedCursor.Value else this.Length
        let left, _ = this.ElementEdges(Math.Clamp(requested, 0, this.Length))
        cursor <- left
        anchor <- Nullable()

    member _.StartSelection() = if not anchor.HasValue then anchor <- Nullable(cursor)
    member _.ClearSelection() = anchor <- Nullable()

    member this.CollapseSelection(left: bool) =
        cursor <- if left then this.SelectionStart else this.SelectionEnd
        anchor <- Nullable()

    member this.DeleteSelection() =
        if not this.HasSelection then false
        else
            this.ReplaceRange(this.SelectionStart, this.SelectionEnd - this.SelectionStart, String.Empty)
            true

    member this.Insert(value: string) = this.ReplaceRange(this.SelectionStart, this.SelectionEnd - this.SelectionStart, value)
    member this.Backspace() = this.DeleteSelection() || (cursor > 0 && this.Remove(this.PreviousBoundary(cursor), cursor))
    member this.Delete() = this.DeleteSelection() || (cursor < this.Length && this.Remove(cursor, this.NextBoundary(cursor)))
    member this.MoveLeft() = cursor > 0 && this.Move(this.PreviousBoundary(cursor))
    member this.MoveRight() = cursor < this.Length && this.Move(this.NextBoundary(cursor))
    member this.MoveHome() = this.Move(0)
    member this.MoveEnd() = this.Move(this.Length)
    member this.MoveLineStart() = this.Move(this.LineStart(cursor))
    member this.MoveLineEnd() = this.Move(this.LineEnd(cursor))
    member this.MoveWordLeft() = this.Move(this.WordLeft(cursor))
    member this.MoveWordRight() = this.Move(this.WordRight(cursor))
    member this.DeleteWordBackward() = this.DeleteSelection() || this.Remove(this.WordLeft(cursor), cursor)
    member this.DeleteWordForward() = this.DeleteSelection() || this.Remove(cursor, this.WordRight(cursor))
    member this.DeleteToStart() = this.DeleteSelection() || this.Remove(this.LineStart(cursor), cursor)
    member this.DeleteToEnd() = this.DeleteSelection() || this.Remove(cursor, this.LineEnd(cursor))

    // Vertical editing follows logical lines. Columns use the same tab stops and rune widths as drawing.
    member this.MoveVertical(delta: int, goalColumn: byref<Nullable<int>>) =
        let start = this.LineStart(cursor)
        let ending = this.LineEnd(cursor)
        if (delta < 0 && start = 0) || (delta >= 0 && ending = this.Length) then false
        else
            if not goalColumn.HasValue then
                goalColumn <- Nullable(TextWidth.ColumnAfter(this.Text.AsSpan(start, cursor - start), 0))
            let targetStart = if delta < 0 then this.LineStart(start - 1) else ending + 1
            let mutable target = targetStart
            let mutable column = 0
            let mutable keepGoing = true
            while keepGoing && target < this.Length && sb[target] <> '\n' do
                let next = this.NextBoundary(target)
                let width = TextWidth.ColumnAfter(this.Text.AsSpan(target, next - target), column) - column
                if column + width > goalColumn.Value then keepGoing <- false
                else
                    column <- column + width
                    target <- next
            this.Move(target)

    member private _.LineStart(position: int) =
        let mutable result = position
        while result > 0 && sb[result - 1] <> '\n' do result <- result - 1
        result

    member private _.LineEnd(position: int) =
        let mutable result = position
        while result < sb.Length && sb[result] <> '\n' do result <- result + 1
        result

    member private this.WordLeft(position: int) =
        let mutable result = position
        let mutable inWord = false
        let mutable keepGoing = true
        while keepGoing && result > 0 do
            let previous = this.PreviousBoundary(result)
            if not (LineBuffer.IsWordSeparator(sb[previous])) then inWord <- true
            elif inWord then keepGoing <- false
            if keepGoing then result <- previous
        result

    member private this.WordRight(position: int) =
        let mutable result = position
        while result < this.Length && not (LineBuffer.IsWordSeparator(sb[result])) do result <- this.NextBoundary(result)
        while result < this.Length && LineBuffer.IsWordSeparator(sb[result]) do result <- this.NextBoundary(result)
        result

    member private _.Move(position: int) =
        if position = cursor then false else cursor <- position; true

    member private this.Remove(startIndex: int, endIndex: int) =
        if startIndex = endIndex then false
        else this.ReplaceRange(startIndex, endIndex - startIndex, String.Empty); true

    member this.ReplaceRange(startIndex: int, length: int, replacement: string) =
        this.ReplaceRange(startIndex, length, replacement, Nullable())

    member this.ReplaceRange(startIndex: int, length: int, replacement: string, requestedCaret: Nullable<int>) =
        let start = Math.Clamp(startIndex, 0, this.Length)
        let mutable ending = start + Math.Clamp(length, 0, this.Length - start)
        let mutable actualStart = start
        if this.SplitsPair(actualStart) then actualStart <- actualStart - 1
        if length <= 0 then ending <- actualStart
        elif this.SplitsPair(ending) then ending <- ending + 1
        sb.Remove(actualStart, ending - actualStart).Insert(actualStart, replacement) |> ignore
        textCache <- None
        elementStarts <- None
        let caret = if requestedCaret.HasValue then requestedCaret.Value else replacement.Length
        let _, right = this.ElementEdges(actualStart + Math.Clamp(caret, 0, replacement.Length))
        cursor <- right
        anchor <- Nullable()

    member private _.SplitsPair(index: int) = index > 0 && index < sb.Length && Char.IsSurrogatePair(sb[index - 1], sb[index])
    member private this.PreviousBoundary(index: int) = fst (this.ElementEdges(index - 1))
    member private this.NextBoundary(index: int) = snd (this.ElementEdges(index + 1))

    // A boundary maps to itself on both sides. An interior offset maps to the grapheme cluster edges.
    member private this.ElementEdges(index: int) =
        if index = 0 || index = this.Length then index, index
        else
            let left = sb[index - 1]
            let right = sb[index]
            if Char.IsAscii(left) && Char.IsAscii(right) && not (left = '\r' && right = '\n') then index, index
            else
                let starts =
                    match elementStarts with
                    | Some value -> value
                    | None ->
                        let value = StringInfo.ParseCombiningCharacters(this.Text)
                        elementStarts <- Some value
                        value
                let found = Array.BinarySearch(starts, index)
                if found >= 0 then index, index
                else
                    let insertion = ~~~found
                    starts[insertion - 1], if insertion < starts.Length then starts[insertion] else this.Length

    static member private IsWordSeparator(character: char) =
        Char.IsWhiteSpace(character) || "\\/.-_=;|()\"'".IndexOf(character) >= 0 || character = ':'
