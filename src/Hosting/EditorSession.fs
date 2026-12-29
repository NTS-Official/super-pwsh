namespace SuperPwsh

open System
open System.Collections.Generic
open System.IO
open System.Management.Automation
open System.Text.Json
open System.Text.Json.Nodes

// State belongs to the importing module instance. Each prompt sees one validated set of options.
[<Sealed>]
type EditorSession private (directory: string, engine: EngineIntrinsics, fallback: ScriptBlock option) as this =
    static let optionFields = lazy (
        let fields = Dictionary<string, Reflection.PropertyInfo>(StringComparer.OrdinalIgnoreCase)
        for field in typeof<EditorOptions>.GetProperties(Reflection.BindingFlags.Instance ||| Reflection.BindingFlags.NonPublic ||| Reflection.BindingFlags.Public) do
            if field.IsDefined(typeof<System.Text.Json.Serialization.JsonIncludeAttribute>, false) then fields.Add(field.Name, field)
        fields)

    let mutable language: LanguageService = null
    let mutable history: HistoryStore = null
    let mutable options = EditorOptions()
    let mutable firstPrompt = true
    let mutable readerEnabled = false
    let installed = InstalledCommands()
    let specs = SpecRegistry()
    let host = if fallback.IsSome then null else engine
    let serverScript =
        if isNull directory || fallback.IsSome then null
        else Path.Combine(directory, "PSES", "PowerShellEditorServices", "Start-EditorServices.ps1")

    let defaults (next: EditorOptions) =
        if not (isNull host || Console.IsInputRedirected || Console.IsOutputRedirected) then next.UseConsoleDefaults()
        next.Validate()

    let hook =
        if isNull serverScript then null
        else
            defaults options
            CallerHook.bind "[Diagnostics.DebuggerHidden()] param() $owner.ReadLine()" this

    let adapters =
        if isNull directory then null
        else new NativeAdapterSession(directory, engine, defaultArg fallback null)

    let closeLanguage () =
        if not (isNull language) then
            language.Dispose()
            language <- null

    let validateAdapters (next: EditorOptions) =
        if not (isNull adapters) then adapters.ValidateNames(next)

    let apply (next: EditorOptions) =
        if not (isNull adapters) then
            adapters.SetEnabled(readerEnabled && next.AutoLoadNativeCompleters && next.NativeCompletion)
            adapters.Configure(next)
        if not (String.Equals(options.HistoryPath, next.HistoryPath, StringComparison.OrdinalIgnoreCase)) then history <- null
        elif not (isNull history) then history.SetPolicy(next)
        if not next.LanguageServerEnabled then closeLanguage ()
        options <- next

    let validatedPatch (reset: EditorOptions) (patch: JsonObject) =
        let ui = options.Ui
        let next = options.CopyForPatch()
        let keys = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        for KeyValue(key, value) in patch do
            match optionFields.Value.TryGetValue(key) with
            | false, _ -> raise (ArgumentException(ui.Format("UnknownOption", key)))
            | true, field ->
                if not (keys.Add(field.Name)) then raise (ArgumentException(ui.Format("DuplicateOption", key)))
                try
                    let setting =
                        if isNull value then field.GetValue(reset)
                        else value.Deserialize(field.PropertyType, EditorOptions.Json)
                    field.SetValue(next, setting)
                with :? JsonException as error ->
                    let suffix = if isNull error.Path then "" else error.Path.TrimStart('$')
                    raise (JsonException(error.Message, "$." + field.Name + suffix, error.LineNumber, error.BytePositionInLine, error))
        next.Validate(ui)
        validateAdapters next
        next

    let loadYaml path home onValidated =
        let reset = EditorOptions()
        defaults reset
        YamlConfiguration.load path home options.Ui (validatedPatch reset >> onValidated)

    new() = new EditorSession(null, null, None)
    new(directory, host) = new EditorSession(directory, host, None)
    new(directory, host, fallback: ScriptBlock) = new EditorSession(directory, host, Some fallback)

    member _.ServerScript = serverScript
    member val PreviousHistory: string = null with get, set
    member _.ReaderHook = hook
    member _.Adapters = adapters
    member _.Messages = options.Ui
    member internal _.Options = options
    member _.LanguageStatus =
        if not options.LanguageServerEnabled then "Disabled"
        elif not (isNull language) then language.Status
        elif File.Exists(serverScript) then "Stopped"
        else "Unavailable"
    member this.LanguageStatusDisplay = options.Ui["Status" + this.LanguageStatus.Split(' ', 2).[0]]
    member _.LanguageServerPowerShellVersion = if isNull language then "" else language.PowerShellVersion
    member _.RestartLanguageServer() =
        if not options.LanguageServerEnabled then invalidOp options.Ui["LanguageServerDisabled"]
        if not (isNull language) then language.Restart()

    member internal _.GetOrCreateLanguageService() =
        if options.LanguageServerEnabled && isNull language && not (isNull serverScript) then
            language <- new LanguageService(serverScript)
        language

    member _.SetReaderEnabled(enabled: bool) =
        if not enabled then closeLanguage ()
        if not (isNull adapters) then
            adapters.Configure(options)
            adapters.SetEnabled(enabled && options.AutoLoadNativeCompleters && options.NativeCompletion)
        readerEnabled <- enabled

    member _.ClearCompletionCache() =
        installed.Clear()
        if not (isNull adapters) then adapters.ClearCache()

    member _.RegisterSpec(json, force) = specs.Register(json, force, options.Ui)
    member _.UnregisterSpec(name) = specs.Remove(name, options.Ui)
    member _.GetSpecs() = specs.List(options)
    member _.Configuration = JsonSerializer.Serialize(options, EditorOptions.Json)

    /// A null field restores its default. Reject an invalid patch before changing session state.
    member this.Configure(json: string) =
        let ui = options.Ui
        try
            let parsing = JsonDocumentOptions(MaxDepth = 12, AllowDuplicateProperties = false)
            let patch =
                match JsonNode.Parse(json, documentOptions = parsing) with
                | :? JsonObject as value -> value
                | _ -> raise (ArgumentException(ui["OptionsObject"]))
            validatedPatch (EditorOptions()) patch |> apply
        with :? JsonException as error ->
            let path = if isNull error.Path then "$" else error.Path
            raise (ArgumentException(ui.Format("InvalidOptions", path), error))

    /// Apply a YAML patch atomically and return the startup instructions without executing them.
    member _.ConfigureYaml(path: string, home: string) =
        loadYaml path home apply

    /// Validate a YAML patch against the current options. Throw on errors without applying it.
    member _.ValidateYaml(path: string, home: string) =
        loadYaml path home ignore |> ignore

    member _.Reset() =
        let next = EditorOptions()
        defaults next
        validateAdapters next
        apply next

    member this.ReadLine() =
        if Console.IsInputRedirected || Console.IsOutputRedirected then Reader.ReadLine()
        else
            let service = this.GetOrCreateLanguageService()
            let cwd = if isNull host then Environment.CurrentDirectory else host.SessionState.Path.CurrentFileSystemLocation.ProviderPath
            if isNull history then history <- StartupProfile.measure "history" (fun () -> HistoryStore(options.HistoryPath, options, this.PreviousHistory))
            let promptSpecs =
                if firstPrompt then StartupProfile.measure "snapshot" (fun () -> specs.Snapshot(options))
                else specs.Snapshot(options)
            firstPrompt <- false
            Reader.ReadInteractiveLine(history, (options.InputMode = InputMode.VT), options = options,
                                       installed = installed, host = host, specs = promptSpecs, adapters = adapters, language = service, cwd = cwd)

    member _.Dispose() =
        closeLanguage ()
        if not (isNull adapters) then adapters.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
