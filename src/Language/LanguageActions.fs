namespace SuperPwsh

open System
open System.Management.Automation
open System.Management.Automation.Language
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

type internal CommentTarget =
    { FunctionText: string
      InsertAt: int
      Indent: string }

module internal LanguageActions =
    [<Literal>]
    let DocumentLimit = 65536

    let private placeholder = Regex(@"\$\{[0-9]+:([^{}]*)\}", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

    let CanRename(result: JsonElement, document: LanguageDocument, cursor: int) =
        let range = result.Field("range")
        if result.Field("defaultBehavior").ValueKind = JsonValueKind.True then
            range.IsMissing() && document.Contains({ Start = cursor; Length = 0 })
        else
            let span = if range.IsMissing() then result else range
            match document.Range(span) with
            | Some value -> value.Length > 0 && value.Start <= cursor && cursor <= value.Start + value.Length
            | None -> false

    let private replace (document: LanguageDocument) (range: EditRange) (text: string) title =
        if not (document.Contains(range)) || String.IsNullOrWhiteSpace(text) ||
           text.Length > DocumentLimit || document.Text.Length - range.Length + text.Length > DocumentLimit ||
           text |> Seq.exists (fun c -> Char.IsControl(c) && c <> '\n' && c <> '\t') then null
        else
            let revised = document.Text.Remove(range.Start, range.Length).Insert(range.Start, text)
            if revised = document.Text then null
            else CompletionItem(revised, document.Ui[title], revised, CompletionResultType.Text,
                                Nullable { Start = 0; Length = document.Text.Length })

    let ExpandAlias(result: JsonElement, document: LanguageDocument, range: EditRange) =
        let expanded = LineBuffer.NormalizeNewlines(result.Field("text").String())
        replace document range expanded "ExpandAlias"

    let CommentTarget(document: LanguageDocument, cursor: int) =
        let tree, _, _ = Parser.ParseInput(document.Text)
        let candidates =
            tree.FindAll((fun node -> node :? FunctionDefinitionAst), true)
            |> Seq.cast<FunctionDefinitionAst>
            |> Seq.filter (fun fn ->
                let start = fn.Extent.StartOffset
                (start <= cursor && cursor <= fn.Extent.EndOffset) ||
                (cursor >= 0 && cursor < start && document.Text.AsSpan(cursor, start - cursor).Trim().IsEmpty))
            |> Seq.sortByDescending (fun fn -> fn.Extent.StartOffset)
        match Seq.tryHead candidates with
        | Some fn when isNull (fn.GetHelpContent()) ->
            let offset = fn.Extent.StartOffset
            let line = document.Line(document.Position(offset).line).Value
            let indent = document.Text.Substring(line.Start, offset - line.Start)
            if indent |> Seq.forall (fun c -> c = ' ' || c = '\t') then
                Some { FunctionText = fn.Extent.Text; InsertAt = line.Start; Indent = indent }
            else None
        | _ -> None

    let CommentHelp(result: JsonElement, document: LanguageDocument, target: CommentTarget) =
        let content = result.Field("content")
        if content.ValueKind <> JsonValueKind.Array || content.GetArrayLength() < 3 || content.GetArrayLength() > 1024 then null
        else
            // PSES returns VS Code snippets. Only accept a complete block or a template made entirely of comment lines.
            let lines = content.EnumerateArray() |> Seq.map (fun line -> placeholder.Replace(line.String(), "$1")) |> Seq.toArray
            let validLine (line: string) =
                not (line.Contains("<#") || line.Contains("#>") || line.Contains('\n') || line.Contains('\r'))
            let length = lines |> Array.sumBy (fun line -> target.Indent.Length + line.Length + 1)
            let block = lines[0] = "<#" && Array.last lines = "#>" && Array.forall validLine lines[1..lines.Length - 2]
            let comments = lines |> Array.forall (fun line -> line.StartsWith('#') && validLine line)
            if length > DocumentLimit || not (block || comments) ||
               content.EnumerateArray() |> Seq.exists (fun line -> line.ValueKind <> JsonValueKind.String) then null
            else
                // Adjacent ordinary comments would become part of the help block in PowerShell.
                let separator =
                    match document.Line(document.Position(target.InsertAt).line - 1) with
                    | Some previous when not (document.Text.AsSpan(previous.Start, previous.Length).Trim().IsEmpty) -> "\n"
                    | _ -> ""
                let text =
                    lines
                    |> Array.map (fun line -> if line.Length = 0 then "" else target.Indent + line)
                    |> String.concat "\n"
                replace document { Start = target.InsertAt; Length = 0 } (separator + text + "\n") "CommentHelp"

    let private clean text =
        TextWidth.WithoutSgr(text)
        |> Seq.filter (Char.IsControl >> not)
        |> Seq.truncate 200
        |> Seq.toArray
        |> String
        |> _.Trim()

    // Only accept edits to this exact version of the current in-memory document.
    let private workspaceEdits (workspace: JsonElement) (document: LanguageDocument) =
        let changes, documents = workspace.Field("changes"), workspace.Field("documentChanges")
        if documents.ValueKind = JsonValueKind.Array && documents.GetArrayLength() = 1 && changes.IsMissing() then
            let entry = documents[0]
            let target = entry.Field("textDocument")
            if entry.Field("kind").ValueKind = JsonValueKind.Undefined && LanguageResults.IsCurrentDocument(target, document) then
                entry.Field("edits")
            else JsonElement()
        elif changes.ValueKind = JsonValueKind.Object && documents.IsMissing() then
            match changes.EnumerateObject() |> Seq.truncate 2 |> Seq.toList with
            | [property] when property.Name = document.Uri -> property.Value
            | _ -> JsonElement()
        else JsonElement()

    let private build (document: LanguageDocument) (changes: JsonElement) title =
        if changes.ValueKind <> JsonValueKind.Array || changes.GetArrayLength() = 0 ||
           changes.GetArrayLength() > 512 || document.Text.Length > DocumentLimit then null
        else
            let edits = ResizeArray<EditRange * string>()
            let mutable length = document.Text.Length
            let mutable valid = true
            for change in changes.EnumerateArray() do
                let replacement = change.Field("newText")
                match document.Range(change.Field("range")) with
                | Some range when valid && replacement.ValueKind = JsonValueKind.String &&
                                  change.Field("annotationId").ValueKind <> JsonValueKind.String ->
                    let insertion = LineBuffer.NormalizeNewlines(replacement.GetString())
                    length <- length + insertion.Length - range.Length
                    valid <- length >= 0 && length <= DocumentLimit && insertion.Length <= DocumentLimit &&
                             not (insertion |> Seq.exists (fun c -> Char.IsControl(c) && c <> '\t' && c <> '\n'))
                    edits.Add(range, insertion)
                | _ -> valid <- false
            if not valid then null
            else
                let output = StringBuilder(length)
                // PSES inserts [Alias(...)] immediately before replacing the parameter at the same offset.
                // Stable order allows preceding insertions, while a replacement consumes the range.
                let mutable offset = 0
                for range, insertion in edits |> Seq.sortBy (fun (range, _) -> range.Start) do
                    if range.Start < offset then valid <- false
                    elif valid then
                        output.Append(document.Text, offset, range.Start - offset).Append(insertion) |> ignore
                        offset <- range.Start + range.Length
                if not valid then null
                else
                    let revised = output.Append(document.Text, offset, document.Text.Length - offset).ToString()
                    if revised = document.Text then null
                    else CompletionItem(revised, title, revised, CompletionResultType.Text, Nullable { Start = 0; Length = document.Text.Length })

    let CodeActions(result: JsonElement, document: LanguageDocument) =
        result.Elements()
        |> Seq.truncate 64
        |> Seq.choose (fun action ->
            let title = clean (action.Field("title").String())
            if title.Length = 0 || action.Field("disabled").ValueKind = JsonValueKind.Object then None
            else
                let label = if action.Field("kind").String().StartsWith("refactor", StringComparison.Ordinal) then "Refactor" else "QuickFix"
                let edits = workspaceEdits (action.Field("edit")) document
                build document edits (document.Ui[label] + ": " + title) |> Option.ofObj)

    let Format(result: JsonElement, document: LanguageDocument) = build document result document.Ui["Format"]

    let FormatSelection(result: JsonElement, document: LanguageDocument, selection: EditRange) =
        // PSES may return a whole-document replacement even for rangeFormatting.
        let item = build document result document.Ui["FormatSelection"]
        if isNull item || not (document.Contains(selection)) then null
        else
            let prefix = document.Text.AsSpan(0, selection.Start)
            let suffix = document.Text.AsSpan(selection.Start + selection.Length)
            let revised = item.CompletionText.AsSpan()
            if revised.Length >= prefix.Length + suffix.Length && revised.StartsWith(prefix) && revised.EndsWith(suffix) then item
            else null

    let FormatFragment(result: JsonElement, fragment: LanguageDocument, document: LanguageDocument, selection: EditRange) =
        let edit = Format(result, fragment)
        if isNull edit then null else replace document selection edit.CompletionText "FormatSelection"

    let Rename(result: JsonElement, document: LanguageDocument, name: string) =
        build document (workspaceEdits result document) (document.Ui.Format("RenameTo", clean name))
