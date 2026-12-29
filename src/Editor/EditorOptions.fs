namespace SuperPwsh

open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Runtime.InteropServices
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.RegularExpressions

type internal InputMode =
    | Win32 = 0
    | VT = 1

type internal LayoutMode =
    | SinglePaneSwitch = 0
    | StackedSections = 1

type internal GlyphMode =
    | Unicode = 0
    | Ascii = 1
    | NerdFont = 2

type internal EnterBehavior =
    | Confirm = 0
    | ConfirmAndExecute = 1
    | ExecuteHistoryOnly = 2

type internal HistoryMode =
    | File = 0
    | MemoryOnly = 1
    | Disabled = 2

type internal HistoryMatch =
    | PrefixAndSubstring = 0
    | Prefix = 1
    | Fuzzy = 2

type internal HistoryDuplicates =
    | Consecutive = 0
    | All = 1
    | None = 2

type internal HistoryDisposition =
    | Skip = 0
    | Memory = 1
    | Disk = 2

// Keep the field available for YAML locations without adding CLR parameter text to the UI.
type internal InvalidOption(field: string, message: string, ?cause: exn) =
    inherit ArgumentException(message, field, defaultArg cause null)
    override _.Message = message

[<Sealed>]
type internal HistoryRules(skip: string[], memory: string[]) =
    static let defaults = HistoryRules([||], [||])
    let build field patterns =
        patterns |> Array.map (fun pattern ->
            try
                Regex(pattern, RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking,
                      TimeSpan.FromMilliseconds(100.))
            with error when (error :? ArgumentException || error :? NotSupportedException) ->
                raise (ArgumentException("Invalid history filter.", field, error)))
    let skipRules, memoryRules = build "SkipCommands" skip, build "MemoryOnlyCommands" memory

    static member Default = defaults
    static member DefaultPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperPwsh", "history.jsonl")

    member _.Classify(command: string, mode: HistoryMode) =
        let matches (regex: Regex) = regex.IsMatch(command)
        try
            if mode = HistoryMode.Disabled || String.IsNullOrWhiteSpace(command) || Array.exists matches skipRules then
                HistoryDisposition.Skip
            elif mode = HistoryMode.MemoryOnly || Array.exists matches memoryRules then HistoryDisposition.Memory
            else HistoryDisposition.Disk
        with :? RegexMatchTimeoutException -> HistoryDisposition.Skip

[<Sealed; AllowNullLiteral>]
type internal EditorOptions() =
    // F# emits internal accessors on this type. Only the marked settings belong in JSON.
    static let json =
        let options = JsonSerializerOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)
        options.Converters.Add(JsonStringEnumConverter(allowIntegerValues = false))
        options

    let mutable bindings = KeyBindings.Empty
    let mutable palette = Palette.Default
    let mutable rules = HistoryRules.Default

    static member Json = json

    // A patch replaces whole collections. Validation only rebuilds derived state on the copy.
    member internal this.CopyForPatch() = this.MemberwiseClone() :?> EditorOptions
    member internal this.Ui = UiText.For(this.Language)
    member internal _.Bindings = bindings
    member internal _.Palette = palette
    member internal _.Rules = rules
    [<JsonInclude>]
    member val Language = "Auto" with get, set
    [<JsonInclude>]
    member val OnlyInstalledCommands = true with get, set
    [<JsonInclude>]
    member val SpecCompletion = true with get, set
    [<JsonInclude>]
    member val BuiltInSpecs: string[] = [|"*"|] with get, set
    [<JsonInclude>]
    member val HistoryCompletion = true with get, set
    [<JsonInclude>]
    member val NativeCompletion = true with get, set
    [<JsonInclude>]
    member val AutoLoadNativeCompleters = false with get, set
    [<JsonInclude>]
    member val NativeAdapters: string[] = [|"*"|] with get, set
    [<JsonInclude>]
    member val NativeHelpCommands: string[] = [||] with get, set
    [<JsonInclude>]
    member val NativeCompletionScripts = Dictionary<string, string>() with get, set
    [<JsonInclude>]
    member val NativeCompletionTimeoutMs = 1500 with get, set
    [<JsonInclude>]
    member val InputMode = InputMode.Win32 with get, set
    [<JsonInclude>]
    member val EnterBehaviorWhenSelected = EnterBehavior.Confirm with get, set
    [<JsonInclude>]
    member val LiveInsertOnNavigate = true with get, set
    [<JsonInclude>]
    member val AutoAppendDirectorySeparator = true with get, set
    [<JsonInclude>]
    member val KeyMap = Dictionary<string, string>() with get, set
    [<JsonInclude>]
    member val LayoutMode = LayoutMode.SinglePaneSwitch with get, set
    [<JsonInclude>]
    member val MaxRows = 8 with get, set
    [<JsonInclude>]
    member val HeightPercent = Nullable<int>() with get, set
    [<JsonInclude>]
    member val MenuWidthPercent = 60 with get, set
    [<JsonInclude>]
    member val TipRows = 3 with get, set
    [<JsonInclude>]
    member val ExpandedTipRows = 8 with get, set
    [<JsonInclude>]
    member val MaxColumns = 6 with get, set
    [<JsonInclude>]
    member val MaxColumnWidth = 36 with get, set
    [<JsonInclude>]
    member val ShowPanelHeaders = true with get, set
    [<JsonInclude>]
    member val ShowHints = true with get, set
    [<JsonInclude>]
    member val ShowTooltips = true with get, set
    [<JsonInclude>]
    member val LanguageServerEnabled = true with get, set
    [<JsonInclude>]
    member val SemanticHighlighting = true with get, set
    [<JsonInclude>]
    member val DocumentHighlights = true with get, set
    [<JsonInclude>]
    member val Diagnostics = true with get, set
    [<JsonInclude>]
    member val InlayHints = true with get, set
    [<JsonInclude>]
    member val InlineValues = true with get, set
    [<JsonInclude>]
    member val InlineDiagnostics = true with get, set
    [<JsonInclude>]
    member val AutoSignatureHelp = true with get, set
    [<JsonInclude>]
    member val FormatTabSize = 4 with get, set
    [<JsonInclude>]
    member val FormatInsertSpaces = true with get, set
    [<JsonInclude>]
    member val BlockCommentHelp = true with get, set
    [<JsonInclude>]
    member val RenameParameterAlias = false with get, set
    [<JsonInclude>]
    member val HoverDelay = 0 with get, set
    [<JsonInclude>]
    member val Theme = Theme.CatppuccinMocha with get, set
    [<JsonInclude>]
    member val GlyphMode = GlyphMode.Unicode with get, set
    [<JsonInclude>]
    member val Colors = Dictionary<string, string>() with get, set
    [<JsonInclude>]
    member val HistoryMode = HistoryMode.File with get, set
    [<JsonInclude>]
    member val HistoryPath = HistoryRules.DefaultPath with get, set
    [<JsonInclude>]
    member val MaxHistory = 5000 with get, set
    [<JsonInclude>]
    member val HistoryMatch = HistoryMatch.PrefixAndSubstring with get, set
    [<JsonInclude>]
    member val HistoryDuplicates = HistoryDuplicates.Consecutive with get, set
    [<JsonInclude>]
    member val SkipCommands: string[] = [||] with get, set
    [<JsonInclude>]
    member val MemoryOnlyCommands: string[] = [||] with get, set

    member this.PanelRows(height: int) =
        let limit =
            if this.HeightPercent.HasValue then max 1 (height * this.HeightPercent.Value / 100)
            else Math.Clamp(height / 3, 3, 40)
        min this.MaxRows limit

    member this.UseConsoleDefaults() =
        this.NativeAdapters <-
            [| "git"; "dotnet"; "winget"; "gh"; "docker"; "ssh"; "taskkill"; "sc"; "schtasks"; "wsl"
               "npm"; "pnpm"; "bun"; "cmake"; "gradle"; "android"; "adb"; "emulator"; "avdmanager"; "sdkmanager" |]
        this.AutoLoadNativeCompleters <- true
        this.HistoryMatch <- HistoryMatch.Fuzzy
        this.MemoryOnlyCommands <- [| @"password|passwd|access.?token|api.?key|secret|asplaintext|bearer\s" |]

    member this.Validate([<Optional>] current: UiText) =
        let comparison = StringComparison.OrdinalIgnoreCase
        let ui = this.Ui
        if "Auto".Equals(this.Language, comparison) then this.Language <- "Auto"
        elif ui.Language.Equals(this.Language, comparison) then this.Language <- ui.Language
        else
            let previous = if isNull current then UiText.Auto else current
            raise (InvalidOption(nameof this.Language, previous["InvalidLanguage"]))

        let invalid key = raise (ArgumentException(ui[key]))
        if this.HoverDelay < 0 || this.HoverDelay > 10000 then
            raise (InvalidOption(nameof this.HoverDelay, ui["DelayRange"]))
        if not (Enum.IsDefined(this.InputMode) && Enum.IsDefined(this.Theme) && Enum.IsDefined(this.LayoutMode) &&
                Enum.IsDefined(this.GlyphMode) && Enum.IsDefined(this.EnterBehaviorWhenSelected) && Enum.IsDefined(this.HistoryMode) &&
                Enum.IsDefined(this.HistoryMatch) && Enum.IsDefined(this.HistoryDuplicates)) then invalid "InvalidEnum"
        let range name value low high =
            if value < low || value > high then
                raise (InvalidOption(name, ui.Format("OptionRange", name, low, high)))
        range (nameof this.FormatTabSize) this.FormatTabSize 1 16
        range (nameof this.MaxRows) this.MaxRows 1 40
        range (nameof this.MaxColumns) this.MaxColumns 1 16
        range (nameof this.MaxColumnWidth) this.MaxColumnWidth 8 120
        range (nameof this.MaxHistory) this.MaxHistory 1 100000
        if this.HeightPercent.HasValue then range (nameof this.HeightPercent) this.HeightPercent.Value 1 100
        range (nameof this.MenuWidthPercent) this.MenuWidthPercent 1 99
        range (nameof this.TipRows) this.TipRows 1 40
        range (nameof this.ExpandedTipRows) this.ExpandedTipRows this.TipRows 40
        if this.BuiltInSpecs <> [|"*"|] &&
           (this.BuiltInSpecs.Any(fun name -> isNull name || not (SpecCatalog.builtIns.Value.ContainsKey(name))) ||
            this.BuiltInSpecs.Distinct(StringComparer.OrdinalIgnoreCase).Count() <> this.BuiltInSpecs.Length) then
            raise (InvalidOption(nameof this.BuiltInSpecs, ui["BuiltIns"]))
        if this.NativeCompletionTimeoutMs < 100 || this.NativeCompletionTimeoutMs > 30000 then
            raise (InvalidOption(nameof this.NativeCompletionTimeoutMs, ui["TimeoutRange"]))
        let trusted = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let trust (field: string) name =
            if not (SpecCatalog.word name) || name.EndsWith(".exe", comparison) || not (trusted.Add(name)) then
                raise (InvalidOption(field, ui["TrustedTool"]))
        this.NativeHelpCommands |> Array.iter (trust (nameof this.NativeHelpCommands))
        this.NativeCompletionScripts.Keys |> Seq.iter (trust (nameof this.NativeCompletionScripts))
        for path in this.NativeCompletionScripts.Values do
            if String.IsNullOrWhiteSpace(path) || not (Path.IsPathFullyQualified(path) && path.EndsWith(".ps1", comparison)) then
                raise (InvalidOption(nameof this.NativeCompletionScripts, ui["ScriptPath"]))
        if not (Path.IsPathFullyQualified(this.HistoryPath) && String.Equals(Path.GetExtension(this.HistoryPath), ".jsonl", comparison)) then
            raise (InvalidOption(nameof this.HistoryPath, ui["HistoryPath"]))
        try this.HistoryPath <- Path.GetFullPath(this.HistoryPath)
        with error when (error :? ArgumentException || error :? NotSupportedException || error :? PathTooLongException) ->
            raise (InvalidOption(nameof this.HistoryPath, ui["HistoryPath"], error))
        try bindings <- KeyBindings(this.KeyMap, ui)
        with :? ArgumentException as error -> raise (InvalidOption(nameof this.KeyMap, error.Message, error))
        try palette <- Palette(this.Theme, this.Colors, ui)
        with :? ArgumentException as error -> raise (InvalidOption(nameof this.Colors, error.Message, error))
        try rules <- HistoryRules(this.SkipCommands, this.MemoryOnlyCommands)
        with :? ArgumentException as error ->
            raise (InvalidOption(error.ParamName, ui["HistoryFilters"], error))
