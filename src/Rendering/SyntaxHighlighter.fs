namespace SuperPwsh

open System
open System.Diagnostics
open System.Management.Automation.Language
open System.Runtime.InteropServices

[<Struct>]
type private TokenSpan = { Start: int; End: int; Color: string; Error: bool }

[<Sealed; AllowNullLiteral>]
type internal SyntaxHighlighter(input: string, [<Optional>] palette: Palette) =
    let palette = if isNull (box palette) then Palette.Default else palette
    let spans = ResizeArray<TokenSpan>()
    let length = input.Length
    let mutable tokens: Ink[] = null
    let mutable issues: Issue[] = null
    let mutable semantic: string[] = null
    let mutable underlines: bool[] = null
    let mutable highlights: bool[] = null

    let tokenColor (token: Token) =
        let has flags = (token.TokenFlags &&& flags) <> enum<TokenFlags> 0
        let role =
            if has TokenFlags.CommandName then "Command"
            elif has TokenFlags.Keyword then "Keyword"
            elif has (TokenFlags.BinaryOperator ||| TokenFlags.UnaryOperator ||| TokenFlags.AssignmentOperator) then "Operator"
            else
                match token.Kind with
                | TokenKind.Parameter | TokenKind.Number -> "Parameter"
                | TokenKind.StringLiteral | TokenKind.StringExpandable
                | TokenKind.HereStringLiteral | TokenKind.HereStringExpandable -> "String"
                | TokenKind.Variable | TokenKind.SplattedVariable -> "Keyword"
                | TokenKind.Comment -> "Muted"
                | TokenKind.Pipe | TokenKind.Semi | TokenKind.Ampersand -> "Operator"
                | _ -> "Text"
        palette[role]

    let paint (ink: Ink) role =
        if ink.Length > 0 && ink.Start >= 0 && ink.Start < length then
            semantic.AsSpan(ink.Start, min ink.Length (length - ink.Start)).Fill(role)

    do
        // Large literal pastes remain editable without running the parser on the input thread.
        if length > 0 && length <= LanguageActions.DocumentLimit then
            try
                let _, parsed, errors = Parser.ParseInput(input)
                for token in parsed do
                    let start, finish = token.Extent.StartOffset, token.Extent.EndOffset
                    if token.Kind <> TokenKind.EndOfInput && finish > start then
                        let error = errors |> Array.exists (fun e -> start < e.Extent.EndOffset && finish > e.Extent.StartOffset)
                        spans.Add({ Start = start; End = finish; Error = error
                                    Color = if error then palette["Error"] else tokenColor token })
            with ex when not (ex :? OutOfMemoryException) ->
                Trace.TraceWarning("Syntax highlighting: {0}", ex.GetType().Name)
                spans.Clear()

    member _.At(offset: int, index: byref<int>) =
        while index < spans.Count && spans[index].End <= offset do index <- index + 1
        let role = if offset >= 0 && offset < length && not (isNull semantic) then semantic[offset] else null
        let inToken = index < spans.Count && spans[index].Start <= offset
        if role = "ValidCommand" || role = "InvalidCommand" then palette[role]
        elif inToken && spans[index].Error then spans[index].Color
        elif not (isNull role) then palette[role]
        elif inToken then spans[index].Color
        else palette["Text"]

    member _.DecorationColor(kind) =
        match kind with
        | DecorationKind.Error -> palette["Error"]
        | DecorationKind.Warning -> palette["DiagnosticWarning"]
        | DecorationKind.Information | DecorationKind.Hint -> palette["DiagnosticInfo"]
        | _ -> palette["Muted"]

    member _.Underlined(offset) = offset >= 0 && offset < length && not (isNull underlines) && underlines[offset]
    member _.Highlighted(offset) = offset >= 0 && offset < length && not (isNull highlights) && highlights[offset]

    member _.SetHints(hints: DisplayHints option) =
        if length > 0 && length <= LanguageActions.DocumentLimit then
            let colors, diagnostics = match hints with Some h -> h.Tokens, h.Diagnostics | _ -> [||], [||]
            if not (Object.ReferenceEquals(tokens, colors)) then
                tokens <- colors
                highlights <- null
                semantic <- if tokens.Length = 0 then null else Array.zeroCreate length
                for ink in tokens do
                    match ink.Kind with
                    | "documentHighlight" when ink.Start >= 0 && ink.Start < length && ink.Length > 0 ->
                        if isNull highlights then highlights <- Array.zeroCreate length
                        highlights.AsSpan(ink.Start, min ink.Length (length - ink.Start)).Fill(true)
                    | "command" | "function" | "method" | "cmdlet" -> paint ink "Command"
                    | "parameter" | "commandParameter" | "number" | "enumMember" -> paint ink "Parameter"
                    | "variable" | "keyword" | "type" | "typeParameter" | "class" | "namespace"
                    | "struct" | "enum" | "interface" | "property" -> paint ink "Keyword"
                    | "string" | "regexp" -> paint ink "String"
                    | "operator" -> paint ink "Operator"
                    | "comment" -> paint ink "Muted"
                    | _ -> ()
                // Session command resolution takes precedence over syntax and server colors.
                for ink in tokens do
                    match ink.Kind with
                    | "validCommand" -> paint ink "ValidCommand"
                    | "invalidCommand" -> paint ink "InvalidCommand"
                    | _ -> ()
            if not (Object.ReferenceEquals(issues, diagnostics)) then
                issues <- diagnostics
                underlines <- if issues.Length = 0 then null else Array.zeroCreate length
                for issue in issues do
                    if issue.Start >= 0 && issue.Start <= length && issue.Length >= 0 then
                        let start = min issue.Start (length - 1)
                        underlines.AsSpan(start, Math.Clamp(issue.Length, 1, length - start)).Fill(true)
