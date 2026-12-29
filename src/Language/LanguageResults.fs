namespace SuperPwsh

open System
open System.Collections.Generic
open System.Management.Automation
open System.Text.Json

type internal SemanticTokens = { ResultId: string; Data: int[] }

module internal LanguageResults =
    [<Literal>]
    let private MaxDecorationLength = 200

    let private joinLines lines = lines |> Seq.filter (String.IsNullOrEmpty >> not) |> String.concat "\n"

    let rec private documentation (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Array then value.Elements() |> Seq.map documentation |> joinLines
        else
            let content = if value.ValueKind = JsonValueKind.Object then value.Field("value").String() else value.String()
            TextWidth.WithoutSgr(content).Split('\n')
            |> Array.filter (fun line -> not (line.TrimStart().StartsWith("```", StringComparison.Ordinal)))
            |> String.concat "\n"
            |> _.Trim()

    let private safeTooltip (text: string) =
        if text.Length > 2048 || Seq.exists (fun c -> Char.IsControl(c) && not ("\r\n\t".Contains(c))) text then ""
        else text

    let private decorationText (value: string) =
        if value.Length > MaxDecorationLength then None
        else
            let text = TextWidth.WithoutSgr(value)
            if String.IsNullOrWhiteSpace(text) || Seq.exists (fun c -> Char.IsControl(c) || c = '\u2028' || c = '\u2029') text then None
            else Some text

    let private decoration offset text kind =
        { Offset = offset; Text = text; Kind = kind; PaddingLeft = true; PaddingRight = false; Tooltip = "" }

    let private ordered items = items |> Seq.distinct |> Seq.sortBy (fun item -> item.Offset) |> Seq.toArray

    // Delta offsets refer to the previous encoded integer array, not decoded source positions.
    let TokenData(result: JsonElement, previous: SemanticTokens option) =
        let data, edits = result.Field("data"), result.Field("edits")
        let values = ResizeArray<int>()
        let append (source: JsonElement) =
            for value in source.Elements() do values.Add(value.Number())
        let mutable valid = true
        match previous with
        | _ when data.ValueKind = JsonValueKind.Array -> append data
        | Some prior when edits.ValueKind = JsonValueKind.Array ->
            let mutable consumed = 0
            for edit in edits.Elements() |> Seq.sortBy (fun edit -> edit.Field("start").Number()) do
                let start, count, replacement = edit.Field("start").Number(), edit.Field("deleteCount").Number(), edit.Field("data")
                if start < consumed || start > prior.Data.Length || count < 0 || count > prior.Data.Length - start ||
                   (not (replacement.IsMissing()) && replacement.ValueKind <> JsonValueKind.Array) then valid <- false
                elif valid then
                    values.AddRange(prior.Data.AsSpan(consumed, start - consumed))
                    append replacement
                    consumed <- start + count
            if valid then values.AddRange(prior.Data.AsSpan(consumed))
        | _ -> valid <- false
        if valid && values.Count % 5 = 0 && not (values.Exists(fun n -> n < 0)) then
            Some { Data = values.ToArray(); ResultId = result.Field("resultId").String() }
        else None

    let Tokens(tokens: SemanticTokens, document: LanguageDocument, legend: string[]) =
        let data = tokens.Data
        let tokens = ResizeArray<Ink>(data.Length / 5)
        let mutable line, column, index = 0, 0, 0
        while index + 4 < data.Length do
            let lines, columns, length, kind = data[index], data[index + 1], data[index + 2], data[index + 3]
            if lines <> 0 then column <- 0
            if lines < 0 || lines > Int32.MaxValue - line || columns < 0 || columns > Int32.MaxValue - column then
                index <- data.Length
            else
                line <- line + lines
                column <- column + columns
                index <- index + 5
                if length > 0 && kind >= 0 && kind < legend.Length then
                    match document.Range(line, column, length) with
                    | Some range ->
                        tokens.Add({ Start = range.Start; Length = length; Kind = legend[kind] })
                    | _ -> ()
        tokens.ToArray()

    let IsCurrentDocument(parameters: JsonElement, document: LanguageDocument) =
        let version = parameters.Field("version")
        parameters.Field("uri").String() = document.Uri && (version.IsMissing() || version.Number() = document.Version)

    // The request id normally identifies the document. Reject conflicting metadata
    // on an item without treating links in its label as document identifiers.
    let private belongsTo (document: LanguageDocument) (item: JsonElement) =
        let target, uri, version = item.Field("textDocument"), item.Field("uri"), item.Field("version")
        (target.IsMissing() || IsCurrentDocument(target, document)) &&
        (uri.IsMissing() || uri.String() = document.Uri) &&
        (version.IsMissing() || version.Number() = document.Version)

    let Diagnostics(parameters: JsonElement, document: LanguageDocument) =
        if not (IsCurrentDocument(parameters, document)) then [||]
        else
            parameters.Field("diagnostics").Elements()
            |> Seq.choose (fun value ->
                let message = TextWidth.WithoutSgr(value.Field("message").String())
                match document.Range(value.Field("range")) with
                | Some range when message.Length > 0 ->
                    Some { Start = range.Start; Length = range.Length; Message = message; Severity = value.Field("severity").Number(1) }
                | _ -> None)
            |> Seq.toArray

    let InlayHints(result: JsonElement, document: LanguageDocument) =
        result.Elements()
        |> Seq.filter (belongsTo document)
        |> Seq.choose (fun hint ->
            let label = hint.Field("label")
            let text =
                if label.ValueKind <> JsonValueKind.Array then label.String()
                else
                    let parts = label.Elements() |> Seq.map (fun part -> part.Field("value").String()) |> Seq.toArray
                    if Array.exists String.IsNullOrEmpty parts || Array.sumBy (fun (s: string) -> s.Length) parts > MaxDecorationLength then ""
                    else String.Concat(parts)
            match document.Offset(hint.Field("position")), decorationText text with
            | Some offset, Some clean ->
                let kind =
                    match hint.Field("kind").Number() with
                    | 1 -> DecorationKind.Type
                    | 2 -> DecorationKind.Parameter
                    | _ -> DecorationKind.InlayHint
                let tooltip =
                    match documentation (hint.Field("tooltip")) |> safeTooltip with
                    | "" ->
                        label.Elements()
                        |> Seq.map (fun part -> documentation (part.Field("tooltip")) |> safeTooltip)
                        |> Seq.distinct |> joinLines |> safeTooltip
                    | tip -> tip
                Some { Offset = offset; Text = clean; Kind = kind; Tooltip = tooltip
                       PaddingLeft = hint.Field("paddingLeft").ValueKind = JsonValueKind.True
                       PaddingRight = hint.Field("paddingRight").ValueKind = JsonValueKind.True }
            | _ -> None)
        |> ordered

    let InlineValues(result: JsonElement, document: LanguageDocument) =
        let mutable finish = -1
        result.Elements()
        |> Seq.filter (belongsTo document)
        |> Seq.choose (fun value ->
            // Only literal text is available without asking a debugger to evaluate an expression.
            match document.Range(value.Field("range")), decorationText (value.Field("text").String()) with
            | Some range, Some text -> Some(range, text)
            | _ -> None)
        |> Seq.distinctBy fst
        |> Seq.sortBy (fun (range, _) -> range.Start, range.Length)
        |> Seq.choose (fun (range, text) ->
            if range.Start < finish then None
            else
                finish <- range.Start + range.Length
                Some(decoration finish text DecorationKind.InlineValue))
        |> Seq.toArray

    let DiagnosticDecorations(document: LanguageDocument, diagnostics: Issue[]) =
        diagnostics
        |> Seq.choose (fun issue ->
            let range: EditRange = { Start = issue.Start; Length = issue.Length }
            if not (document.Contains(range)) then None
            else
                let kind =
                    match issue.Severity with
                    | 2 -> DecorationKind.Warning
                    | 3 -> DecorationKind.Information
                    | 4 -> DecorationKind.Hint
                    | _ -> DecorationKind.Error
                decorationText (issue.Message.ReplaceLineEndings(" ").Replace('\t', ' '))
                |> Option.map (fun text -> decoration (issue.Start + issue.Length) text kind))
        |> ordered

    let Hover(result: JsonElement) = documentation (result.Field("contents"))

    let Signature(result: JsonElement) =
        let signatures = result.Field("signatures").Elements() |> Seq.toArray
        if signatures.Length = 0 then ""
        else
            let index = result.Field("activeSignature").Number(0)
            let signature = signatures[if index < 0 || index >= signatures.Length then 0 else index]
            let raw = signature.Field("label").String()
            let label = TextWidth.WithoutSgr(raw).Trim()
            let active = signature.Field("activeParameter").Number(result.Field("activeParameter").Number())
            let parameters = signature.Field("parameters").Elements() |> Seq.toArray
            if active < 0 || active >= parameters.Length then label
            else
                let docs = documentation (parameters[active].Field("documentation"))
                if docs.Length = 0 then label
                else
                    let parameter = parameters[active].Field("label")
                    let name =
                        if parameter.ValueKind = JsonValueKind.Array && parameter.GetArrayLength() = 2 then
                            let start, finish = parameter[0].Number(), parameter[1].Number()
                            let range: EditRange = { Start = start; Length = finish - start }
                            if finish >= start && range.Valid(raw) then TextWidth.WithoutSgr(raw.Substring(start, range.Length)) else ""
                        else parameter.String()
                    label + "\n" + name + "  " + docs

    let CompletionHelp(candidate: JsonElement) =
        let detail = TextWidth.WithoutSgr(candidate.Field("detail").String()).Trim()
        let docs = documentation (candidate.Field("documentation"))
        if docs = detail then detail else joinLines [docs; detail]

    let Completion(result: JsonElement, document: LanguageDocument, request: CompletionRequest) =
        let candidates = if result.ValueKind = JsonValueKind.Array then result else result.Field("items")
        let items = ResizeArray<CompletionItem>()
        let sources = Dictionary<struct (EditRange * string), JsonElement>()
        for candidate in candidates.Elements() do
            let label = TextWidth.WithoutSgr(candidate.Field("label").String())
            let edit = candidate.Field("textEdit")
            let insertion = edit.Field("newText").String()
            let replacement = if edit.Field("range").IsMissing() then edit.Field("replace") else edit.Field("range")
            match document.Range(replacement) with
            | Some range when label.Length > 0 && insertion.Length > 0 && candidate.Field("insertTextFormat").Number() <> 2 &&
                              not (insertion |> Seq.exists (fun c -> Char.IsControl(c) && c <> '\t' && c <> '\r' && c <> '\n')) ->
                let kind =
                    match candidate.Field("kind").Number() with
                    | 2 | 5 | 10 -> CompletionResultType.Property
                    | 3 -> CompletionResultType.Command
                    | 6 when insertion.StartsWith('-') -> CompletionResultType.ParameterName
                    | 6 -> CompletionResultType.Variable
                    | 7 | 13 | 25 -> CompletionResultType.Type
                    | 9 -> CompletionResultType.Namespace
                    | 12 -> CompletionResultType.ParameterValue
                    | 14 -> CompletionResultType.Keyword
                    | 17 -> CompletionResultType.ProviderItem
                    | 18 -> CompletionResultType.History
                    | 19 -> CompletionResultType.ProviderContainer
                    | 24 -> CompletionResultType.ParameterName
                    | _ -> CompletionResultType.Text
                items.Add(CompletionItem(insertion, label, CompletionHelp(candidate), kind, Nullable range))
                sources.TryAdd(struct (range, insertion), candidate) |> ignore
            | _ -> ()
        CompletionSnapshot(request.Revision, request.Text, request.Cursor, request.Cursor, 0, items), sources
