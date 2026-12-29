namespace SuperPwsh

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open YamlDotNet.Core
open YamlDotNet.Core.Events

/// Settings consumed by the module and the managed profile only during startup.
type StartupSettings =
    { AutoEnable: bool
      Specs: string[]
      Scripts: string[] }
    static member Default = { AutoEnable = true; Specs = [||]; Scripts = [||] }

module internal YamlConfiguration =
    exception private InvalidYamlValue of Mark * string

    let private defaults = EditorOptions()

    // Only these grouped names are part of the YAML interface. Keep the flat JSON contract separate.
    let private groups =
        dict [
            "startup", dict [
                "autoEnable", nameof StartupSettings.Default.AutoEnable
                "specs", nameof StartupSettings.Default.Specs
                "scripts", nameof StartupSettings.Default.Scripts ]
            "lsp", dict [
                "enabled", nameof defaults.LanguageServerEnabled
                "semanticHighlighting", nameof defaults.SemanticHighlighting
                "documentHighlights", nameof defaults.DocumentHighlights
                "diagnostics", nameof defaults.Diagnostics
                "inlineDiagnostics", nameof defaults.InlineDiagnostics
                "inlayHints", nameof defaults.InlayHints
                "inlineValues", nameof defaults.InlineValues
                "autoSignatureHelp", nameof defaults.AutoSignatureHelp
                "formatTabSize", nameof defaults.FormatTabSize
                "formatInsertSpaces", nameof defaults.FormatInsertSpaces
                "blockCommentHelp", nameof defaults.BlockCommentHelp
                "renameParameterAlias", nameof defaults.RenameParameterAlias
                "hoverDelay", nameof defaults.HoverDelay ]
            "panel", dict [
                "layoutMode", nameof defaults.LayoutMode
                "maxRows", nameof defaults.MaxRows
                "heightPercent", nameof defaults.HeightPercent
                "menuWidthPercent", nameof defaults.MenuWidthPercent
                "maxColumns", nameof defaults.MaxColumns
                "maxColumnWidth", nameof defaults.MaxColumnWidth
                "tipRows", nameof defaults.TipRows
                "expandedTipRows", nameof defaults.ExpandedTipRows
                "showHeaders", nameof defaults.ShowPanelHeaders
                "showHints", nameof defaults.ShowHints
                "showTooltips", nameof defaults.ShowTooltips ]
            "appearance", dict [
                "language", nameof defaults.Language
                "theme", nameof defaults.Theme
                "glyphMode", nameof defaults.GlyphMode
                "colors", nameof defaults.Colors ]
            "editor", dict [
                "inputMode", nameof defaults.InputMode
                "enterBehaviorWhenSelected", nameof defaults.EnterBehaviorWhenSelected
                "liveInsertOnNavigate", nameof defaults.LiveInsertOnNavigate
                "autoAppendDirectorySeparator", nameof defaults.AutoAppendDirectorySeparator
                "keyMap", nameof defaults.KeyMap ]
            "completion", dict [
                "onlyInstalledCommands", nameof defaults.OnlyInstalledCommands
                "spec", nameof defaults.SpecCompletion
                "builtInSpecs", nameof defaults.BuiltInSpecs
                "history", nameof defaults.HistoryCompletion
                "native", nameof defaults.NativeCompletion ]
            "native", dict [
                "autoLoad", nameof defaults.AutoLoadNativeCompleters
                "adapters", nameof defaults.NativeAdapters
                "helpCommands", nameof defaults.NativeHelpCommands
                "scripts", nameof defaults.NativeCompletionScripts
                "timeoutMs", nameof defaults.NativeCompletionTimeoutMs ]
            "history", dict [
                "mode", nameof defaults.HistoryMode
                "path", nameof defaults.HistoryPath
                "maxEntries", nameof defaults.MaxHistory
                "match", nameof defaults.HistoryMatch
                "duplicates", nameof defaults.HistoryDuplicates
                "skipCommands", nameof defaults.SkipCommands
                "memoryOnlyCommands", nameof defaults.MemoryOnlyCommands ]
        ]

    let private scalar (ui: UiText) (value: Scalar) : JsonNode =
        let text = value.Value
        if value.Style <> ScalarStyle.Plain then JsonValue.Create(text)
        else
            match text with
            | "" | "~" | "null" | "Null" | "NULL" -> null
            | "true" | "True" | "TRUE" -> JsonValue.Create(true)
            | "false" | "False" | "FALSE" -> JsonValue.Create(false)
            | _ ->
                match Int32.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) with
                | true, number -> JsonValue.Create(number)
                | _ when Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) |> fst ->
                    // No public setting accepts a fractional or out-of-range number.
                    raise (InvalidYamlValue(value.Start, ui["ConfigSyntax"]))
                | _ -> JsonValue.Create(text)

    let private parse (input: TextReader) (directory: string) (home: string) (ui: UiText) (locations: Dictionary<string, Mark>) =
        let parser = Parser(input) :> IParser
        let invalid (node: ParsingEvent) message = raise (InvalidYamlValue(node.Start, message))
        let checkNode () =
            match parser.Current with
            | :? NodeEvent as node when node.Tag.IsEmpty && node.Anchor.IsEmpty -> ()
            | node -> invalid node ui["ConfigSyntax"]

        let readText () =
            checkNode ()
            let token = parser.Consume<Scalar>()
            let value = scalar ui token
            if isNull value || value.GetValueKind() <> JsonValueKind.String then invalid token ui["ConfigSyntax"]
            token

        let resolve (token: Scalar) =
            let path = token.Value
            if String.IsNullOrWhiteSpace(path) then invalid token ui["ConfigSyntax"]
            try
                if path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal) then
                    Path.GetFullPath(path.Substring(2), home)
                else Path.GetFullPath(path, directory)
            with error when (error :? ArgumentException || error :? NotSupportedException || error :? PathTooLongException) ->
                invalid token ui["ConfigSyntax"]

        let readMap visit =
            checkNode ()
            parser.Consume<MappingStart>() |> ignore
            let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            while not (parser.Current :? MappingEnd) do
                let key = readText ()
                if not (names.Add(key.Value)) then invalid key (ui.Format("DuplicateOption", key.Value))
                visit key
            parser.Consume<MappingEnd>() |> ignore

        let readValue field : JsonNode =
            checkNode ()
            match parser.Current with
            | :? SequenceStart ->
                parser.Consume<SequenceStart>() |> ignore
                let values = JsonArray()
                while not (parser.Current :? SequenceEnd) do
                    let token = readText ()
                    let pathList = field = nameof StartupSettings.Default.Specs || field = nameof StartupSettings.Default.Scripts
                    values.Add(if pathList then resolve token else token.Value)
                parser.Consume<SequenceEnd>() |> ignore
                values
            | :? MappingStart ->
                let values = JsonObject()
                readMap (fun key ->
                    let token = readText ()
                    values[key.Value] <- JsonValue.Create(if field = nameof defaults.NativeCompletionScripts then resolve token else token.Value))
                values
            | _ ->
                let token = parser.Consume<Scalar>()
                let value = scalar ui token
                if isNull value || value.GetValueKind() <> JsonValueKind.String then value
                elif field = nameof defaults.HistoryPath then JsonValue.Create(resolve token)
                // The JSON enum converter accepts comma-separated flags even for single-choice enums.
                elif token.Value.Contains(',') then invalid token (ui.Format("InvalidOptions", field))
                else value

        let patch = JsonObject()
        let mutable startup = StartupSettings.Default
        parser.Consume<StreamStart>() |> ignore
        if not (parser.Current :? StreamEnd) then
            parser.Consume<DocumentStart>() |> ignore
            readMap (fun group ->
                match groups.TryGetValue(group.Value) with
                | false, _ -> invalid group (ui.Format("UnknownOption", group.Value))
                | true, fields ->
                    readMap (fun key ->
                        match fields.TryGetValue(key.Value) with
                        | false, _ -> invalid key (ui.Format("UnknownOption", group.Value + "." + key.Value))
                        | true, field ->
                            locations.Add(field, key.Start)
                            let value = readValue field
                            if group.Value <> "startup" then patch[field] <- value
                            elif not (isNull value) then
                                try
                                    if field = nameof startup.AutoEnable then
                                        startup <- { startup with AutoEnable = value.Deserialize<bool>() }
                                    elif field = nameof startup.Specs then
                                        startup <- { startup with Specs = value.Deserialize<string[]>() }
                                    else startup <- { startup with Scripts = value.Deserialize<string[]>() }
                                with :? JsonException -> invalid key (ui.Format("InvalidOptions", field))))

            parser.Consume<DocumentEnd>() |> ignore
        parser.Consume<StreamEnd>() |> ignore
        startup, patch

    let load (path: string) home (ui: UiText) applyPatch =
        let locations = Dictionary<string, Mark>()
        let fail (mark: Mark) message =
            raise (InvalidDataException(ui.Format("ConfigError", path, mark.Line, mark.Column, message)))
        let location key =
            match locations.TryGetValue(key) with
            | true, mark -> mark
            | _ when key = nameof defaults.ExpandedTipRows && locations.ContainsKey(nameof defaults.TipRows) ->
                locations[nameof defaults.TipRows]
            | _ -> Mark.Empty
        try
            match Path.GetExtension(path).ToLowerInvariant() with
            | ".yml" | ".yaml" -> ()
            | _ -> fail Mark.Empty ui["OptionFile"]
            use input = new StreamReader(path, UTF8Encoding(false, true))
            let startup, patch = StartupProfile.measure "yaml" (fun () -> parse input (Path.GetDirectoryName(path)) home ui locations)
            StartupProfile.measure "binding" (fun () -> applyPatch patch)
            startup
        with
        | InvalidYamlValue(mark, message) -> fail mark message
        | :? YamlException as error -> fail error.Start ui["ConfigSyntax"]
        | :? JsonException as error ->
            let key = if isNull error.Path then "" else error.Path.TrimStart('$', '.').Split([|'.'; '['|])[0]
            fail (location key) (ui.Format("InvalidOptions", key))
        | :? InvalidOption as error ->
            fail (location error.ParamName) error.Message
        | error when (error :? IOException || error :? UnauthorizedAccessException || error :? DecoderFallbackException) ->
            fail Mark.Empty ui["ConfigRead"]
