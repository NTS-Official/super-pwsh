namespace SuperPwsh

open System
open System.Diagnostics
open System.Management.Automation
open System.Runtime.InteropServices
open System.Threading

[<Sealed>]
type internal CompletionEngine([<Optional; DefaultParameterValue(true)>] appendDirectorySeparator: bool,
                               [<Optional>] adapters: NativeAdapterSession, [<Optional>] installed: InstalledCommands) =
    let gate = obj()
    let requestSignal = new AutoResetEvent(false)
    let shutdownEvent = new ManualResetEventSlim(false)
    let mutable pending, inspection = ValueNone, ValueNone
    let mutable active: PowerShell = null
    let mutable shutdown = false
    let isShutdown () = Volatile.Read(&shutdown)

    let stop (ps: PowerShell) =
        try ps.Stop()
        with ex when not (ex :? OutOfMemoryException) ->
            // A normal pipeline completion may race a stop requested by the input thread.
            Trace.TraceInformation("Completion stop: {0}", ex.GetType().Name)

    let empty (request: CompletionRequest) =
        CompletionSnapshot(request.Revision, request.Text, request.Cursor, request.Cursor, 0, [||])

    let provider kind = kind = CompletionResultType.ProviderItem || kind = CompletionResultType.ProviderContainer

    let complete (ps: PowerShell) (request: CompletionRequest) =
        if not (isNull adapters) then adapters.BeginCompletion(isShutdown, request.Revision)
        let result = CommandCompletion.CompleteInput(request.Text, request.Cursor, null, ps)
        let hidePaths = request.PathHint = Suppress || (not (isNull adapters) && adapters.SuppressFileFallback)
        let items = ResizeArray<CompletionItem>(result.CompletionMatches.Count)
        for candidate in result.CompletionMatches do
            if not (hidePaths && provider candidate.ResultType) then items.Add(CompletionItem.FromNative(candidate))
        let snap = CompletionSnapshot(request.Revision, request.Text, request.Cursor, result.ReplacementIndex, result.ReplacementLength, items)
        let replacement = { Start = result.ReplacementIndex; Length = result.ReplacementLength }
        match request.PathHint with
        | Lookup(prefix, range) when not (isShutdown ()) && range.Valid(request.Text) &&
                                    not (replacement = range && items.Exists(fun item -> provider item.ResultType)) ->
            try
                // Use the current provider and location. The path prefix is an argument, never script text.
                ps.Commands.Clear()
                ps.AddScript("param($prefix) [System.Management.Automation.CompletionCompleters]::CompleteFilename($prefix)", true)
                  .AddArgument(prefix) |> ignore
                let files = ps.Invoke<CompletionResult>() |> Seq.map (fun item -> CompletionItem.FromNative(item, Nullable range)) |> Seq.toArray
                snap.Validated().Append(snap.WithItems(files), appendDirectorySeparator)
            with ex when not (ex :? OutOfMemoryException) ->
                Trace.TraceWarning("Filename completion: {0}", ex.GetType().Name)
                snap
        | _ -> snap

    let executeNative (request: CompletionRequest) (variables: PSVariableIntrinsics) =
        let exitCode = "global:LASTEXITCODE"
        let original = variables.Get(exitCode)
        let saved = if isNull original then null else original.Value
        use ps = PowerShell.Create(RunspaceMode.CurrentRunspace)
        ps.InvocationStateChanged.Add(fun args ->
            // Never stop a pipeline synchronously from its invocation-state callback.
            if isShutdown () && args.InvocationStateInfo.State = PSInvocationState.Running then
                ThreadPool.QueueUserWorkItem(fun _ -> stop ps) |> ignore)
        let started =
            lock gate (fun () ->
                if shutdown then false
                else
                    active <- ps
                    true)
        if not started then null
        else
            try
                try complete ps request
                with ex when not (ex :? OutOfMemoryException) ->
                    Trace.TraceWarning("Native completion: {0}", ex.GetType().Name)
                    empty request
            finally
                if not (isNull adapters) then adapters.EndCompletion()
                let current = variables.Get(exitCode)
                if isNull original && not (isNull current) then variables.Remove(exitCode)
                elif not (isNull original) && (isNull current || not (Object.Equals(saved, current.Value))) then
                    variables.Set(exitCode, saved)
                lock gate (fun () -> if Object.ReferenceEquals(active, ps) then active <- null)

    member _.IsShutdown = isShutdown ()

    member _.Inspect(document: CompletionRequest) =
        lock gate (fun () -> inspection <- ValueSome document)
        requestSignal.Set() |> ignore

    member _.Request(request: CompletionRequest) =
        if not (isShutdown ()) then
            lock gate (fun () -> pending <- ValueSome request)
            if not (isNull adapters) then adapters.CancelSuperseded(request.Revision)
            requestSignal.Set() |> ignore

    member this.Request(text, cursor, revision, [<Optional; DefaultParameterValue(false)>] allowEmpty: bool) =
        this.Request(CompletionRequest(text, cursor, revision, allowEmpty))

    member _.SignalShutdown() =
        let pipeline =
            lock gate (fun () ->
                if shutdown then null
                else
                    Volatile.Write(&shutdown, true)
                    shutdownEvent.Set()
                    requestSignal.Set() |> ignore
                    active)
        if not (isNull pipeline) then
            if not (isNull adapters) then adapters.CancelActive()
            stop pipeline

    // CommandCompletion runs on the PowerShell host thread in the caller's runspace.
    member _.RunHostLoop(onResult: Action<CompletionSnapshot>, [<Optional>] onInspection: Action<Insights>) =
        if not (isNull installed) then installed.Warm()
        let variables = lazy (
            let host = ScriptBlock.Create("$ExecutionContext").Invoke().[0].BaseObject :?> EngineIntrinsics
            host.SessionState.PSVariable)
        while not (isShutdown ()) do
            requestSignal.WaitOne() |> ignore
            // Coalesce rapid keystrokes without delaying shutdown.
            if not (shutdownEvent.Wait(18)) then
                let request, document =
                    lock gate (fun () ->
                        let work = pending, inspection
                        pending <- ValueNone
                        inspection <- ValueNone
                        work)
                if document.IsSome && not (isNull onInspection) then onInspection.Invoke(LocalCommands.Read(document.Value))
                if request.IsSome then
                    let request = request.Value
                    let snapshot =
                        if not request.AllowEmpty && String.IsNullOrWhiteSpace(request.Text) then empty request
                        else executeNative request variables.Value
                    if not (isShutdown () || isNull snapshot) then onResult.Invoke(snapshot)

    interface IDisposable with
        member this.Dispose() =
            this.SignalShutdown()
            requestSignal.Dispose()
            shutdownEvent.Dispose()
