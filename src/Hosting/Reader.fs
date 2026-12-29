namespace SuperPwsh

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Threading

[<Sealed; AbstractClass>]
type Reader private () =
    static let sharedHistory = lazy (HistoryStore())

    static member ReadLine() = Reader.ReadLine(false)

    static member ReadLine(vtInput: bool) =
        if Console.IsInputRedirected || Console.IsOutputRedirected then
            match Console.ReadLine() with null -> "" | line -> line
        else Reader.ReadInteractiveLine(sharedHistory.Value, vtInput)

    static member internal ReadInteractiveLine(history: HistoryStore, [<Optional; DefaultParameterValue(false)>] vtInput: bool,
                                               [<Optional>] clipboard: ITextClipboard, [<Optional>] options: EditorOptions,
                                               [<Optional>] observer: ICompletionObserver, [<Optional>] specs: IReadOnlyDictionary<string, CliSpec>,
                                               [<Optional>] adapters: NativeAdapterSession, [<Optional>] language: LanguageService,
                                               [<Optional>] cwd: string, [<Optional>] installed: InstalledCommands, [<Optional>] host: Management.Automation.EngineIntrinsics) =
        let options = if isNull options then EditorOptions() else options
        use console = new ConsoleModeScope(vtInput)
        use wake = new AutoResetEvent(false)
        let renderer = TerminalRenderer(options, history)
        renderer.CaptureOrigin()
        let clipboard = if isNull clipboard then WindowsClipboard.Instance else clipboard
        let specs = if isNull specs then SpecRegistry().Snapshot(options) else specs
        let directory = if isNull cwd then Environment.CurrentDirectory else cwd
        let index =
            if options.OnlyInstalledCommands && specs.Count > 0 then if isNull installed then InstalledCommands() else installed
            else null
        let available = if isNull index then null else index.Snapshot(host, directory)
        use engine = new CompletionEngine(options.AutoAppendDirectorySeparator, adapters, installed = index)
        let editor = LineEditor(history, clipboard, options, FastCompletion(history, options, specs, available), observer)
        let vt = if vtInput then Some(VtInputDecoder(editor)) else None
        let hints = LineHints(editor, options, wake)
        let mutable latest: CompletionSnapshot = null
        let mutable inputError: ExceptionDispatchInfo = null

        let readInput () =
            let records = Array.zeroCreate<InputRecord> 64
            let mutable dirty, resizePending, idleReflow = true, false, false
            while not editor.Finished && not engine.IsShutdown do
                let snap = Interlocked.Exchange(&latest, null)
                if not (isNull snap) then dirty <- editor.Apply(snap) || dirty
                if hints.Refresh() then
                    // A single local definition may have moved the cursor on receipt.
                    hints.Update(engine, language, directory)
                    dirty <- true
                if dirty || idleReflow then
                    renderer.Hints <- Some(hints.Compose())
                    if renderer.Render(editor, not dirty) && not (isNull observer) then editor.GridWritten()
                    dirty <- false
                    resizePending <- false
                    idleReflow <- false
                let timeout = match vt with Some decoder -> decoder.WaitMilliseconds | None -> 80
                match console.WaitForInputOrWake(wake.SafeWaitHandle.DangerousGetHandle(), uint32 timeout) with
                | 0 ->
                    // With custom bindings any chord can submit. Leave later events in the OS queue.
                    let limit = if options.Bindings.HasCustom then 1 else records.Length
                    let count = console.DrainConsoleEvents(records, limit)
                    let mutable index = 0
                    while index < count && not editor.Finished do
                        let record = records[index]
                        index <- index + 1
                        if record.EventType = ConsoleModeScope.WindowBufferSizeEventType then resizePending <- true
                        elif record.EventType = ConsoleModeScope.KeyEventType then
                            let mutable remaining = 0us
                            let changed =
                                match vt with
                                | Some decoder -> decoder.Feed(record.KeyEvent, &remaining)
                                | None -> editor.HandleKey(record.KeyEvent, &remaining)
                            dirty <- changed || dirty
                            if remaining > 0us then ConsoleModeScope.CarryBoundaryRepeat(record, remaining)
                    hints.Update(engine, language, directory)
                    editor.FlushRequest(fun request -> engine.Request(request))
                | ready when ready < 0 ->
                    idleReflow <- resizePending || renderer.NeedsResizeRetry
                    match vt with
                    | Some decoder -> dirty <- decoder.FinishLoneEscape() || dirty
                    | None -> ()
                | _ -> ()
            if editor.Finished then
                renderer.FinalizeLine(editor.Buffer, not editor.Canceled)
                if editor.Canceled then Console.Write(options.Palette["Error"] + "^C\x1b[0m\r\n")

        let inputThread =
            Thread(ThreadStart(fun () ->
                try
                    try readInput ()
                    with ex -> inputError <- ExceptionDispatchInfo.Capture(ex)
                finally
                    hints.Close()
                    engine.SignalShutdown()), Name = "SuperPwsh.InputRender", IsBackground = true)

        inputThread.Start()
        try
            engine.RunHostLoop((fun snap ->
                if not (isNull observer) then observer.NativeReady(snap.Revision)
                Interlocked.Exchange(&latest, snap) |> ignore
                wake.Set() |> ignore), Action<Insights>(hints.PublishLocal))
        finally
            engine.SignalShutdown()
            wake.Set() |> ignore
            // Finish the last frame before releasing console modes and the wake handle.
            inputThread.Join()
            if not (isNull language) then language.Clear()
        if not (isNull inputError) then inputError.Throw()
        if not editor.Canceled && editor.Finished then history.Add(editor.SubmittedLine)
        if editor.Finished then editor.SubmittedLine else ""

    /// Run diagnostic completions through the same host runspace and request thread as ReadLine.
    static member RunCompletionProbes(inputs: string[]) =
        use engine = new CompletionEngine()
        use arrived = new AutoResetEvent(false)
        let results = ResizeArray<CompletionSnapshot * int64>()
        let mutable startTick = 0L
        let driver =
            Thread(ThreadStart(fun () ->
                try
                    for i in 0 .. inputs.Length - 1 do
                        if not engine.IsShutdown then
                            let text = inputs[i]
                            Volatile.Write(&startTick, Environment.TickCount64)
                            engine.Request(text, text.Length, int64 i + 1L, false)
                            arrived.WaitOne(4000) |> ignore
                finally
                    engine.SignalShutdown()), IsBackground = true)
        driver.Start()
        try
            engine.RunHostLoop(fun snap ->
                results.Add(snap, Environment.TickCount64 - Volatile.Read(&startTick))
                arrived.Set() |> ignore)
        finally
            engine.SignalShutdown()
            arrived.Set() |> ignore
            driver.Join()
        results
        |> Seq.map (fun (snap, elapsed) ->
            let preview = snap.Items |> Seq.truncate 5 |> Seq.map _.ListItemText |> String.concat ", "
            $"Rev={snap.Revision} ({elapsed}ms) '{snap.InputText}' -> {snap.Items.Count} matches [{preview}]")
        |> Seq.toArray
