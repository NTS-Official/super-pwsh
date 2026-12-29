namespace SuperPwsh

open System
open System.Management.Automation.Language
open System.Text.Json

module internal LanguageNavigation =
    let private caption (text: string) =
        TextWidth.Truncate(TextWidth.SingleLine(TextWidth.WithoutSgr(text)).Trim(), 240)

    let private readOnly label detail =
        { Label = label; Detail = detail; Range = Nullable() }

    let private validName (name: string) =
        not (String.IsNullOrWhiteSpace(name)) && name.Length <= 256 &&
        Char.IsLetterOrDigit(name[0]) &&
        name |> Seq.forall (fun c -> Char.IsLetterOrDigit(c) || c = '-' || c = '_' || c = '.')

    let Query(request: CompletionRequest, selection: string, kind: NavigationKind) =
        let text, cursor = request.Text, Math.Clamp(request.Cursor, 0, request.Text.Length)
        let name =
            if not (String.IsNullOrWhiteSpace(selection)) then selection.Trim()
            else
                let tree, _, _ = Parser.ParseInput(text)
                tree.FindAll((fun node -> node :? CommandAst), true)
                |> Seq.cast<CommandAst>
                |> Seq.filter (fun command ->
                    let last = command.Extent.EndOffset
                    command.Extent.StartOffset <= cursor &&
                    (cursor <= last || text.AsSpan(last, cursor - last).Trim().IsEmpty))
                |> Seq.sortByDescending (fun command -> command.Extent.StartOffset)
                |> Seq.tryPick (fun command -> Option.ofObj (command.GetCommandName()))
                |> Option.defaultValue ""
        let name = if kind = NavigationKind.Commands then name.TrimEnd('*') else name
        match name.Split('\\') with
        | [| moduleName; command |] when validName moduleName && validName command ->
            if kind = NavigationKind.ModuleDetails then Some moduleName else Some name
        | [| value |] when validName value -> Some value
        | _ -> None

    let CommandModule(result: JsonElement) =
        result.Elements()
        |> Seq.map (fun item -> item.Field("moduleName").String())
        |> Seq.tryFind validName

    let private commands (result: JsonElement) =
        result.Elements()
        |> Seq.choose (fun item ->
            let name = caption (item.Field("name").String())
            let source = caption (item.Field("moduleName").String())
            let version = caption (item.Field("moduleVersion").String())
            if name.Length = 0 then None
            else Some(readOnly name ($"{source} {version}".Trim())))

    let private moduleDetails (result: JsonElement) (ui: UiText) = seq {
        let name = caption (result.Field("name").String())
        if name.Length > 0 then
            let version = caption (result.Field("version").String())
            yield readOnly ($"{name} {version}".Trim()) ""
            for key, label in [ "description", "ModuleDescription"; "author", "ModuleAuthor"; "companyName", "ModuleCompany"
                                "powerShellVersion", "ModuleRequires"; "path", "ModulePath"; "projectUri", "ModuleWebsite" ] do
                let value = caption (result.Field(key).String())
                if value.Length > 0 then yield readOnly ui[label] value
    }

    let private commandHelp (result: JsonElement) =
        let help = result.Field("helpText").String()
        if help.Length > 1024 * 1024 then Seq.empty
        else
            help.ReplaceLineEndings("\n").Split('\n')
            |> Seq.map (fun line -> TextWidth.SingleLine(TextWidth.WithoutSgr(line)).TrimEnd())
            |> Seq.filter (String.IsNullOrWhiteSpace >> not)
            |> Seq.truncate 4096
            |> Seq.map (fun line -> readOnly (TextWidth.Truncate(line, 2048)) "")

    let private localTarget (doc: LanguageDocument) (range: EditRange) label =
        let position = doc.Position(range.Start)
        let line = doc.Line(position.line).Value
        let source = caption (doc.Text.Substring(line.Start, line.Length))
        let coordinate = $"{position.line + 1}:{position.character + 1}"
        { Label = if String.IsNullOrWhiteSpace(label) then coordinate else $"{coordinate}  {label}"
          Detail = source
          Range = Nullable range }

    // A target outside the input is a location for display, never an edit or a file to open.
    let private location (doc: LanguageDocument) label (item: JsonElement) =
        let link = not (item.Field("targetUri").IsMissing())
        let uri = item.Field(if link then "targetUri" else "uri").String()
        let range = item.Field(if link then "targetSelectionRange" else "range")
        if uri = doc.Uri then
            doc.Range(range) |> Option.map (fun span -> localTarget doc span label)
        else
            let start, finish = range.Field("start"), range.Field("end")
            let line, column = start.Field("line").Number(), start.Field("character").Number()
            let lastLine, lastColumn = finish.Field("line").Number(), finish.Field("character").Number()
            match Uri.TryCreate(uri, UriKind.Absolute) with
            | true, address when address.IsFile && line >= 0 && column >= 0 && lastColumn >= 0 &&
                                  (lastLine, lastColumn) >= (line, column) ->
                let path = caption address.LocalPath
                let coordinate = $"{int64 line + 1L}:{int64 column + 1L}"
                Some { Label = if String.IsNullOrWhiteSpace(label) then coordinate else $"{coordinate}  {label}"
                       Detail = path; Range = Nullable() }
            | _ -> None

    let private symbols doc (items: JsonElement) =
        let rec collect (entries: JsonElement) = seq {
            for item in entries.Elements() do
                let label = caption (item.Field("name").String())
                let target = item.Field("location")
                if label.Length > 0 then
                    if target.IsMissing() then
                        let selection = item.Field("selectionRange")
                        let range = if selection.IsMissing() then item.Field("range") else selection
                        match (doc: LanguageDocument).Range(range) with
                        | Some span -> yield localTarget doc span label
                        | None -> ()
                    else
                        match location doc label target with
                        | Some symbol -> yield symbol
                        | None -> ()
                yield! collect (item.Field("children"))
        }
        collect items

    let private foldingRange (doc: LanguageDocument) (item: JsonElement) =
        let first, last = item.Field("startLine").Number(), item.Field("endLine").Number()
        match doc.Line(first), doc.Line(last) with
        | Some start, Some finish when first <= last ->
            let column field fallback =
                let value = item.Field(field)
                if value.IsMissing() then fallback else value.Number()
            let left, right = column "startCharacter" 0, column "endCharacter" finish.Length
            let range = { Start = start.Start + left; Length = finish.Start + right - start.Start - left }
            if left < 0 || left > start.Length || right < 0 || right > finish.Length || range.Length <= 0 ||
               not (doc.Contains(range)) then None
            else
                let label = caption (item.Field("collapsedText").String())
                let target = localTarget doc range label
                Some { target with Label = $"{first + 1}–{last + 1}  {label}".TrimEnd() }
        | _ -> None

    let private codeLens (doc: LanguageDocument) (item: JsonElement) =
        let title = caption (item.Field("command").Field("title").String())
        let uri = item.Field("data").Field("uri")
        match doc.Range(item.Field("range")) with
        | Some range when title.Length > 0 && (uri.IsMissing() || uri.String() = doc.Uri) ->
            Some(localTarget doc range title)
        | _ -> None

    let Targets(kind, result: JsonElement, doc: LanguageDocument) =
        match kind with
        | NavigationKind.Commands -> commands result
        | NavigationKind.CommandHelp -> commandHelp result
        | NavigationKind.ModuleDetails -> moduleDetails result doc.Ui
        | NavigationKind.Definition | NavigationKind.References ->
            let items = if result.ValueKind = JsonValueKind.Object then Seq.singleton result else result.Elements()
            items |> Seq.choose (location doc "")
        | NavigationKind.Symbols | NavigationKind.WorkspaceSymbols -> symbols doc result
        | NavigationKind.FoldingRanges -> result.Elements() |> Seq.choose (foldingRange doc)
        | NavigationKind.CodeLens when result.ValueKind = JsonValueKind.Object -> codeLens doc result |> Option.toList |> List.toSeq
        | NavigationKind.CodeLens -> result.Elements() |> Seq.choose (codeLens doc)
        | _ -> Seq.empty
        |> fun items -> if kind = NavigationKind.CommandHelp then items else items |> Seq.distinct |> Seq.truncate 512
        |> Seq.toArray

    // PSES 4.7 can omit data-file keys from both document and workspace symbols.
    let DataKeys(path, text: string, query: string) = seq {
        let ast, _, errors = Parser.ParseInput(text)
        if errors.Length = 0 && not (isNull ast.EndBlock) && ast.EndBlock.Statements.Count = 1 then
            match ast.EndBlock.Statements[0] with
            | :? PipelineAst as pipeline ->
                match pipeline.GetPureExpression() with
                | :? HashtableAst as table ->
                    for key, _ in table.KeyValuePairs do
                        match key with
                        | :? StringConstantExpressionAst as name when name.Value.Contains(query, StringComparison.OrdinalIgnoreCase) ->
                            let extent = name.Extent
                            yield readOnly $"{extent.StartLineNumber}:{extent.StartColumnNumber}  {caption name.Value}" (caption path)
                        | _ -> ()
                | _ -> ()
            | _ -> ()
    }

    let Highlights(result: JsonElement, doc: LanguageDocument) =
        result.Elements()
        |> Seq.choose (fun item ->
            match doc.Range(item.Field("range")) with
            | Some range when range.Length > 0 ->
                Some { Start = range.Start; Length = range.Length; Kind = "documentHighlight" }
            | _ -> None)
        |> Seq.distinct
        |> Seq.truncate 1024
        |> Seq.toArray
