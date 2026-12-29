namespace SuperPwsh

open System
open System.Globalization
open System.Text
open System.Text.RegularExpressions

[<Sealed; AbstractClass>]
type internal TextWidth private () =
    // Protocol validation must still see non-SGR controls.
    static let sgr = Regex(@"(?:\x1b\[|\x9b)[0-9;:]*m", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

    // CSI, OSC (including hyperlinks), DCS/SOS/PM/APC and short ESC sequences.
    static let vt =
        Regex(@"(?:\x1b\[|\x9b)[0-?]*[ -/]*(?:[@-~]|\z)|(?:\x1b[\]PX^_]|[\x90\x98\x9d-\x9f])(?:[^\x07\x1b\x9c]|\x1b[^\\])*(?:\x07|\x1b\\|\x9c|\x1b?\z)|\x1b[ -/]*[0-~]?|[\x80-\x84\x86-\x9f]",
              RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

    static member GetRuneWidth(rune: Rune) =
        let cp = rune.Value
        if cp = 0 then 0
        elif cp < 0x20 || (cp >= 0x7F && cp < 0xA0) then 0
        else
            let category = Rune.GetUnicodeCategory(rune)
            if category = UnicodeCategory.NonSpacingMark ||
               category = UnicodeCategory.EnclosingMark ||
               category = UnicodeCategory.Format then 0
            elif TextWidth.IsWide(cp) then 2
            else 1

    static member ElementWidth(element: ReadOnlySpan<char>) =
        if element.Length = 1 && Char.IsAscii(element[0]) then
            if Char.IsControl(element[0]) then 0 else 1
        else
            let mutable width = 0
            let mutable emoji = false
            for rune in element.EnumerateRunes() do
                width <- max width (TextWidth.GetRuneWidth(rune))
                if rune.Value = 0xFE0F || rune.Value = 0x20E3 then emoji <- true
            if emoji && width > 0 then 2 else width

    // Editable control characters are shown literally as replacement cells.
    static member CellWidth(element: ReadOnlySpan<char>, column: int) =
        if element[0] = '\t' then 4 - column % 4
        elif Char.IsControl(element[0]) then 1
        else TextWidth.ElementWidth(element)

    static member ColumnAfter(text: ReadOnlySpan<char>, column: int) =
        let mutable result, i = column, 0
        while i < text.Length do
            let n = StringInfo.GetNextTextElementLength(text.Slice(i))
            result <- result + TextWidth.CellWidth(text.Slice(i, n), result)
            i <- i + n
        result

    static member WithoutSgr(text: string) =
        if String.IsNullOrEmpty(text) || (not (text.Contains(char 0x1b)) && not (text.Contains(char 0x9b))) then text
        else sgr.Replace(text, "")

    static member WithoutVt(text: string) =
        if String.IsNullOrEmpty(text) || not (text.Contains('\x1b')) &&
           text.AsSpan().IndexOfAnyInRange('\x80', '\x9f') < 0 then text
        else vt.Replace(text, "")

    static member SingleLine(text: string) = TextWidth.SingleLine(text, false)

    static member SingleLine(text: string, ascii: bool) =
        if text |> Seq.forall (Char.IsControl >> not) then text
        else
            let builder = StringBuilder()
            for c in text.ReplaceLineEndings("\n") do
                if c = '\n' then builder.Append(if ascii then " / " else " ↵ ") |> ignore
                elif c = '\t' then builder.Append(' ') |> ignore
                elif Char.IsControl(c) then builder.Append('�') |> ignore
                else builder.Append(c) |> ignore
            builder.ToString()

    static member private Measure(text: ReadOnlySpan<char>) =
        let mutable width, i = 0, 0
        while i < text.Length do
            let n = StringInfo.GetNextTextElementLength(text.Slice(i))
            width <- width + TextWidth.ElementWidth(text.Slice(i, n))
            i <- i + n
        width

    static member GetDisplayWidth(text: ReadOnlySpan<char>) =
        if text.Contains('\x1b') || text.IndexOfAnyInRange('\x80', '\x9f') >= 0 then
            TextWidth.Measure(TextWidth.WithoutVt(text.ToString()).AsSpan())
        else TextWidth.Measure(text)

    static member GetDisplayWidth(text: string) = TextWidth.GetDisplayWidth(text.AsSpan())

    static member GetDisplayWidth(text: string, length: int) =
        TextWidth.GetDisplayWidth(text.AsSpan(0, Math.Clamp(length, 0, text.Length)))

    static member Truncate(text: string, maxCols: int, ellipsis: string) =
        if maxCols <= 0 || String.IsNullOrEmpty(text) then ""
        else
            // Clipped output is plain text so it cannot leak a style or an open hyperlink.
            let plain = TextWidth.WithoutVt(text)
            let available = maxCols - TextWidth.GetDisplayWidth(ellipsis)
            let mutable width, i, cut = 0, 0, 0
            while i < plain.Length && width <= maxCols do
                let n = StringInfo.GetNextTextElementLength(plain.AsSpan(i))
                width <- width + TextWidth.ElementWidth(plain.AsSpan(i, n))
                i <- i + n
                if width <= available then cut <- i
            if width <= maxCols then plain
            elif available < 0 then TextWidth.Truncate(ellipsis, maxCols, "")
            else plain.Substring(0, cut) + ellipsis

    static member WordWrap(text: string, columns: int) =
        seq {
            let mutable start = 0
            while start < text.Length && columns > 0 do
                let mutable i, used, space = start, 0, -1
                while i < text.Length && used <= columns do
                    let n = StringInfo.GetNextTextElementLength(text.AsSpan(i))
                    if Char.IsWhiteSpace(text[i]) then space <- i
                    used <- used + TextWidth.ElementWidth(text.AsSpan(i, n))
                    if used <= columns then i <- i + n
                if used > columns && space > start then i <- space
                if i = start then
                    yield "�"
                    i <- i + StringInfo.GetNextTextElementLength(text.AsSpan(i))
                else yield text.Substring(start, i - start).TrimEnd()
                start <- i
                while start < text.Length && Char.IsWhiteSpace(text[start]) do
                    start <- start + StringInfo.GetNextTextElementLength(text.AsSpan(start))
        }

    static member Truncate(text: string, maxCols: int) = TextWidth.Truncate(text, maxCols, "…")

    static member PadRightDisplay(text: string, targetCols: int) =
        let width = TextWidth.GetDisplayWidth(text.AsSpan())
        if width >= targetCols then text
        else text + String(' ', targetCols - width)

    static member private IsWide(cp: int) =
        (cp >= 0x231A && cp <= 0x231B) || (cp >= 0x23E9 && cp <= 0x23EC) ||
        cp = 0x23F0 || cp = 0x23F3 || cp = 0x2614 || cp = 0x2615 ||
        (cp >= 0x2648 && cp <= 0x2653) || cp = 0x267F || cp = 0x2693 || cp = 0x26A1 ||
        cp = 0x26AA || cp = 0x26AB || cp = 0x26BD || cp = 0x26BE || cp = 0x26C4 ||
        cp = 0x26C5 || cp = 0x26CE || cp = 0x26D4 || cp = 0x26EA || cp = 0x26F2 ||
        cp = 0x26F3 || cp = 0x26F5 || cp = 0x26FA || cp = 0x26FD || cp = 0x2705 ||
        cp = 0x270A || cp = 0x270B || cp = 0x2728 || cp = 0x274C || cp = 0x274E ||
        (cp >= 0x2753 && cp <= 0x2755) || cp = 0x2757 || (cp >= 0x2795 && cp <= 0x2797) ||
        cp = 0x27B0 || cp = 0x27BF || cp = 0x2B1B || cp = 0x2B1C || cp = 0x2B50 || cp = 0x2B55 ||
        (cp >= 0x1100 && cp <= 0x115F) || cp = 0x2329 || cp = 0x232A ||
        (cp >= 0x2E80 && cp <= 0x303E) || (cp >= 0x3040 && cp <= 0xA4CF) ||
        (cp >= 0xAC00 && cp <= 0xD7A3) || (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFE10 && cp <= 0xFE19) || (cp >= 0xFE30 && cp <= 0xFE6F) ||
        (cp >= 0xFF00 && cp <= 0xFF60) || (cp >= 0xFFE0 && cp <= 0xFFE6) ||
        (cp >= 0x1F1E6 && cp <= 0x1F1FF) || (cp >= 0x1F300 && cp <= 0x1FAFF) || (cp >= 0x20000 && cp <= 0x3FFFD)
