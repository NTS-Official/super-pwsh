namespace SuperPwsh

open System
open System.Globalization
open System.Text
open System.Text.RegularExpressions

[<Sealed; AbstractClass>]
type internal TextWidth private () =
    static let sgr = Regex(@"(?:\x1b\[|\x9b)[0-9;:]*m", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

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

    static member CellWidth(rune: Rune, column: int) =
        if rune.Value = int '\t' then 4 - column % 4
        elif Rune.IsControl(rune) then 1
        else TextWidth.GetRuneWidth(rune)

    static member ColumnAfter(text: ReadOnlySpan<char>, column: int) =
        let mutable result = column
        for rune in text.EnumerateRunes() do
            result <- result + TextWidth.CellWidth(rune, result)
        result

    static member WithoutSgr(text: string) =
        if String.IsNullOrEmpty(text) || (not (text.Contains(char 0x1b)) && not (text.Contains(char 0x9b))) then text
        else sgr.Replace(text, "")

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

    static member GetDisplayWidth(text: ReadOnlySpan<char>) =
        let mutable width = 0
        for rune in text.EnumerateRunes() do
            width <- width + TextWidth.GetRuneWidth(rune)
        width

    static member GetDisplayWidth(text: string) = TextWidth.GetDisplayWidth(text.AsSpan())

    static member GetDisplayWidth(text: string, length: int) =
        let clamped = Math.Clamp(length, 0, text.Length)
        TextWidth.GetDisplayWidth(text.AsSpan(0, clamped))

    static member Truncate(text: string, maxCols: int, ellipsis: string) =
        if maxCols <= 0 || String.IsNullOrEmpty(text) then ""
        else
            let available = maxCols - TextWidth.GetDisplayWidth(ellipsis)
            let mutable width, index, cut = 0, 0, 0
            while index < text.Length && width <= maxCols do
                let mutable rune = Rune()
                let mutable consumed = 0
                Rune.DecodeFromUtf16(text.AsSpan(index), &rune, &consumed) |> ignore
                width <- width + TextWidth.GetRuneWidth(rune)
                index <- index + consumed
                if width <= available then cut <- index
            if width <= maxCols then text
            elif available <= 0 then ellipsis.Substring(0, min ellipsis.Length maxCols)
            else text.Substring(0, cut) + ellipsis

    static member Truncate(text: string, maxCols: int) = TextWidth.Truncate(text, maxCols, "…")

    static member PadRightDisplay(text: string, targetCols: int) =
        let width = TextWidth.GetDisplayWidth(text.AsSpan())
        if width >= targetCols then text
        else text + String(' ', targetCols - width)

    static member private IsWide(cp: int) =
        (cp >= 0x1100 && cp <= 0x115F) || cp = 0x2329 || cp = 0x232A ||
        (cp >= 0x2E80 && cp <= 0x303E) || (cp >= 0x3040 && cp <= 0xA4CF) ||
        (cp >= 0xAC00 && cp <= 0xD7A3) || (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFE10 && cp <= 0xFE19) || (cp >= 0xFE30 && cp <= 0xFE6F) ||
        (cp >= 0xFF00 && cp <= 0xFF60) || (cp >= 0xFFE0 && cp <= 0xFFE6) ||
        (cp >= 0x1F300 && cp <= 0x1F9FF) || (cp >= 0x20000 && cp <= 0x3FFFD)
