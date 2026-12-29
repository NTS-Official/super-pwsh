namespace SuperPwsh

open System
open System.Collections
open System.Collections.Generic
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Linq
open System.Management.Automation
open System.Management.Automation.Language
open System.Management.Automation.Runspaces
open System.Reflection
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal CallerHook =
    // Bind only the receiver. A module-bound script block would change the caller's command scope.
    let bind (template: string) (owner: obj) =
        let tree, _, _ = Parser.ParseInput(template)
        let pipeline = tree.EndBlock.Statements[0] :?> PipelineAst
        let expression = pipeline.PipelineElements[0] :?> CommandExpressionAst
        let call = expression.Expression :?> InvokeMemberExpressionAst
        let args =
            if isNull call.Arguments then null
            else call.Arguments |> Seq.map (fun arg -> arg.Copy() :?> ExpressionAst)
        let bound = InvokeMemberExpressionAst(call.Extent, ConstantExpressionAst(call.Expression.Extent, owner),
                                             call.Member.Copy() :?> CommandElementAst, args, false)
        let statement = PipelineAst(call.Extent, CommandExpressionAst(call.Extent, bound, null))
        let body = StatementBlockAst(call.Extent, [| statement :> StatementAst |], null)
        ScriptBlockAst(tree.Extent, tree.ParamBlock.Copy() :?> ParamBlockAst, body, false).GetScriptBlock()

[<NoComparison>]
type NativeAdapterInfo =
    { Name: string
      Kind: string
      Generator: string
      State: string
      Executable: string
      Source: string
      CandidateCount: int
      Enabled: bool }

    /// Preserve the order of the original positional record returned by List.
    member adapter.Deconstruct([<Out>] name: byref<string>, [<Out>] kind: byref<string>,
                               [<Out>] generator: byref<string>, [<Out>] state: byref<string>,
                               [<Out>] executable: byref<string>, [<Out>] source: byref<string>,
                               [<Out>] candidateCount: byref<int>, [<Out>] enabled: byref<bool>) =
        name <- adapter.Name
        kind <- adapter.Kind
        generator <- adapter.Generator
        state <- adapter.State
        executable <- adapter.Executable
        source <- adapter.Source
        candidateCount <- adapter.CandidateCount
        enabled <- adapter.Enabled

type private AdapterEntry = { Name: string; Kind: string; Arguments: string[]; Source: string }
type private AdapterAttempt = { Path: string; State: string; Epoch: int64; Count: int }
type private AdapterQuery =
    { Entry: AdapterEntry; Executable: string; Directory: string
      Line: string; Position: int; Word: string; Words: string[]; ExtraHelp: bool }

module private NativeInput =
    let literalPrefix (raw: string) =
        if raw.IndexOfAny([|'\''; '"'; '`'|]) < 0 then Some raw
        else
            // Parse an unfinished argument in command mode without expanding it.
            let tree, _, _ = Parser.ParseInput("x " + raw)
            match tree.EndBlock.Statements |> Seq.toList with
            | [(:? PipelineAst as pipeline)] when pipeline.PipelineElements.Count = 1 ->
                match pipeline.PipelineElements[0] with
                | :? CommandAst as command when command.CommandElements.Count = 2 ->
                    match command.CommandElements[1] with
                    | :? StringConstantExpressionAst as literal when literal.Extent.Text = raw -> Some literal.Value
                    | _ -> None
                | _ -> None
            | _ -> None

    let arguments (ast: CommandAst) cursor =
        let head = ast.CommandElements[0].Extent
        let start = head.StartOffset
        let pos = cursor - start
        if ast.Redirections.Count <> 0 || (ast.InvocationOperator <> TokenKind.Unknown && ast.InvocationOperator <> TokenKind.Ampersand) ||
           cursor <= head.EndOffset || cursor < start || pos > 4096 then None
        else
            let input = ast.Extent.Text.Substring(start - ast.Extent.StartOffset)
            let line =
                if input.Length > 4096 || input.IndexOfAny([|'\r'; '\n'|]) >= 0 then null
                elif pos <= input.Length then input
                else
                    let source = ast.Extent.EndScriptPosition.GetFullScript()
                    let finish = ast.Extent.EndOffset
                    if isNull source || cursor > source.Length || source.AsSpan(finish, cursor - finish).ContainsAnyExcept(' ', '\t') then null
                    else input + source.Substring(finish, cursor - finish)
            if isNull line then None
            else
                let words = ResizeArray<string>()
                let mutable atEnd, valid, previous = false, true, 0
                // Validate tokens after the caret too. Gaps can conceal block comments.
                for element in ast.CommandElements do
                    let extent, text = element.Extent, element.Extent.Text
                    let literal =
                        match element with
                        | :? StringConstantExpressionAst as value -> not (Seq.exists Char.IsControl value.Value)
                        | :? ConstantExpressionAst -> true
                        | :? CommandParameterAst as parameter -> isNull parameter.Argument
                        | _ -> false
                    if not literal || text = "--%" || Seq.exists Char.IsControl text ||
                       line.AsSpan(previous, extent.StartOffset - start - previous).ContainsAnyExcept(' ', '\t') then valid <- false
                    previous <- extent.EndOffset - start
                    if valid && not atEnd && element <> ast.CommandElements[0] && extent.StartOffset <= cursor then
                        atEnd <- cursor <= extent.EndOffset
                        if cursor < extent.EndOffset then
                            match literalPrefix (text.Substring(0, cursor - extent.StartOffset)) with
                            | Some value -> words.Add(value)
                            | None -> valid <- false
                        else
                            match element with
                            | :? StringConstantExpressionAst as value -> words.Add(value.Value)
                            | _ -> words.Add(text)
                if not atEnd then words.Add("")
                if valid then Some(line, pos, words.ToArray()) else None

    let allowedPath (entry: AdapterEntry) (tool: string) (path: string) =
        if String.IsNullOrEmpty(path) || not (Path.IsPathFullyQualified(path)) ||
           not (Path.GetFileNameWithoutExtension(path).Equals(tool, StringComparison.OrdinalIgnoreCase)) then false
        else
            match Path.GetExtension(path).ToLowerInvariant() with
            | ".exe" -> true
            | "" -> tool.Equals("gradlew", StringComparison.OrdinalIgnoreCase)
            | extension when entry.Kind = "Local" ->
                match entry.Name with
                | "npm" | "pnpm" | "bun" -> extension = ".cmd" || extension = ".ps1"
                | "gradle" | "sdkmanager" | "avdmanager" -> extension = ".cmd" || extension = ".bat"
                | _ -> false
            | _ -> false

    let unwrap (value: obj) = match value with :? PSObject as ps -> ps.BaseObject | _ -> value

    let results value =
        let items = ResizeArray<CompletionResult>()
        match unwrap value with
        | :? IEnumerable as rows ->
            for row in rows do
                match unwrap row with
                | :? IList as fields when fields.Count = 4 ->
                    let insert, label, tip = string fields[0], string fields[1], string fields[3]
                    let mutable kind = CompletionResultType.Text
                    if not (String.IsNullOrEmpty(insert) || Seq.exists Char.IsControl insert || String.IsNullOrEmpty(label)) &&
                       Enum.TryParse<CompletionResultType>(string fields[2], &kind) then
                        items.Add(CompletionResult(insert, label, kind, if String.IsNullOrWhiteSpace(tip) then label else tip))
                | _ -> ()
        | _ -> ()
        items.ToArray()

// A session owns a single on-demand worker process. Only completion data comes back to the interactive runspace.
[<Sealed; AllowNullLiteral>]
type NativeAdapterSession internal (directory: string, host: EngineIntrinsics, [<Optional>] fallback: ScriptBlock) as this =
    let comparer = StringComparer.OrdinalIgnoreCase
    let fallback =
        if not (isNull fallback) then fallback
        else CallerHook.bind "param($word,$ast,$cursor) $owner.Complete($word,$ast,$cursor,$ExecutionContext)" this
    let entries = lazy (
        use doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "NativeAdapters.json")))
        let catalog = Dictionary<string, AdapterEntry>(comparer)
        for item in doc.RootElement.EnumerateArray() do
            let name = item.GetProperty("name").GetString()
            let kind = item.GetProperty("kind").GetString()
            let source = item.GetProperty("source").GetString()
            let args = item.Field("arguments").Elements() |> Seq.map (fun arg -> arg.GetString()) |> Seq.toArray
            if String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(kind) || String.IsNullOrWhiteSpace(source) ||
               Array.exists isNull args then raise (InvalidDataException("Invalid native adapter entry."))
            catalog.Add(name, { Name = name; Kind = kind; Arguments = args; Source = source })
        catalog)
    let attempts = Dictionary<string, AdapterAttempt>(comparer)
    let gate = obj()
    let mutable child: IDisposable = null
    let mutable proc: Process = null
    let mutable lifetime: IDisposable = null
    let mutable invoking: CancellationTokenSource = null
    let mutable worker: Runspace = null
    let mutable installed, initialized, superseded = false, false, false
    let mutable allowed = HashSet<string>([|"*"|], comparer)
    let mutable custom = Dictionary<string, AdapterEntry>(comparer)
    let mutable deadline = TimeSpan.Zero
    let mutable epoch, revision = 0L, 0L
    let mutable environment: byte[] = null
    let mutable shutdown: Func<bool> = null
    let mutable suppressFiles = false

    let seen path state count = { Path = path; State = state; Epoch = Interlocked.Read(&epoch); Count = count }
    let resolve name =
        let local = match custom.TryGetValue(name) with true, value -> Some value | _ -> None
        match local with
        | Some entry when entry.Kind = "File" -> local
        | _ when not (allowed.Contains("*") || allowed.Contains(name)) -> local
        | _ -> match entries.Value.TryGetValue(name) with true, entry -> Some entry | _ -> local

    // PowerShell exposes registration but no public query for the existing fallback.
    // Leave the slot untouched if this build's ownership cannot be determined.
    let existingFallback () =
        let flags = BindingFlags.Instance ||| BindingFlags.NonPublic
        let context = typeof<EngineIntrinsics>.GetField("_context", flags)
        let owner = if isNull context then null else context.GetValue(host)
        let table = if isNull owner then null else owner.GetType().GetProperty("NativeArgumentCompleters", flags)
        let command = typeof<EngineIntrinsics>.Assembly.GetType("System.Management.Automation.RegisterArgumentCompleterCommand")
        let key = if isNull command then null else command.GetField("FallbackCompleterKey", BindingFlags.Static ||| BindingFlags.NonPublic)
        match (if isNull key then null else key.GetValue(null)) with
        | :? string as name when not (isNull table) && table.PropertyType = typeof<Dictionary<string, ScriptBlock>> ->
            match table.GetValue(owner) with
            | :? Dictionary<string, ScriptBlock> as blocks -> blocks.GetValueOrDefault(name)
            | _ -> null
        | _ -> raise (NotSupportedException("Cannot check ownership of this PowerShell version's native fallback; no adapter was installed."))

    let abort expected =
        let retired =
            lock gate (fun () ->
                if Option.exists ((<>) epoch) expected then None
                else
                    let resources = worker, child, proc
                    epoch <- epoch + 1L
                    if not (isNull invoking) then invoking.Cancel()
                    invoking <- null
                    worker <- null
                    child <- null
                    proc <- null
                    initialized <- false
                    if not (isNull lifetime) then lifetime.Dispose()
                    lifetime <- null
                    Some resources)
        match retired with
        | None -> ()
        | Some(runspace, instance, owned) ->
            if not (isNull owned) then
                try owned.Kill(entireProcessTree = true)
                with error when (error :? InvalidOperationException || error :? Win32Exception) ->
                    Trace.TraceInformation("Adapter process already stopped or unavailable: {0}", error.GetType().Name)
            if not (isNull runspace && isNull instance) then
                // Runspace disposal may wait for the canceled pipeline. Never block input on it.
                Task.Run(fun () ->
                    try
                        if not (isNull runspace) then runspace.Dispose()
                    finally
                        if not (isNull instance) then instance.Dispose()) |> ignore

    let clearCache () =
        abort None
        attempts.Clear()
        environment <- null

    let refreshEnvironment () =
        let variables = Environment.GetEnvironmentVariables()
        use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        for key in variables.Keys.Cast<string>().Order(comparer) do
            hash.AppendData(Encoding.Unicode.GetBytes(key + "\000" + string variables[key] + "\000"))
        let digest = hash.GetHashAndReset()
        if not (isNull environment) && not (environment.AsSpan().SequenceEqual(digest.AsSpan())) then clearCache ()
        environment <- digest

    let invoke (query: AdapterQuery) =
        use cancel = new CancellationTokenSource()
        let token = cancel.Token
        let version, runspace, opening, initialize =
            lock gate (fun () ->
                if superseded || (not (isNull shutdown) && shutdown.Invoke()) then raise (OperationCanceledException())
                let opening = isNull worker
                if opening then
                    // This PS7 factory is absent from the cross-version PowerShellStandard reference.
                    let parts = ScriptBlock.Create("""
                        $p = [Management.Automation.Runspaces.PowerShellProcessInstance]::new()
                        try {
                            if ([IO.Path]::GetFileName($p.Process.StartInfo.FileName) -ine 'pwsh.exe') { throw 'Expected pwsh.exe' }
                            $p; $p.Process; [runspacefactory]::CreateOutOfProcessRunspace($null,$p)
                        } catch { $p.Dispose(); throw }""").Invoke()
                    child <- parts[0].BaseObject :?> IDisposable
                    proc <- parts[1].BaseObject :?> Process
                    worker <- parts[2].BaseObject :?> Runspace
                invoking <- cancel
                epoch, worker, opening, not initialized)
        let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let whenCurrent action =
            lock gate (fun () ->
                if epoch <> version then raise (OperationCanceledException())
                action ())
        let run () =
            whenCurrent ignore
            if opening then
                runspace.Open()
                whenCurrent (fun () -> lifetime <- ChildLifetime.Bind(proc))
            use ps = PowerShell.Create()
            ps.Runspace <- runspace
            whenCurrent ignore
            if initialize then
                let code =
                    [ "NativeAdapterWorker.ps1"; "NativeHelp.ps1"; "NativeValues.ps1" ]
                    |> List.map (fun file -> File.ReadAllText(Path.Combine(directory, file)))
                    |> String.concat "\n"
                ps.AddScript(code, false).Invoke() |> ignore
                if ps.HadErrors then invalidOp "Adapter worker initialization failed."
                ps.Commands.Clear()
                whenCurrent (fun () -> initialized <- true)
            ready.TrySetResult() |> ignore
            let entry = query.Entry
            let result =
                ps.AddCommand("Invoke-AdapterWorker").AddArgument(entry.Name).AddArgument(query.Executable)
                  .AddArgument(entry.Kind).AddArgument(entry.Arguments).AddArgument(query.Directory)
                  .AddArgument(query.Line).AddArgument(query.Position).AddArgument(query.Word).AddArgument(query.Words)
                  .AddArgument(if entry.Kind = "File" then entry.Source else null)
                  .AddArgument(query.ExtraHelp).Invoke()
            if result.Count = 1 then result[0] else null
        let running = Task.Run<PSObject>(Func<PSObject>(run))
        try
            try
                if initialize then
                    Task.WhenAny(ready.Task, running :> Task).WaitAsync(TimeSpan.FromSeconds(5.), token).GetAwaiter().GetResult() |> ignore
                running.WaitAsync(deadline, token).GetAwaiter().GetResult()
            with _ ->
                abort (Some version)
                reraise ()
        finally
            lock gate (fun () -> if epoch = version then invoking <- null)

    let complete (query: AdapterQuery) =
        let name, path = query.Entry.Name, query.Executable
        try
            let reply = invoke query
            let property (key: string) =
                if isNull reply then null
                else
                    let field = reply.Properties[key]
                    if isNull field then null else field.Value
            match property "Error" with
            | :? string as error when error = "" ->
                let items = NativeInput.results (property "Items")
                suppressFiles <- items.Length = 0 && Object.Equals(property "NoFiles", true)
                attempts[name] <- seen path "Loaded" items.Length
                items
            | error ->
                attempts[name] <- seen path (if Object.Equals(error, "query") then "QueryFailed" else "Failed") 0
                [||]
        with
        | :? OperationCanceledException -> [||] // A superseded request does not disable its provider.
        | ex when not (ex :? OutOfMemoryException) ->
            attempts[name] <- seen path (if ex :? TimeoutException then "TimedOut" else "Failed") 0
            Trace.TraceWarning("Native adapter {0}: {1}", name, ex.GetType().Name)
            [||]

    member internal _.ValidateNames(options: EditorOptions) =
        if options.NativeAdapters |> Array.exists (fun name ->
            String.IsNullOrWhiteSpace(name) || (name <> "*" && not (entries.Value.ContainsKey(name)))) then
            raise (InvalidOption(nameof options.NativeAdapters, options.Ui["UnknownAdapter"]))

    member internal _.Configure(options: EditorOptions) =
        let next = Dictionary<string, AdapterEntry>(comparer)
        for name in options.NativeHelpCommands do
            next.Add(name, { Name = name; Kind = "Help"; Arguments = [||]; Source = "--help, -h, /?" })
        for KeyValue(name, path) in options.NativeCompletionScripts do
            next.Add(name, { Name = name; Kind = "File"; Arguments = [||]; Source = path })
        deadline <- TimeSpan.FromMilliseconds(float options.NativeCompletionTimeoutMs)
        if not (allowed.SetEquals(options.NativeAdapters) && custom.Count = next.Count &&
                next |> Seq.forall (fun pair -> custom.ContainsKey(pair.Key) && custom[pair.Key] = pair.Value)) then
            clearCache ()
            custom <- next
            allowed <- HashSet<string>(options.NativeAdapters, comparer)

    member internal _.SetEnabled(enabled: bool) =
        if enabled <> installed then
            let existing = existingFallback ()
            if enabled && not (isNull existing) then
                invalidOp "Another PowerShell native fallback is registered; it was left unchanged."
            if enabled || Object.ReferenceEquals(existing, fallback) then
                let register = ScriptBlock.Create(@"param($b) Microsoft.PowerShell.Core\Register-ArgumentCompleter -NativeFallback -ScriptBlock $b -ErrorAction Stop")
                register.Invoke([| if enabled then box fallback else null |]) |> ignore
            installed <- enabled
            if not enabled then clearCache ()

    member internal _.SuppressFileFallback = suppressFiles

    member internal _.BeginCompletion(isShutdown: Func<bool>, version: int64) =
        lock gate (fun () ->
            shutdown <- isShutdown
            revision <- version
            superseded <- false)
        suppressFiles <- false

    member internal _.CancelSuperseded(version: int64) =
        lock gate (fun () ->
            if not (isNull shutdown) && revision <> version then
                superseded <- true
                if not (isNull invoking) then invoking.Cancel())

    member internal _.EndCompletion() =
        lock gate (fun () ->
            shutdown <- null
            superseded <- false)

    member internal _.CancelActive() =
        let current = lock gate (fun () -> if isNull invoking then None else Some epoch)
        if current.IsSome then abort current

    member _.List() =
        entries.Value.Values.Concat(custom.Values).DistinctBy((fun entry -> entry.Name), comparer)
        |> Seq.map (fun original ->
            let enabled = resolve original.Name
            let entry = defaultArg enabled original
            let path, state, count =
                match attempts.TryGetValue(entry.Name) with
                | false, _ -> null, "NotLoaded", 0
                | true, attempt ->
                    let stale = attempt.Epoch <> Interlocked.Read(&epoch) && (attempt.State = "Loaded" || attempt.State = "QueryFailed")
                    attempt.Path, (if stale then "NotLoaded" else attempt.State), attempt.Count
            let help = entry.Kind <> "Help" && entry.Kind <> "File" && custom.ContainsKey(entry.Name)
            { Name = entry.Name; Kind = if help then entry.Kind + "+Help" else entry.Kind
              Generator = String.concat " " entry.Arguments; State = state; Executable = path; Source = entry.Source
              CandidateCount = if state = "Loaded" then count else 0
              Enabled = enabled.IsSome && installed })
        |> Seq.toArray

    static member internal TryLiteralInput(ast: CommandAst, cursor: int, [<Out>] line: byref<string>,
                                           [<Out>] pos: byref<int>, [<Out>] words: byref<string[]>) =
        let result = NativeInput.arguments ast cursor
        let input, offset, values = defaultArg result ("", 0, [||])
        line <- input
        pos <- offset
        words <- values
        result.IsSome

    member _.Complete(word: string, ast: CommandAst, cursor: int, host: EngineIntrinsics) =
        let token = if isNull ast then null else ast.GetCommandName()
        if String.IsNullOrEmpty(token) then [||]
        else
            let basename = Path.GetFileName(token)
            let tool =
                match Path.GetExtension(basename).ToLowerInvariant() with
                | ".exe" | ".cmd" | ".ps1" | ".bat" -> basename.Substring(0, basename.Length - 4)
                | _ -> basename
            let wrapper = comparer.Equals(tool, "gradlew")
            let name = if wrapper then "gradle" else tool
            let eligible =
                (wrapper || (basename = token && not (token.Contains(':')))) &&
                host.SessionState.LanguageMode = PSLanguageMode.FullLanguage &&
                (ast.InvocationOperator = TokenKind.Unknown || (wrapper && ast.InvocationOperator = TokenKind.Ampersand))
            let cwd = host.SessionState.Path.CurrentLocation
            match (if eligible then resolve name else None) with
            | Some entry when (not wrapper || entry.Kind = "Local") && cwd.Provider.Name = "FileSystem" ->
                match NativeInput.arguments ast cursor with
                | None -> [||]
                | Some(line, pos, words) ->
                    refreshEnvironment ()
                    let previous = match attempts.TryGetValue(name) with true, attempt -> Some attempt | _ -> None
                    if not wrapper && previous |> Option.exists (fun attempt -> attempt.State = "Missing") then [||]
                    else
                        let path =
                            match host.InvokeCommand.GetCommand(token, CommandTypes.All) with
                            | null ->
                                if not wrapper then attempts[name] <- seen null "Missing" 0
                                null
                            | :? ApplicationInfo as app -> app.Path
                            | :? ExternalScriptInfo as script when entry.Kind = "Local" -> script.Path
                            | _ -> null
                        let failed =
                            previous |> Option.exists (fun attempt ->
                                comparer.Equals(attempt.Path, path) && (attempt.State = "Failed" || attempt.State = "TimedOut"))
                        if failed || not (NativeInput.allowedPath entry tool path) then [||]
                        else
                            let help = not wrapper && custom.ContainsKey(entry.Name) && custom[entry.Name].Kind = "Help"
                            complete { Entry = entry; Executable = path; Directory = cwd.ProviderPath; Line = line; Position = pos
                                       Word = if isNull word then "" else word
                                       Words = words; ExtraHelp = help }
            | _ -> [||]

    member _.ClearCache() = clearCache ()
    member this.Dispose() = if installed then this.SetEnabled(false) else clearCache ()
    interface IDisposable with
        member this.Dispose() = this.Dispose()
