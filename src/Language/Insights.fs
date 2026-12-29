namespace SuperPwsh

open System
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Text.Json
open System.Text.Json.Serialization

type internal Ink = { Start: int; Length: int; Kind: string }
type internal Issue = { Start: int; Length: int; Message: string; Severity: int }

type internal DecorationKind =
    | Parameter = 0
    | Type = 1
    | InlayHint = 2
    | InlineValue = 3
    | Error = 4
    | Warning = 5
    | Information = 6
    | Hint = 7

type internal InlineDecoration =
    { Offset: int
      Text: string
      Kind: DecorationKind
      PaddingLeft: bool
      PaddingRight: bool
      Tooltip: string }

[<NoComparison; NoEquality>]
type internal Insights =
    { Text: string
      Cursor: int
      Revision: int64
      Tokens: Ink[]
      Diagnostics: Issue[]
      Hover: string
      Signature: string
      Completion: CompletionSnapshot
      Actions: CompletionSnapshot
      Decorations: InlineDecoration[]
      Highlights: Ink[]
      Navigation: NavigationTarget[]
      Resolved: (CompletionItem * string) option }

    static member Empty(request: CompletionRequest) =
        { Text = request.Text; Cursor = request.Cursor; Revision = request.Revision
          Tokens = [||]; Diagnostics = [||]; Hover = ""; Signature = ""
          Completion = null; Actions = null; Decorations = [||]
          Highlights = [||]; Navigation = null; Resolved = None }

[<NoComparison; NoEquality>]
type internal DisplayHints =
    { Tokens: Ink[]
      Diagnostics: Issue[]
      Hover: string
      Signature: string
      Expanded: bool
      Prediction: string
      Decorations: InlineDecoration[] }

[<Extension; AbstractClass; Sealed>]
type internal LanguageJson private () =
    [<Extension>]
    static member Field(value: JsonElement, property: string) =
        let mutable field = JsonElement()
        if value.ValueKind = JsonValueKind.Object && value.TryGetProperty(property, &field) then field else JsonElement()

    [<Extension>]
    static member String(value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then ""
        else
            // JsonDocument defers validating escaped surrogate pairs until GetString.
            try value.GetString()
            with :? InvalidOperationException as error ->
                Diagnostics.Trace.TraceWarning("Invalid language server string: {0}", error.Message)
                ""

    [<Extension>]
    static member Number(value: JsonElement, [<Optional; DefaultParameterValue(-1)>] fallback: int) =
        let mutable number = 0
        if value.ValueKind = JsonValueKind.Number && value.TryGetInt32(&number) then number else fallback

    [<Extension>]
    static member Elements(value: JsonElement) : seq<JsonElement> =
        if value.ValueKind = JsonValueKind.Array then value.EnumerateArray() else Seq.empty

    [<Extension>]
    static member IsMissing(value: JsonElement) =
        value.ValueKind = JsonValueKind.Undefined || value.ValueKind = JsonValueKind.Null

[<Sealed; AllowNullLiteral>]
type internal LanguageDocument(uri: string, text: string, ui: UiText, version: int) =
    let starts =
        let offsets = ResizeArray<int>()
        offsets.Add(0)
        for i in 0 .. text.Length - 1 do
            if text[i] = '\n' || (text[i] = '\r' && (i + 1 = text.Length || text[i + 1] <> '\n')) then offsets.Add(i + 1)
        offsets.ToArray()

    let lineLength line =
        let mutable finish = if line + 1 < starts.Length then starts[line + 1] else text.Length
        if finish > starts[line] && text[finish - 1] = '\n' then finish <- finish - 1
        if finish > starts[line] && text[finish - 1] = '\r' then finish <- finish - 1
        finish - starts[line]

    new(uri, text) = LanguageDocument(uri, text, UiText.Auto, 1)
    new(uri, text, ui) = LanguageDocument(uri, text, ui, 1)
    member _.Uri = uri
    member _.Text = text
    member _.Ui = ui
    member _.Version = version

    member _.Line(line: int) =
        if line < 0 || line >= starts.Length then None
        else Some { Start = starts[line]; Length = lineLength line }

    member _.Contains(range: EditRange) =
        let splitsNewline i = i > 0 && i < text.Length && text[i - 1] = '\r' && text[i] = '\n'
        range.Valid(text) && not (splitsNewline range.Start || splitsNewline (range.Start + range.Length))

    member _.Position(offset: int) =
        let index = Array.BinarySearch(starts, offset)
        let line = if index < 0 then ~~~index - 1 else index
        {| line = line; character = min (offset - starts[line]) (lineLength line) |}

    member this.PositionRange(range: EditRange) =
        {| start = this.Position(range.Start); ``end`` = this.Position(range.Start + range.Length) |}

    member _.Range(line: int, column: int, length: int) =
        if line < 0 || line >= starts.Length || column < 0 || length < 0 || length > lineLength line - column then None
        else
            let range = { Start = starts[line] + column; Length = length }
            if range.Valid(text) then Some range else None

    member this.Offset(position: JsonElement) =
        this.Range(position.Field("line").Number(), position.Field("character").Number(), 0)
        |> Option.map (fun range -> range.Start)

    member this.Range(value: JsonElement) =
        match this.Offset(value.Field("start")), this.Offset(value.Field("end")) with
        | Some first, Some last when last >= first -> Some { Start = first; Length = last - first }
        | _ -> None

[<Sealed>]
type internal LanguageCapabilities(values: JsonElement) =
    let supports (value: JsonElement) = value.ValueKind = JsonValueKind.True || value.ValueKind = JsonValueKind.Object
    let signature = values.Field("signatureHelpProvider")
    let characters (provider: JsonElement) key =
        provider.Field(key).Elements() |> Seq.map (fun part -> part.String()) |> Seq.filter ((<>) "") |> Seq.toArray
    let tokens = values.Field("semanticTokensProvider")
    member val TokenTypes =
        tokens.Field("legend").Field("tokenTypes").Elements() |> Seq.map (fun token -> token.String()) |> Seq.toArray
    member val FullTokens = supports (tokens.Field("full")) with get, set
    member val RangeTokens = supports (tokens.Field("range")) with get, set
    member val DeltaTokens = supports (tokens.Field("full").Field("delta")) with get, set
    member val SyncKind = values.Field("textDocumentSync").Field("change").Number(values.Field("textDocumentSync").Number())
    member val Completion = supports (values.Field("completionProvider")) with get, set
    member val CompletionTriggers = characters (values.Field("completionProvider")) "triggerCharacters"
    member val ResolveCompletion = supports (values.Field("completionProvider").Field("resolveProvider")) with get, set
    member val Highlights = supports (values.Field("documentHighlightProvider")) with get, set
    member val Definition = supports (values.Field("definitionProvider")) with get, set
    member val References = supports (values.Field("referencesProvider")) with get, set
    member val Symbols = supports (values.Field("documentSymbolProvider")) with get, set
    member val WorkspaceSymbols = supports (values.Field("workspaceSymbolProvider")) with get, set
    member val FoldingRanges = supports (values.Field("foldingRangeProvider")) with get, set
    member val CodeLens = supports (values.Field("codeLensProvider")) with get, set
    member val ResolveCodeLens = supports (values.Field("codeLensProvider").Field("resolveProvider")) with get, set
    member val Hover = supports (values.Field("hoverProvider")) with get, set
    member val CodeActions = supports (values.Field("codeActionProvider")) with get, set
    member val Formatting = supports (values.Field("documentFormattingProvider")) with get, set
    member val RangeFormatting = supports (values.Field("documentRangeFormattingProvider")) with get, set
    member val Rename = supports (values.Field("renameProvider")) with get, set
    member val PrepareRename = values.Field("renameProvider").Field("prepareProvider").ValueKind = JsonValueKind.True with get, set
    member val InlayHints = supports (values.Field("inlayHintProvider")) with get, set
    member val InlineValues = supports (values.Field("inlineValueProvider")) with get, set
    member val SignatureHelp = supports signature with get, set
    member val SignatureTriggers = characters signature "triggerCharacters"
    member val SignatureRetriggers = characters signature "retriggerCharacters"

    static member InsertedText(request: CompletionRequest, previous: CompletionRequest) =
        let cursor = Math.Clamp(request.Cursor, 0, request.Text.Length)
        let inserted = request.Text.Length - previous.Text.Length
        let start = cursor - inserted
        if inserted > 0 && start = previous.Cursor && start >= 0 && start <= previous.Text.Length &&
           request.Text.AsSpan(0, start).SequenceEqual(previous.Text.AsSpan(0, start)) &&
           request.Text.AsSpan(cursor).SequenceEqual(previous.Text.AsSpan(start)) then
            request.Text.Substring(start, inserted)
        else ""

type internal LanguageDebugFrame = { FrameId: int; StoppedLocation: EditRange }

type internal SignatureHelpContext =
    { [<JsonInclude; JsonPropertyName("triggerKind")>]
      TriggerKind: int
      [<JsonInclude; JsonPropertyName("isRetrigger")>]
      IsRetrigger: bool
      [<JsonInclude; JsonPropertyName("triggerCharacter"); JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)>]
      TriggerCharacter: string
      [<JsonInclude; JsonPropertyName("activeSignatureHelp"); JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)>]
      ActiveSignatureHelp: JsonElement }

    static member ForRequest(request: CompletionRequest, previous: CompletionRequest,
                             capabilities: LanguageCapabilities, active: JsonElement) =
        let retrigger = active.ValueKind = JsonValueKind.Object
        let context kind character =
            { TriggerKind = kind; IsRetrigger = retrigger; TriggerCharacter = character; ActiveSignatureHelp = active }
        if request.Text = previous.Text then context 1 null
        else
            let character = LanguageCapabilities.InsertedText(request, previous)
            if Array.contains character capabilities.SignatureTriggers ||
               (retrigger && Array.contains character capabilities.SignatureRetriggers) then context 2 character
            else context 3 null
