namespace SuperPwsh

open System
open System.Collections.Generic
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks

type private EditIntent =
    | Inspect
    | FixSelection of first: int * last: int
    | RenameSymbol of newName: string option
    | FormatInput of EditRange
    | ExpandAliases of EditRange
    | InsertCommentHelp
    | Navigate of NavigationKind * query: string

[<NoEquality; NoComparison>]
type private LanguageWork =
    { Request: CompletionRequest
      Cwd: string
      Publish: Action<Insights>
      Edit: EditIntent
      Frame: LanguageDebugFrame option
      DocumentGeneration: int64
      Tokens: bool
      Highlights: bool
      Diagnostics: bool
      Tooltips: bool
      FormatOptions: {| tabSize: int; insertSpaces: bool |}
      BlockCommentHelp: bool
      RenameParameterAlias: bool
      AutoSignatureHelp: bool
      InlayHints: bool
      InlineValues: bool
      Ui: UiText }

    member work.Analyze = work.Diagnostics || (match work.Edit with FixSelection _ -> true | _ -> false)
    member work.WorkspaceSearch = match work.Edit with Navigate(NavigationKind.WorkspaceSymbols, _) -> true | _ -> false

type private ActionStage =
    | Idle | AwaitingDiagnostics | Fixes | Formatting | PreparingRename | RenameReady | Rename | Complete
    | FragmentFormatting of LanguageDocument * EditRange
    | CommentTemplate of LanguageDocument * CommentTarget

[<RequireQualifiedAccess>]
type private WorkspaceFileChange = Created = 1 | Changed = 2 | Deleted = 3

// Windows delivers recursive changes from two directory handles. The language
// worker takes a bounded batch when it next needs the workspace index.
type private WorkspaceFileChanges(directory: string) =
    let gate = obj()
    let files = new FileSystemWatcher(directory, IncludeSubdirectories = true,
                                        NotifyFilter = (NotifyFilters.FileName ||| NotifyFilters.LastWrite ||| NotifyFilters.Size))
    let directories = new FileSystemWatcher(directory, IncludeSubdirectories = true, NotifyFilter = NotifyFilters.DirectoryName)
    let extensions = [| ".ps1"; ".psm1"; ".psd1" |]
    let changes = Dictionary<string, WorkspaceFileChange>(StringComparer.Ordinal)
    let mutable rescan = false

    let invalidate () =
        rescan <- true
        changes.Clear()

    let record path kind =
        if extensions |> Array.exists (fun ext -> ext.Equals(Path.GetExtension(path: string), StringComparison.OrdinalIgnoreCase)) then
            if not rescan then
                match changes.TryGetValue(path) with
                | true, WorkspaceFileChange.Deleted when kind = WorkspaceFileChange.Created ->
                    changes[path] <- WorkspaceFileChange.Changed
                | true, _ -> changes[path] <- kind
                | false, _ when changes.Count < 1024 -> changes.Add(path, kind)
                | _ -> invalidate ()

    let watcherError (args: ErrorEventArgs) =
        Trace.TraceWarning("Unable to watch PowerShell workspace {0}: {1}", directory, args.GetException().Message)
        lock gate invalidate

    do
        for extension in extensions do files.Filters.Add("*" + extension)
        files.Created.Add(fun args -> lock gate (fun () -> record args.FullPath WorkspaceFileChange.Created))
        files.Changed.Add(fun args -> lock gate (fun () -> record args.FullPath WorkspaceFileChange.Changed))
        files.Deleted.Add(fun args -> lock gate (fun () -> record args.FullPath WorkspaceFileChange.Deleted))
        files.Renamed.Add(fun args ->
            lock gate (fun () ->
                record args.OldFullPath WorkspaceFileChange.Deleted
                record args.FullPath WorkspaceFileChange.Created))
        // A folder move can change many script paths without individual file events.
        directories.Created.Add(fun _ -> lock gate invalidate)
        directories.Deleted.Add(fun _ -> lock gate invalidate)
        directories.Renamed.Add(fun _ -> lock gate invalidate)
        files.Error.Add(watcherError)
        directories.Error.Add(watcherError)
        try
            files.EnableRaisingEvents <- true
            directories.EnableRaisingEvents <- true
        with _ ->
            files.Dispose()
            directories.Dispose()
            reraise ()

    member _.TakeChanges() =
        lock gate (fun () ->
            if rescan then None
            else
                let batch = changes |> Seq.map (fun entry -> {| uri = Uri(entry.Key).AbsoluteUri; ``type`` = int entry.Value |}) |> Seq.toArray
                changes.Clear()
                Some batch)

    interface IDisposable with
        member _.Dispose() =
            files.Dispose()
            directories.Dispose()

// Only the channel reader mutates a session. A replacement document retires all
// request ids so that a late server reply cannot update the next input.
[<Sealed; AllowNullLiteral>]
type private LanguageSession(script, cwd, generation: int64, workspace: string option, stop: CancellationToken) =
    let connection = new LanguageConnection(script, cwd)
    let pending = Dictionary<int, string>()
    let startup = new CancellationTokenSource()
    let mutable nextId = 0
    let mutable diagnosticsWait: CancellationTokenSource = null
    let mutable workspaceChanges: WorkspaceFileChanges option = None

    member _.Connection = connection
    member _.Cwd = cwd
    member _.Workspace = workspace
    member _.Generation = generation
    member _.Startup = startup
    member _.Pending = pending
    member val Ready = false with get, set
    member val TokenData: SemanticTokens option = None with get, set
    member val CompletionSources = Dictionary<struct (EditRange * string), JsonElement>() with get, set
    member val Resolving: CompletionItem = null with get, set
    member val Lenses = ResizeArray<NavigationTarget>()
    member val Capabilities = LanguageCapabilities(JsonElement()) with get, set
    member val Unsupported = HashSet<string>(StringComparer.Ordinal)
    member val ActiveSignature = JsonElement() with get, set
    member val ManualSignature: LanguageWork option = None with get, set
    member val IncompleteCompletion = false with get, set
    member val DiagnosticsEnabled: bool option = None with get, set
    member val Document: LanguageDocument = null with get, set
    member val Active: LanguageWork option = None with get, set
    member val Snapshot: Insights option = None with get, set
    member val RawDiagnostics = JsonElement() with get, set
    member val Stage = Idle with get, set
    member val Edits = ResizeArray<CompletionItem>()

    member _.NextId() =
        nextId <- nextId + 1
        nextId

    member _.CancelDiagnosticsWait() =
        if not (isNull diagnosticsWait) then
            diagnosticsWait.Cancel()
            diagnosticsWait.Dispose()
            diagnosticsWait <- null

    member _.StartDiagnosticsWait() =
        diagnosticsWait <- CancellationTokenSource.CreateLinkedTokenSource(stop)
        diagnosticsWait.Token

    member _.StartWorkspaceWatch() =
        match workspace with
        | Some directory ->
            try workspaceChanges <- Some(new WorkspaceFileChanges(directory))
            with ex when (ex :? IOException || ex :? UnauthorizedAccessException || ex :? Win32Exception ||
                          ex :? ArgumentException || ex :? InvalidOperationException) ->
                // The next workspace search can still build a fresh index.
                Trace.TraceWarning("Unable to watch PowerShell workspace {0}: {1}", directory, ex.Message)
        | None -> ()

    member _.TakeWorkspaceChanges() =
        match workspace, workspaceChanges with
        | _, Some changes -> changes.TakeChanges()
        | Some _, None -> None
        | None, None -> Some [||]

    member _.Notify(method: string, parameters: obj) =
        connection.Send({| jsonrpc = "2.0"; method = method; ``params`` = parameters |}, stop)

    member this.Request(method: string, parameters: obj) =
        let id = this.NextId()
        pending.Add(id, method)
        connection.Send({| jsonrpc = "2.0"; id = id; method = method; ``params`` = parameters |}, stop)

    member this.OpenText(text, ui) = task {
        let doc = LanguageDocument($"untitled:SuperPwsh-{this.NextId()}.ps1", text, ui)
        do! this.Notify("textDocument/didOpen",
                {| textDocument = {| uri = doc.Uri; languageId = "powershell"; version = doc.Version; text = doc.Text |} |})
        return doc
    }

    member this.CloseText(doc: LanguageDocument) =
        this.Notify("textDocument/didClose", {| textDocument = {| uri = doc.Uri |} |})

    member this.Dispose() =
        this.CancelDiagnosticsWait()
        startup.Cancel()
        startup.Dispose()
        pending.Clear()
        workspaceChanges |> Option.iter (fun watcher -> (watcher :> IDisposable).Dispose())
        (connection :> IDisposable).Dispose()

type private LanguageSignal =
    | Changed
    | Resolve of CompletionSnapshot * CompletionItem * EditRange
    | ManualSignature of LanguageWork
    | Received of LanguageSession * JsonElement
    | Failed of LanguageSession * exn
    | DiagnosticsDeadline of LanguageSession * LanguageWork

module private LanguageProtocol =
    [<Literal>]
    let CompletionMethod = "textDocument/completion"
    [<Literal>]
    let ResolveCompletionMethod = "completionItem/resolve"
    [<Literal>]
    let HighlightMethod = "textDocument/documentHighlight"
    [<Literal>]
    let DefinitionMethod = "textDocument/definition"
    [<Literal>]
    let ReferencesMethod = "textDocument/references"
    [<Literal>]
    let SymbolsMethod = "textDocument/documentSymbol"
    [<Literal>]
    let WorkspaceSymbolsMethod = "workspace/symbol"
    [<Literal>]
    let FoldingMethod = "textDocument/foldingRange"
    [<Literal>]
    let CodeLensMethod = "textDocument/codeLens"
    [<Literal>]
    let ResolveLensMethod = "codeLens/resolve"
    [<Literal>]
    let HoverMethod = "textDocument/hover"
    [<Literal>]
    let FullTokensMethod = "textDocument/semanticTokens/full"
    [<Literal>]
    let DeltaTokensMethod = "textDocument/semanticTokens/full/delta"
    [<Literal>]
    let RangeTokensMethod = "textDocument/semanticTokens/range"
    [<Literal>]
    let CodeActionMethod = "textDocument/codeAction"
    [<Literal>]
    let FormattingMethod = "textDocument/formatting"
    [<Literal>]
    let RangeFormattingMethod = "textDocument/rangeFormatting"
    [<Literal>]
    let RenameMethod = "textDocument/rename"
    [<Literal>]
    let PrepareRenameMethod = "textDocument/prepareRename"
    [<Literal>]
    let ExpandAliasMethod = "powerShell/expandAlias"
    [<Literal>]
    let CommentHelpMethod = "powerShell/getCommentHelp"
    [<Literal>]
    let CommandMethod = "powerShell/getCommand"
    [<Literal>]
    let ModuleMethod = "powerShell/getModule"
    [<Literal>]
    let HelpMethod = "powerShell/showHelp"
    [<Literal>]
    let VersionMethod = "powerShell/getVersion"
    [<Literal>]
    let InlayHintMethod = "textDocument/inlayHint"
    [<Literal>]
    let InlineValueMethod = "textDocument/inlineValue"
    [<Literal>]
    let SignatureHelpMethod = "textDocument/signatureHelp"

    let folders (workspace: string option) =
        match workspace with
        | Some directory -> [| {| uri = Uri(directory).AbsoluteUri; name = DirectoryInfo(directory).Name |} |]
        | None -> [||]

    let initialization (session: LanguageSession) =
        let plaintext = [| "plaintext" |]
        let workspaceFolders = folders session.Workspace
        let semanticTokens =
            {| requests = {| full = {| delta = true |}; range = true |}
               formats = [| "relative" |]
               tokenModifiers = Array.empty<string>
               tokenTypes =
                   [| "namespace"; "type"; "class"; "enum"; "interface"; "struct"; "typeParameter"
                      "parameter"; "variable"; "property"; "enumMember"; "event"; "function"; "method"
                      "macro"; "keyword"; "modifier"; "comment"; "string"; "number"; "regexp"; "operator"; "decorator" |] |}
        let textDocument =
            {| completion =
                   {| contextSupport = true
                      completionItem =
                       {| snippetSupport = false; documentationFormat = plaintext
                          resolveSupport = {| properties = [| "documentation"; "detail" |] |} |} |}
               definition = {| linkSupport = true |}
               references = {| dynamicRegistration = false |}
               documentHighlight = {| dynamicRegistration = false |}
               documentSymbol = {| hierarchicalDocumentSymbolSupport = true |}
               foldingRange = {| lineFoldingOnly = false |}
               codeLens = {| dynamicRegistration = false |}
               formatting = {| dynamicRegistration = false |}
               rangeFormatting = {| dynamicRegistration = false |}
               hover = {| contentFormat = plaintext |}
               signatureHelp =
                   {| contextSupport = true
                      signatureInformation =
                          {| documentationFormat = plaintext
                             parameterInformation = {| labelOffsetSupport = true |}
                             activeParameterSupport = true |} |}
               inlayHint = {| dynamicRegistration = false |}
               inlineValue = {| dynamicRegistration = false |}
               codeAction = {| codeActionLiteralSupport = {| codeActionKind = {| valueSet = [| "quickfix"; "refactor" |] |} |} |}
               rename = {| prepareSupport = true; prepareSupportDefaultBehavior = 1 |}
               semanticTokens = semanticTokens |}
        {| processId = Environment.ProcessId
           rootUri = if workspaceFolders.Length > 0 then workspaceFolders[0].uri else null
           workspaceFolders = workspaceFolders
           initializationOptions = {| enableProfileLoading = false; initialWorkingDirectory = session.Cwd |}
           capabilities =
               {| general = {| positionEncodings = [| "utf-16" |] |}
                  workspace = {| configuration = true; workspaceFolders = true; symbol = {| dynamicRegistration = false |}
                                 didChangeWatchedFiles = {| dynamicRegistration = false |}
                                 workspaceEdit = {| documentChanges = true |} |}
                  textDocument = textDocument |} |}

    let requestTokens (session: LanguageSession) = task {
        let capabilities, document = session.Capabilities, session.Document
        let textDocument = {| uri = document.Uri |}
        match session.TokenData with
        | Some previous when capabilities.FullTokens && capabilities.DeltaTokens && previous.ResultId.Length > 0 ->
            do! session.Request(DeltaTokensMethod, {| textDocument = textDocument; previousResultId = previous.ResultId |})
        | _ when capabilities.FullTokens ->
            do! session.Request(FullTokensMethod, {| textDocument = textDocument |})
        | _ when capabilities.RangeTokens ->
            let range = document.PositionRange({ Start = 0; Length = document.Text.Length })
            do! session.Request(RangeTokensMethod, {| textDocument = textDocument; range = range |})
        | _ -> ()
    }

    let requestSignature (session: LanguageSession) (work: LanguageWork) prior = task {
        if work.Tooltips && session.Capabilities.SignatureHelp then
            let document = session.Document
            let mutable offset = Math.Clamp(work.Request.Cursor, 0, document.Text.Length)
            while offset > 0 && (document.Text[offset - 1] = ' ' || document.Text[offset - 1] = '\t') do offset <- offset - 1
            let context = SignatureHelpContext.ForRequest(work.Request, prior, session.Capabilities, session.ActiveSignature)
            do! session.Request(SignatureHelpMethod,
                    {| textDocument = {| uri = document.Uri |}; position = document.Position(offset); context = context |})
    }

    let requestInsights (session: LanguageSession) (work: LanguageWork) prior = task {
        let document, capabilities = session.Document, session.Capabilities
        let textDocument = {| uri = document.Uri |}
        let cursor = Math.Clamp(work.Request.Cursor, 0, document.Text.Length)
        let position = document.Position(cursor)
        // PSES 4.7 prioritizes completion and can cancel earlier hover/signature
        // requests for this very same input with ContentModified (-32801).
        if capabilities.Completion then
            let character = LanguageCapabilities.InsertedText(work.Request, prior)
            let context =
                if Array.contains character capabilities.CompletionTriggers then box {| triggerKind = 2; triggerCharacter = character |}
                elif session.IncompleteCompletion && character.Length > 0 then box {| triggerKind = 3 |}
                else box {| triggerKind = 1 |}
            session.IncompleteCompletion <- false
            do! session.Request(CompletionMethod, {| textDocument = textDocument; position = position; context = context |})
        if work.Tooltips && capabilities.Hover then
            do! session.Request(HoverMethod, {| textDocument = textDocument; position = position |})
        if work.AutoSignatureHelp then do! requestSignature session work prior
        elif session.ManualSignature |> Option.exists (fun active -> Object.ReferenceEquals(active, work)) then
            do! requestSignature session work work.Request
        session.ManualSignature <- None
        if work.Tokens && capabilities.TokenTypes.Length <> 0 && (session.Snapshot.Value.Tokens.Length = 0) then
            do! requestTokens session
        if work.Highlights && capabilities.Highlights then
            do! session.Request(HighlightMethod, {| textDocument = textDocument; position = position |})
        let fullRange () = document.PositionRange({ Start = 0; Length = document.Text.Length })
        if work.InlayHints && capabilities.InlayHints then
            do! session.Request(InlayHintMethod, {| textDocument = textDocument; range = fullRange () |})
        match work.Frame with
        | Some frame when work.InlineValues && capabilities.InlineValues && frame.FrameId >= 0 && document.Contains(frame.StoppedLocation) ->
            let context = {| frameId = frame.FrameId; stoppedLocation = document.PositionRange(frame.StoppedLocation) |}
            do! session.Request(InlineValueMethod, {| textDocument = textDocument; range = fullRange (); context = context |})
        | _ -> ()
    }

    let updateInsights (session: LanguageSession) (work: LanguageWork) (snapshot: Insights) method result =
        let document = session.Document
        match method with
        | SignatureHelpMethod ->
            let signature = LanguageResults.Signature(result)
            session.ActiveSignature <- if signature.Length = 0 then JsonElement() else result
            { snapshot with Signature = signature }
        | FullTokensMethod | RangeTokensMethod | DeltaTokensMethod ->
            let data = LanguageResults.TokenData(result, if method = DeltaTokensMethod then session.TokenData else None)
            session.TokenData <- data
            match data with
            | Some stream -> { snapshot with Tokens = LanguageResults.Tokens(stream, document, session.Capabilities.TokenTypes) }
            | None -> snapshot
        | HighlightMethod -> { snapshot with Highlights = LanguageNavigation.Highlights(result, document) }
        | HoverMethod -> { snapshot with Hover = LanguageResults.Hover(result) }
        | CompletionMethod ->
            let completion, sources = LanguageResults.Completion(result, document, work.Request)
            session.CompletionSources <- sources
            session.IncompleteCompletion <- result.Field("isIncomplete").ValueKind = JsonValueKind.True
            { snapshot with Completion = completion }
        | ResolveCompletionMethod ->
            let tip = LanguageResults.CompletionHelp(result)
            if tip.Length = 0 || isNull session.Resolving then snapshot
            else { snapshot with Resolved = Some(session.Resolving, tip) }
        | InlayHintMethod -> { snapshot with Decorations = Array.append (LanguageResults.InlayHints(result, document)) snapshot.Decorations }
        | InlineValueMethod -> { snapshot with Decorations = Array.append snapshot.Decorations (LanguageResults.InlineValues(result, document)) }
        | _ -> snapshot

open LanguageProtocol

[<Sealed; AllowNullLiteral>]
type internal LanguageService(serverScript: string) as this =
    let gate = obj()
    let signals = Channel.CreateUnbounded<LanguageSignal>(UnboundedChannelOptions(SingleReader = true))
    let cancellation = new CancellationTokenSource()
    let stop = cancellation.Token
    let mutable latest: LanguageWork option = None
    let mutable cwd: string = null
    let mutable generation, documentGeneration = 0L, 0L
    let mutable publishingThread = 0
    let mutable changeQueued, disposed = false, false
    let mutable status = "Stopped"
    let mutable serverVersion = ""
    let setStatus text =
        if text <> "Ready" then Volatile.Write(&serverVersion, "")
        Volatile.Write(&status, text)
    let current () = Volatile.Read(&latest)
    let sameDirectory a b = String.Equals(a, b, StringComparison.OrdinalIgnoreCase)
    let isCurrent work = current () |> Option.exists (fun active -> Object.ReferenceEquals(active, work))
    let post signal = signals.Writer.TryWrite(signal) |> ignore

    let postDeadline (delay: TimeSpan) (token: CancellationToken) signal =
        task {
            try
                do! Task.Delay(delay, token)
                if not token.IsCancellationRequested then post signal
            with :? OperationCanceledException when token.IsCancellationRequested -> ()
        } |> ignore

    let queueChange () =
        if not changeQueued then
            changeQueued <- true
            post Changed

    let enqueue (request: CompletionRequest) directory (options: EditorOptions) edit frame publish =
        lock gate (fun () ->
            if not disposed then
                let work =
                    { Request = request; Cwd = directory; Publish = publish; Edit = edit; Frame = frame
                      DocumentGeneration = documentGeneration; Tokens = options.SemanticHighlighting; Highlights = options.DocumentHighlights
                      FormatOptions = {| tabSize = options.FormatTabSize; insertSpaces = options.FormatInsertSpaces |}
                      BlockCommentHelp = options.BlockCommentHelp; RenameParameterAlias = options.RenameParameterAlias
                      Diagnostics = options.Diagnostics; Tooltips = options.ShowTooltips; AutoSignatureHelp = options.AutoSignatureHelp
                      InlayHints = options.InlayHints; InlineValues = options.InlineValues; Ui = options.Ui }
                Volatile.Write(&latest, Some work)
                cwd <- directory
                queueChange ())

    let publish (session: LanguageSession) =
        match session.Active, session.Snapshot with
        | Some work, Some snapshot when isCurrent work ->
            Volatile.Write(&publishingThread, Environment.CurrentManagedThreadId)
            try
                try work.Publish.Invoke(snapshot)
                with ex -> Trace.TraceError("PowerShell Editor Services publication failed: {0}", ex)
            finally
                Volatile.Write(&publishingThread, 0)
        | _ -> ()

    let sendFixes (session: LanguageSession) = task {
        match session.Active with
        | Some ({ Edit = FixSelection(start, finish) } as work) when isCurrent work ->
            session.CancelDiagnosticsWait()
            let document = session.Document
            let mutable first, last = min start finish, max start finish
            if first = last then
                while first > 0 && not ("\n\r".Contains(document.Text[first - 1])) do first <- first - 1
                while last < document.Text.Length && not ("\n\r".Contains(document.Text[last])) do last <- last + 1
            let diagnostics =
                session.RawDiagnostics.Elements()
                |> Seq.filter (fun item ->
                    match document.Range(item.Field("range")) with
                    | Some range -> range.Start <= last && range.Start + range.Length >= first
                    | _ -> false)
                |> Seq.truncate 128
                |> Seq.toArray
            session.Stage <- Fixes
            do! session.Request(CodeActionMethod,
                    {| textDocument = {| uri = document.Uri |}
                       range = document.PositionRange({ Start = first; Length = last - first })
                       context = {| diagnostics = diagnostics; triggerKind = 1 |} |})
        | _ -> ()
    }

    let publishActions (session: LanguageSession) (snapshot: Insights) item =
        if not (isNull item) then session.Edits.Add(item)
        session.Stage <- Complete
        let edits = session.Edits |> Seq.distinctBy _.CompletionText |> Seq.toArray
        let actions = CompletionSnapshot(snapshot.Revision, snapshot.Text, snapshot.Cursor, 0, snapshot.Text.Length, edits)
        session.Snapshot <- Some { snapshot with Actions = actions }
        publish session

    let requestFormatting (session: LanguageSession) snapshot = task {
        let doc = session.Document
        let textDocument = {| uri = doc.Uri |}
        let formatOptions = session.Active.Value.FormatOptions
        match session.Active.Value.Edit with
        | FormatInput range when range.Length > 0 ->
            if doc.Contains(range) && session.Capabilities.RangeFormatting then
                session.Stage <- Formatting
                do! session.Request(RangeFormattingMethod,
                        {| textDocument = textDocument; options = formatOptions; range = doc.PositionRange(range) |})
            else publishActions session snapshot null
        | _ when session.Capabilities.Formatting ->
            session.Stage <- Formatting
            do! session.Request(FormattingMethod, {| textDocument = textDocument; options = formatOptions |})
        | _ -> publishActions session snapshot null
    }

    let publishNavigation (session: LanguageSession) (snapshot: Insights) targets =
        session.Stage <- Complete
        session.Snapshot <- Some { snapshot with Navigation = targets }
        publish session

    let requestModule (session: LanguageSession) snapshot name =
        if session.Unsupported.Contains(ModuleMethod) then
            publishNavigation session snapshot [||]
            Task.CompletedTask
        else session.Request(ModuleMethod, {| name = name |}) :> Task

    let requestNavigation (session: LanguageSession) (snapshot: Insights) kind query = task {
        let doc, caps = session.Document, session.Capabilities
        let textDocument = {| uri = doc.Uri |}
        let position = doc.Position(Math.Clamp(snapshot.Cursor, 0, doc.Text.Length))
        let documentRequest method = session.Request(method, {| textDocument = textDocument |})
        match kind with
        | NavigationKind.Definition when caps.Definition ->
            do! session.Request(DefinitionMethod, {| textDocument = textDocument; position = position |})
        | NavigationKind.References when caps.References ->
            do! session.Request(ReferencesMethod,
                    {| textDocument = textDocument; position = position; context = {| includeDeclaration = true |} |})
        | NavigationKind.Symbols when caps.Symbols -> do! documentRequest SymbolsMethod
        | NavigationKind.WorkspaceSymbols when caps.WorkspaceSymbols ->
            do! session.Request(WorkspaceSymbolsMethod, {| query = query |})
        | NavigationKind.FoldingRanges when caps.FoldingRanges -> do! documentRequest FoldingMethod
        | NavigationKind.CodeLens when caps.CodeLens -> do! documentRequest CodeLensMethod
        | NavigationKind.CommandHelp | NavigationKind.Commands | NavigationKind.ModuleDetails ->
            match LanguageNavigation.Query(session.Active.Value.Request, query, kind) with
            | Some name when kind = NavigationKind.CommandHelp && not (session.Unsupported.Contains(HelpMethod)) ->
                do! session.Request(HelpMethod, {| text = name |})
            | Some name when kind = NavigationKind.ModuleDetails &&
                             (not (String.IsNullOrWhiteSpace(query)) || not (name.Contains('-'))) ->
                do! requestModule session snapshot name
            | Some name when kind <> NavigationKind.CommandHelp && not (session.Unsupported.Contains(CommandMethod)) ->
                let pattern = if kind = NavigationKind.Commands then name + "*" else name
                do! session.Request(CommandMethod, {| name = pattern; excludeParameters = true; excludeDefaultFunctions = true |})
            | _ -> publishNavigation session snapshot [||]
        | _ -> publishNavigation session snapshot [||]
    }

    let requestRename (session: LanguageSession) (snapshot: Insights) name = task {
        let doc = session.Document
        let textDocument = {| uri = doc.Uri |}
        let position = doc.Position(Math.Clamp(snapshot.Cursor, 0, doc.Text.Length))
        if session.Capabilities.PrepareRename && session.Stage <> RenameReady then
            session.Stage <- PreparingRename
            do! session.Request(PrepareRenameMethod, {| textDocument = textDocument; position = position |})
        else
            match name with
            | None -> session.Stage <- RenameReady
            | Some newName ->
                session.Stage <- Rename
                do! session.Request(RenameMethod, {| textDocument = textDocument; position = position; newName = newName |})
    }

    let receiveLenses (session: LanguageSession) snapshot method (result: JsonElement) = task {
        if method = CodeLensMethod && session.Capabilities.ResolveCodeLens then
            // Resolve only display titles. A lens may carry an arbitrary editor command.
            let unresolved =
                result.Elements()
                |> Seq.filter (fun lens -> lens.Field("command").IsMissing() && session.Document.Range(lens.Field("range")).IsSome)
                |> Seq.truncate 64
            for lens in unresolved do
                do! session.Request(ResolveLensMethod, lens)
        session.Lenses.AddRange(LanguageNavigation.Targets(NavigationKind.CodeLens, result, session.Document))
        if not (session.Pending.ContainsValue(ResolveLensMethod)) then
            let targets = session.Lenses |> Seq.distinct |> Seq.sortBy (fun target -> target.Range.Value.Start) |> Seq.toArray
            publishNavigation session snapshot targets
    }

    let readDataKeys (work: LanguageWork) query = seq {
        // Bound local parsing to small files in the explicit search root. Never evaluate a manifest.
        let enumeration = EnumerationOptions(AttributesToSkip = (FileAttributes.ReparsePoint ||| FileAttributes.Offline))
        try
            for file in DirectoryInfo(work.Cwd).EnumerateFiles("*.psd1", enumeration) |> Seq.truncate 32 do
                if not stop.IsCancellationRequested && isCurrent work then
                    try
                        use stream = file.OpenRead()
                        if stream.Length <= 65536L then
                            use reader = new StreamReader(stream)
                            yield! LanguageNavigation.DataKeys(file.FullName, reader.ReadToEnd(), query)
                    with
                    | :? IOException | :? UnauthorizedAccessException ->
                        Trace.TraceWarning("Cannot read PowerShell data file {0}", file.FullName)
        with
        | :? IOException | :? UnauthorizedAccessException ->
            Trace.TraceWarning("Cannot list PowerShell data files in {0}", work.Cwd)
    }

    let receiveActions (session: LanguageSession) (work: LanguageWork) snapshot method result = task {
        let document = session.Document
        match session.Stage, method, work.Edit with
        | Fixes, CodeActionMethod, _ ->
            session.Edits.AddRange(LanguageActions.CodeActions(result, document))
            do! requestFormatting session snapshot
        | Formatting, FormattingMethod, _ -> publishActions session snapshot (LanguageActions.Format(result, document))
        | Formatting, RangeFormattingMethod, FormatInput range ->
            // PSScriptAnalyzer can reject a range between two adjacent statements. Only
            // retry complete lines in isolation, preserving the original line separator.
            let text = document.Text
            let finish = range.Start + range.Length
            let completeLines =
                (range.Start = 0 || text[range.Start - 1] = '\n') &&
                (finish = text.Length || text[finish - 1] = '\n' || text[finish] = '\n')
            if session.Capabilities.Formatting && completeLines && result.ValueKind = JsonValueKind.Array && result.GetArrayLength() = 0 then
                let content = text.Substring(range.Start, range.Length).TrimEnd('\n')
                let! fragment = session.OpenText(content, document.Ui)
                session.Stage <- FragmentFormatting(fragment, { range with Length = content.Length })
                do! session.Request(FormattingMethod, {| textDocument = {| uri = fragment.Uri |}; options = work.FormatOptions |})
            else publishActions session snapshot (LanguageActions.FormatSelection(result, document, range))
        | FragmentFormatting(fragment, range), FormattingMethod, _ ->
            do! session.CloseText(fragment)
            publishActions session snapshot (LanguageActions.FormatFragment(result, fragment, document, range))
        | PreparingRename, PrepareRenameMethod, RenameSymbol name ->
            if not session.Capabilities.PrepareRename || LanguageActions.CanRename(result, document, work.Request.Cursor) then
                session.Stage <- RenameReady
                do! requestRename session snapshot name
            else publishActions session snapshot null
        | Rename, RenameMethod, RenameSymbol (Some name) -> publishActions session snapshot (LanguageActions.Rename(result, document, name))
        | _, ExpandAliasMethod, ExpandAliases range ->
            publishActions session snapshot (LanguageActions.ExpandAlias(result, document, range))
        | CommentTemplate(fragment, target), CommentHelpMethod, InsertCommentHelp ->
            do! session.CloseText(fragment)
            publishActions session snapshot (LanguageActions.CommentHelp(result, document, target))
        | _, CommandMethod, Navigate(NavigationKind.ModuleDetails, _) ->
            match LanguageNavigation.CommandModule(result) with
            | Some name -> do! requestModule session snapshot name
            | None -> publishNavigation session snapshot [||]
        | _, _, Navigate(NavigationKind.CodeLens, _) -> do! receiveLenses session snapshot method result
        | _, WorkspaceSymbolsMethod, Navigate(NavigationKind.WorkspaceSymbols, query) ->
            let symbols = LanguageNavigation.Targets(NavigationKind.WorkspaceSymbols, result, document)
            let targets =
                Seq.append symbols (readDataKeys work query)
                |> Seq.distinct
                |> Seq.truncate 512
                |> Seq.toArray
            publishNavigation session snapshot targets
        | _, _, Navigate(kind, _) -> publishNavigation session snapshot (LanguageNavigation.Targets(kind, result, document))
        | _ -> ()
    }

    let openDocument (session: LanguageSession) (work: LanguageWork) previousSnapshot prior = task {
        let request = work.Request
        if session.DiagnosticsEnabled <> Some work.Analyze then
            let settings =
                {| powershell =
                    {| analyzeOpenDocumentsOnly = session.Workspace.IsNone
                       codeFolding = {| showLastLine = false |}
                       scriptAnalysis = {| enable = work.Analyze |} |} |}
            do! session.Notify("workspace/didChangeConfiguration", {| settings = settings |})
            session.DiagnosticsEnabled <- Some work.Analyze
        if isNull session.Document then
            let! doc = session.OpenText(request.Text, work.Ui)
            session.Document <- doc
        let doc = session.Document
        session.Active <- Some work
        let snapshot =
            let empty = Insights.Empty(request)
            match previousSnapshot with
            | Some (old: Insights) ->
                { empty with Tokens = if work.Tokens then old.Tokens else [||]
                             Diagnostics = if work.Diagnostics then old.Diagnostics else [||] }
            | None -> empty
        session.Snapshot <- Some snapshot
        match work.Edit with
        | Inspect ->
            if previousSnapshot.IsSome then publish session
            do! requestInsights session work prior
        | Navigate(kind, query) -> do! requestNavigation session snapshot kind query
        | FormatInput _ -> do! requestFormatting session snapshot
        | RenameSymbol _ when not session.Capabilities.Rename -> publishActions session snapshot null
        | RenameSymbol name -> do! requestRename session snapshot name
        | ExpandAliases range ->
            if doc.Contains(range) && not (session.Unsupported.Contains(ExpandAliasMethod)) then
                do! session.Request(ExpandAliasMethod, {| text = doc.Text.Substring(range.Start, range.Length) |})
            else publishActions session snapshot null
        | InsertCommentHelp ->
            match LanguageActions.CommentTarget(doc, request.Cursor) with
            | Some target when not (session.Unsupported.Contains(CommentHelpMethod)) ->
                // PSES expects a blank trigger line immediately before the function.
                let! fragment = session.OpenText("\n" + target.FunctionText, doc.Ui)
                session.Stage <- CommentTemplate(fragment, target)
                do! session.Request(CommentHelpMethod,
                        {| documentUri = fragment.Uri; triggerPosition = fragment.Position(0); blockComment = work.BlockCommentHelp |})
            | _ -> publishActions session snapshot null
        | FixSelection _ when not session.Capabilities.CodeActions -> do! requestFormatting session snapshot
        | FixSelection _ when session.RawDiagnostics.ValueKind = JsonValueKind.Array -> do! sendFixes session
        | FixSelection _ ->
            session.Stage <- AwaitingDiagnostics
            postDeadline (TimeSpan.FromSeconds(3.)) (session.StartDiagnosticsWait()) (DiagnosticsDeadline(session, work))
    }

    let applyLatest (session: LanguageSession) = task {
        let next, previous = current (), session.Active
        match next, previous with
        | None, None when isNull session.Document -> ()
        | Some work, Some active when Object.ReferenceEquals(work, active) -> ()
        | Some work, _ when not (sameDirectory session.Cwd work.Cwd) -> ()
        | _ ->
            // Only the host version request stays valid across document changes.
            let obsolete = session.Pending |> Seq.choose (fun entry -> if entry.Value = VersionMethod then None else Some entry.Key) |> Seq.toArray
            for id in obsolete do
                session.Pending.Remove(id) |> ignore
                do! session.Notify("$/cancelRequest", {| id = id |})
            match session.Stage with
            | FragmentFormatting(fragment, _) | CommentTemplate(fragment, _) -> do! session.CloseText(fragment)
            | _ -> ()
            session.CancelDiagnosticsWait()
            session.Edits.Clear()
            session.Lenses.Clear()
            session.CompletionSources.Clear()
            session.Resolving <- null
            let input = next |> Option.filter (fun work -> work.WorkspaceSearch || not (String.IsNullOrWhiteSpace(work.Request.Text)))
            let prior =
                match previous, input with
                | Some old, Some work when old.DocumentGeneration = work.DocumentGeneration -> ValueSome old.Request
                | _ -> ValueNone
            if prior.IsNone || not (input |> Option.exists (fun work -> work.Edit = Inspect)) then
                session.IncompleteCompletion <- false
            session.ManualSignature <- session.ManualSignature |> Option.filter isCurrent
            let sameDocument =
                match input with
                | Some work when prior.IsSome && not (isNull session.Document) ->
                    session.Document.Text = work.Request.Text && session.Document.Ui = work.Ui &&
                    session.DiagnosticsEnabled = Some work.Analyze
                | _ -> false
            // F3 starts validation while the user types. Only the same cursor in
            // the same open document may consume that result on confirmation.
            match session.Stage, previous, input with
            | RenameReady, Some old, Some { Edit = RenameSymbol(Some _); Request = request }
                when sameDocument && old.Request.Cursor = request.Cursor -> ()
            | _ -> session.Stage <- Idle
            match previous, input with
            | Some { Edit = Inspect }, Some { Edit = Inspect; AutoSignatureHelp = true; Tooltips = true }
                when prior.IsSome -> ()
            | _ -> session.ActiveSignature <- JsonElement()
            if not sameDocument && not (isNull session.Document) then
                let doc = session.Document
                session.RawDiagnostics <- JsonElement()
                // PSES publishes unversioned diagnostics. Give each analyzed input a distinct
                // URI, otherwise a late notification could apply a fix to the wrong command.
                match input, session.Capabilities.SyncKind with
                | Some work, (1 | 2 as sync) when prior.IsSome && not work.Analyze &&
                                                   session.DiagnosticsEnabled = Some false && work.Ui = doc.Ui ->
                    let nextDoc = LanguageDocument(doc.Uri, work.Request.Text, work.Ui, doc.Version + 1)
                    let change =
                        if sync = 1 then box {| text = nextDoc.Text |}
                        else box {| range = doc.PositionRange({ Start = 0; Length = doc.Text.Length }); text = nextDoc.Text |}
                    do! session.Notify("textDocument/didChange",
                            {| textDocument = {| uri = doc.Uri; version = nextDoc.Version |}; contentChanges = [| change |] |})
                    session.Document <- nextDoc
                | _ ->
                    do! session.CloseText(doc)
                    session.Document <- null
                    session.TokenData <- None
            let previousSnapshot = if sameDocument then session.Snapshot else None
            session.Active <- None
            session.Snapshot <- None
            match input with
            | Some work when isCurrent work -> do! openDocument session work previousSnapshot (ValueOption.defaultValue work.Request prior)
            | _ -> ()
    }

    let replyToServer (session: LanguageSession) (id: JsonElement) method (parameters: JsonElement) =
        if method = "workspace/workspaceFolders" then
            session.Connection.Send({| jsonrpc = "2.0"; id = id; result = folders session.Workspace |}, stop)
        elif method = "workspace/configuration" then
            let renameSettings =
                match session.Active with
                | Some ({ Edit = RenameSymbol _ } as work) when (session.Stage = PreparingRename || session.Stage = Rename) && isCurrent work ->
                    box {| acceptDisclaimer = true; createParameterAlias = work.RenameParameterAlias |}
                | _ -> null
            let settings =
                parameters.Field("items").Elements()
                |> Seq.map (fun item ->
                    if item.Field("section").String() = "powershell.rename" then renameSettings
                    else null)
                |> Seq.toArray
            session.Connection.Send({| jsonrpc = "2.0"; id = id; result = settings |}, stop)
        else
            let error = {| code = -32601; message = "Method not found." |}
            session.Connection.Send({| jsonrpc = "2.0"; id = id; error = error |}, stop)

    let receiveDiagnostics (session: LanguageSession) (parameters: JsonElement) = task {
        let doc = session.Document
        if not (isNull doc) && session.DiagnosticsEnabled = Some true && LanguageResults.IsCurrentDocument(parameters, doc) then
            session.RawDiagnostics <- parameters.Field("diagnostics")
            match session.Active, session.Snapshot with
            | Some work, Some previous when isCurrent work ->
                if work.Diagnostics then
                    session.Snapshot <- Some { previous with Diagnostics = LanguageResults.Diagnostics(parameters, doc) }
                if session.Stage = AwaitingDiagnostics then do! sendFixes session
                if work.Edit = Inspect then publish session
            | _ -> ()
    }

    let requestFailed (session: LanguageSession) method (failure: JsonElement) =
        let error = failure.Field("message").String()
        match method, failure.Field("code").Number() with
        | "initialize", _ -> raise (InvalidDataException($"PowerShell Editor Services rejected initialization. {error}"))
        | CompletionMethod, -32601 -> session.Capabilities.Completion <- false
        | ResolveCompletionMethod, -32601 -> session.Capabilities.ResolveCompletion <- false
        | HoverMethod, -32601 -> session.Capabilities.Hover <- false
        | HighlightMethod, -32601 -> session.Capabilities.Highlights <- false
        | FullTokensMethod, -32601 -> session.Capabilities.FullTokens <- false
        | RangeTokensMethod, -32601 -> session.Capabilities.RangeTokens <- false
        | DeltaTokensMethod, -32601 -> session.Capabilities.DeltaTokens <- false
        | DefinitionMethod, -32601 -> session.Capabilities.Definition <- false
        | ReferencesMethod, -32601 -> session.Capabilities.References <- false
        | SymbolsMethod, -32601 -> session.Capabilities.Symbols <- false
        | WorkspaceSymbolsMethod, -32601 -> session.Capabilities.WorkspaceSymbols <- false
        | FoldingMethod, -32601 -> session.Capabilities.FoldingRanges <- false
        | CodeLensMethod, -32601 -> session.Capabilities.CodeLens <- false
        | ResolveLensMethod, -32601 -> session.Capabilities.ResolveCodeLens <- false
        | CodeActionMethod, -32601 -> session.Capabilities.CodeActions <- false
        | FormattingMethod, -32601 -> session.Capabilities.Formatting <- false
        | RangeFormattingMethod, -32601 -> session.Capabilities.RangeFormatting <- false
        | RenameMethod, -32601 -> session.Capabilities.Rename <- false
        | PrepareRenameMethod, -32601 -> session.Capabilities.PrepareRename <- false
        | _, -32601 when method.StartsWith("powerShell/", StringComparison.Ordinal) -> session.Unsupported.Add(method) |> ignore
        | InlayHintMethod, -32601 -> session.Capabilities.InlayHints <- false
        | InlineValueMethod, -32601 -> session.Capabilities.InlineValues <- false
        | SignatureHelpMethod, -32601 ->
            session.Capabilities.SignatureHelp <- false
            session.ActiveSignature <- JsonElement()
        | _ -> Trace.TraceWarning("PowerShell Editor Services {0}: {1}", method, error)

    let receive (session: LanguageSession) (message: JsonElement) = task {
        let id = message.Field("id")
        let method = message.Field("method").String()
        let parameters = message.Field("params")
        if method.Length <> 0 && (id.ValueKind = JsonValueKind.String || id.ValueKind = JsonValueKind.Number) then
            do! replyToServer session id method parameters
        elif method = "textDocument/publishDiagnostics" then
            do! receiveDiagnostics session parameters
        else
            let mutable request = ""
            if session.Pending.Remove(id.Number(), &request) then
                let failure, result = message.Field("error"), message.Field("result")
                let failed = failure.ValueKind = JsonValueKind.Object
                if failed then requestFailed session request failure
                if request = "initialize" then
                    if result.ValueKind <> JsonValueKind.Object then
                        raise (InvalidDataException("PowerShell Editor Services sent an invalid initialization response."))
                    session.Startup.Cancel()
                    session.Capabilities <- LanguageCapabilities(result.Field("capabilities"))
                    do! session.Notify("initialized", obj())
                    do! session.Request(VersionMethod, obj())
                    session.StartWorkspaceWatch()
                    session.Ready <- true
                    setStatus "Ready"
                    do! applyLatest session
                elif request = VersionMethod then
                    match Version.TryParse(result.Field("version").String()) with
                    | true, value -> Volatile.Write(&serverVersion, value.ToString())
                    | _ -> ()
                else
                    match session.Active, session.Snapshot with
                    | Some active, Some snapshot when isCurrent active && not (isNull session.Document) ->
                        if active.Edit <> Inspect then do! receiveActions session active snapshot request result
                        elif failed && (request = DeltaTokensMethod || (request = FullTokensMethod && not session.Capabilities.FullTokens)) then
                            session.TokenData <- None
                            do! requestTokens session
                        elif not failed then
                            session.Snapshot <- Some(updateInsights session active snapshot request result)
                            if request = DeltaTokensMethod && session.TokenData.IsNone then do! requestTokens session
                            else publish session
                    | _ -> ()
    }

    let resolveCompletion (session: LanguageSession) completion item range = task {
        match session.Active, session.Snapshot with
        | Some work, Some snapshot when isCurrent work && work.Tooltips && session.Capabilities.ResolveCompletion &&
                                      Object.ReferenceEquals(snapshot.Completion, completion) ->
            let previous = session.Pending |> Seq.tryFind (fun pair -> pair.Value = ResolveCompletionMethod)
            match previous with
            | Some pending ->
                session.Pending.Remove(pending.Key) |> ignore
                do! session.Notify("$/cancelRequest", {| id = pending.Key |})
            | _ -> ()
            session.Resolving <- item
            if not (isNull item) then
                match session.CompletionSources.TryGetValue(struct (range, item.CompletionText)) with
                | true, source -> do! session.Request(ResolveCompletionMethod, source)
                | _ -> ()
        | _ -> ()
    }

    let run () = task {
        let mutable session: LanguageSession = null
        let mutable failed: (string * int64) option = None
        let changeSession () = task {
            let directory, version, work =
                lock gate (fun () ->
                    changeQueued <- false
                    cwd, generation, latest)
            if not (isNull directory) then
                // PSES builds its workspace index from initialization folders. Only an
                // explicit workspace search opts the current directory into indexing.
                let search = work |> Option.exists _.WorkspaceSearch
                let enableSearch = search && (isNull session || not session.Ready || session.Capabilities.WorkspaceSymbols)
                let workspaceChanges =
                    match work with
                    | Some { Edit = Navigate((NavigationKind.WorkspaceSymbols | NavigationKind.Definition |
                                               NavigationKind.References | NavigationKind.CodeLens), _) }
                        when not (isNull session) && session.Ready && sameDirectory session.Cwd directory ->
                        session.TakeWorkspaceChanges()
                    | _ -> Some [||]
                let rescan = workspaceChanges.IsNone
                if not (isNull session) && (session.Generation <> version || not (sameDirectory session.Cwd directory) ||
                                            (enableSearch && session.Workspace.IsNone) || rescan) then
                    session.Dispose()
                    session <- null
                let skip = failed |> Option.exists (fun (path, attempt) -> attempt = version && sameDirectory path directory)
                if not skip then
                    if isNull session then
                        setStatus "Starting"
                        try
                            let workspace = if enableSearch || rescan then Some directory else None
                            session <- LanguageSession(serverScript, directory, version, workspace, stop)
                        with ex when (ex :? IOException || ex :? UnauthorizedAccessException || ex :? Win32Exception ||
                                      ex :? ArgumentException || ex :? InvalidOperationException) ->
                            failed <- Some(directory, version)
                            let state = if ex :? FileNotFoundException then "Unavailable" else "Failed"
                            setStatus $"{state} ({ex.Message})"
                        if not (isNull session) then
                            let opened = session
                            opened.Connection.ReadMessages((fun message -> post (Received(opened, message))),
                                                           (fun error -> post (Failed(opened, error))))
                            let timeout = TimeoutException("PowerShell Editor Services initialization timed out.")
                            postDeadline (TimeSpan.FromSeconds(30.)) opened.Startup.Token (Failed(opened, timeout))
                            do! opened.Request("initialize", initialization opened)
                    if not (isNull session) && session.Ready then
                        match workspaceChanges with
                        | Some batch when batch.Length > 0 ->
                            do! session.Notify("workspace/didChangeWatchedFiles", {| changes = batch |})
                        | _ -> ()
                        do! applyLatest session
        }
        try
            try
                let mutable reading = true
                while reading do
                    let! available = signals.Reader.WaitToReadAsync(stop)
                    reading <- available
                    let mutable signal = Changed
                    if available && signals.Reader.TryRead(&signal) then
                        try
                            match signal with
                            | Changed -> do! changeSession ()
                            | ManualSignature work when isCurrent work && not (isNull session) ->
                                if not session.Ready then session.ManualSignature <- Some work
                                elif session.Active |> Option.exists (fun active -> Object.ReferenceEquals(active, work)) then
                                    do! requestSignature session work work.Request
                            | Resolve(completion, item, range) when not (isNull session) && session.Ready ->
                                do! resolveCompletion session completion item range
                            | Received(owner, message) when owner = session -> do! receive owner message
                            | DiagnosticsDeadline(owner, work) when owner = session && session.Stage = AwaitingDiagnostics &&
                                                                    session.Active |> Option.exists (fun w -> Object.ReferenceEquals(w, work)) ->
                                do! sendFixes owner
                            | Failed(owner, error) when owner = session -> raise error
                            | _ -> ()
                        with ex when not stop.IsCancellationRequested && not (isNull session) ->
                            let details = session.Connection.FailureDetails
                            let reason = if details.Length = 0 then ex.Message else $"{ex.Message} {details}"
                            setStatus $"Failed ({reason})"
                            failed <- Some(session.Cwd, session.Generation)
                            session.Dispose()
                            session <- null
            with ex when stop.IsCancellationRequested &&
                         (ex :? OperationCanceledException || ex :? IOException || ex :? ObjectDisposedException) ->
                Trace.TraceInformation("PowerShell Editor Services stopped: {0}", ex.Message)
        finally
            if not (isNull session) then session.Dispose()
            setStatus "Stopped"
    }

    let worker = Task.Run(Func<Task>(fun () -> run () :> Task))
    let onExit = EventHandler(fun _ _ -> this.Dispose())
    do AppDomain.CurrentDomain.ProcessExit.AddHandler(onExit)

    member _.Status = Volatile.Read(&status)
    member _.PowerShellVersion = Volatile.Read(&serverVersion)

    member _.WarmUp(directory) =
        lock gate (fun () ->
            if not disposed && not (sameDirectory cwd directory) then
                cwd <- directory
                queueChange ())

    member _.Update(request, cwd, options, publish) = enqueue request cwd options Inspect None publish
    member _.UpdateDebugFrame(request, cwd, options, frame, publish) = enqueue request cwd options Inspect (Some frame) publish

    member _.ResolveCompletion(completion, item, range) = post (Resolve(completion, item, range))

    member _.RequestSignature() =
        match current () with
        | Some ({ Edit = Inspect; AutoSignatureHelp = false; Tooltips = true } as work) -> post (ManualSignature work)
        | _ -> ()

    member _.RequestNavigation(request, cwd, options, kind, query, publish) =
        enqueue request cwd options (Navigate(kind, if isNull query then "" else query)) None publish

    member _.RequestFormatting(request, cwd, options, selection, publish) =
        enqueue request cwd options (FormatInput selection) None publish

    member _.RequestExpandAlias(request: CompletionRequest, cwd, options, selection: EditRange, publish) =
        let range = if selection.Length = 0 then { Start = 0; Length = request.Text.Length } else selection
        enqueue request cwd options (ExpandAliases range) None publish

    member _.RequestCommentHelp(request, cwd, options, publish) =
        enqueue request cwd options InsertCommentHelp None publish

    member _.RequestActions(request: CompletionRequest, cwd, options, start: int, finish: int, publish) =
        let clamp (offset: int) = Math.Clamp(offset, 0, request.Text.Length)
        enqueue request cwd options (FixSelection(clamp start, clamp finish)) None publish

    member _.PrepareRename(request, cwd, options, publish) =
        enqueue request cwd options (RenameSymbol None) None publish

    member _.RequestRename(request, cwd, options, newName, publish) =
        enqueue request cwd options (RenameSymbol(Some newName)) None publish

    member _.Clear() =
        lock gate (fun () ->
            if not disposed then
                documentGeneration <- documentGeneration + 1L
                Volatile.Write(&latest, None)
                queueChange ())

    member _.Restart() =
        lock gate (fun () ->
            if not disposed then
                generation <- generation + 1L
                // Copy the work so replies from the stopped process immediately become stale.
                Volatile.Write(&latest, latest |> Option.map (fun work -> { work with Request = work.Request }))
                queueChange ())

    member _.Dispose() =
        let close =
            lock gate (fun () ->
                if disposed then false
                else
                    disposed <- true
                    Volatile.Write(&latest, None)
                    signals.Writer.TryComplete() |> ignore
                    true)
        if close then
            AppDomain.CurrentDomain.ProcessExit.RemoveHandler(onExit)
            cancellation.Cancel()
            try
                if Environment.CurrentManagedThreadId <> Volatile.Read(&publishingThread) then worker.GetAwaiter().GetResult()
            finally
                cancellation.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
