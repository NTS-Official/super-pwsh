namespace SuperPwsh

open System
open System.Threading

[<Sealed>]
type internal LineHints(editor: LineEditor, options: EditorOptions, wake: AutoResetEvent) =
    let gate = obj()
    let mutable document = CompletionRequest("", 0, -1L)
    let mutable local, remote = None, None
    let mutable merged: CompletionSnapshot = null
    let mutable showAt, actionDeadline = Int64.MaxValue, 0L
    let mutable service: LanguageService = null
    let mutable selected: CompletionItem = null
    let mutable signatureRequested = false
    let mutable changed, closed = false, false

    let matches text cursor revision =
        revision = document.Revision && cursor = document.Cursor && text = document.Text

    let publish (result: Insights) store =
        lock gate (fun () ->
            if not closed && matches result.Text result.Cursor result.Revision then
                store (Some result)
                changed <- true
                wake.Set() |> ignore)

    let publishRemote result = publish result (fun value -> remote <- value)

    let showActions (actions: CompletionSnapshot) (targets: NavigationTarget[]) =
        let key =
            if not options.LanguageServerEnabled then "LanguageServerDisabled"
            elif isNull actions && isNull targets then "Unavailable"
            elif editor.Navigation <> NavigationKind.None then "NoLocations"
            elif editor.Action = EditorAction.Rename then "NoRename"
            else "NoActions"
        let notice =
            match options.Bindings.Label("Escape") with
            | null -> options.Ui[key]
            | escape -> options.Ui[key] + " · " + escape
        if editor.Navigation <> NavigationKind.None then
            editor.ShowNavigation((if isNull targets then [||] else targets), notice)
        else
            let server =
                if isNull actions then CompletionSnapshot(document.Revision, document.Text, document.Cursor, 0, document.Text.Length, [||])
                else actions
            let suggestions =
                if editor.Action <> CodeActions then server
                else
                    let edits = LocalRefactors.ForSelection(document, editor.Buffer.SelectionStart, editor.Buffer.SelectionEnd, options.Ui)
                    server.Append(edits, false)
            editor.ShowActions(suggestions, notice)
        changed <- true

    member _.PublishLocal(result) = publish result (fun value -> local <- value)
    member _.Close() = lock gate (fun () -> closed <- true)

    member _.Update(engine: CompletionEngine, language: LanguageService, cwd: string) =
        let next = editor.Document
        if not editor.Finished && not (matches next.Text next.Cursor next.Revision) then
            signatureRequested <- false
            lock gate (fun () ->
                document <- next
                local <- None
                remote <- None
                merged <- null
                selected <- null
                service <- language
                changed <- true)
            showAt <- if options.HoverDelay = 0 then Int64.MaxValue else Environment.TickCount64 + int64 options.HoverDelay
            if next.Text.Length > LanguageActions.DocumentLimit ||
               (String.IsNullOrWhiteSpace(next.Text) && editor.Navigation <> NavigationKind.WorkspaceSymbols) then
                if not (isNull language) then language.Clear()
            elif editor.ActionState = ActionMode.TypingName then
                if not (isNull language) then language.PrepareRename(next, cwd, options, publishRemote)
            elif editor.ActionState = ActionMode.Waiting then
                actionDeadline <- Environment.TickCount64 + 12000L
                if not (isNull language) then
                    let buffer = editor.Buffer
                    let selection = { Start = buffer.SelectionStart; Length = buffer.SelectionEnd - buffer.SelectionStart }
                    match editor.Action with
                    | EditorAction.Navigate kind -> language.RequestNavigation(next, cwd, options, kind, buffer.SelectedText, publishRemote)
                    | Format -> language.RequestFormatting(next, cwd, options, selection, publishRemote)
                    | ExpandAlias -> language.RequestExpandAlias(next, cwd, options, selection, publishRemote)
                    | CommentHelp -> language.RequestCommentHelp(next, cwd, options, publishRemote)
                    | EditorAction.Rename -> language.RequestRename(next, cwd, options, editor.RenameText, publishRemote)
                    | CodeActions -> language.RequestActions(next, cwd, options, buffer.SelectionStart, buffer.SelectionEnd, publishRemote)
            else
                engine.Inspect(next)
                if not (isNull language) then language.Update(next, cwd, options, publishRemote)
        if editor.Expanded && not (signatureRequested || options.AutoSignatureHelp || editor.Menu.HasSelection ||
                                   editor.Finished || isNull language) && options.ShowTooltips then
            signatureRequested <- true
            language.RequestSignature()

    member _.Refresh() =
        let dirty =
            lock gate (fun () ->
                if editor.ActionState = ActionMode.TypingName then
                    match remote with
                    | Some result when not (isNull result.Actions) -> showActions result.Actions null
                    | _ -> ()
                elif editor.ActionState = ActionMode.Waiting then
                    let actions, targets = match remote with Some result -> result.Actions, result.Navigation | _ -> null, null
                    let status = if isNull service then null else service.Status
                    if not (isNull actions && isNull targets) || isNull status || status.StartsWith("Unavailable") ||
                       status.StartsWith("Failed") || Environment.TickCount64 >= actionDeadline then showActions actions targets
                else
                    let completion = match remote with Some result -> result.Completion | _ -> null
                    if not (isNull completion) && completion.Items.Count > 0 && not (Object.ReferenceEquals(merged, completion)) then
                        merged <- completion
                        editor.Merge(completion) |> ignore
                    if options.ShowTooltips && not (isNull merged || isNull service) then
                        let item = editor.Menu.GetSelectedCompletion()
                        if not (Object.ReferenceEquals(selected, item)) then
                            selected <- item
                            let range = if isNull item then Unchecked.defaultof<EditRange> else editor.Menu.Completions.RangeOf(item)
                            service.ResolveCompletion(merged, item, range)
                let value = changed
                changed <- false
                value)
        if showAt = Int64.MaxValue || Environment.TickCount64 < showAt then dirty
        else
            showAt <- Int64.MaxValue
            true

    member _.Compose() =
        let local, remote = lock gate (fun () -> local, remote)
        editor.TipVisible <- false
        let empty =
            { Tokens = [||]; Diagnostics = [||]; Hover = ""; Signature = ""; Expanded = editor.Expanded
              Prediction = ""; Decorations = [||] }
        if editor.ActionState <> ActionMode.Closed then { empty with Signature = editor.ActionPrompt; Expanded = true }
        elif editor.Menu.Mode = MenuMode.HistoryList then empty
        elif editor.Menu.HasSelection then
            match remote |> Option.bind _.Resolved with
            | Some (item, tip) when Object.ReferenceEquals(item, editor.Menu.GetSelectedCompletion()) ->
                { empty with Hover = tip }
            | _ -> empty
        elif editor.Buffer.Text <> document.Text then empty
        else
            let get values selector fallback = match values with Some result -> selector result | None -> fallback
            let tokens =
                if not options.SemanticHighlighting then [||]
                else Array.append (get remote _.Tokens [||]) (get local _.Tokens [||])
            let colors =
                if options.DocumentHighlights && not editor.Dismissed then Array.append tokens (get remote _.Highlights [||])
                else tokens
            let issues =
                if not options.Diagnostics || editor.Dismissed then [||]
                else
                    Array.append (get local _.Diagnostics [||]) (get remote _.Diagnostics [||])
                    |> Array.distinctBy (fun issue -> issue.Start, issue.Message)
            let help = (editor.Expanded || showAt = Int64.MaxValue) && options.ShowTooltips && not editor.Dismissed && not editor.Menu.HasSelection
            let localHover = get local _.Hover ""
            let mutable hover = match get remote _.Hover "" with "" -> localHover | value -> value
            if localHover.StartsWith('-') && not (hover.StartsWith(localHover, StringComparison.OrdinalIgnoreCase)) then
                hover <- localHover + "\n" + hover
            let signature =
                if not options.AutoSignatureHelp && not editor.Expanded then ""
                else match get remote _.Signature "" with "" -> get local _.Signature "" | value -> value
            let hints = if editor.Dismissed then [||] else get remote _.Decorations [||]
            let decorations =
                if options.InlineDiagnostics && issues.Length > 0 then
                    Array.append hints (LanguageResults.DiagnosticDecorations(LanguageDocument("", document.Text), issues))
                else hints
            if help then
                match decorations |> Array.tryFind (fun hint -> hint.Offset = document.Cursor && hint.Tooltip.Length > 0) with
                | Some hint -> hover <- if hover.Length = 0 then hint.Tooltip else hint.Tooltip + "\n" + hover
                | None -> ()
            editor.TipVisible <- issues.Length > 0 || (help && (signature.Length > 0 || hover.Length > 0))
            { Tokens = colors; Diagnostics = issues; Expanded = editor.Expanded; Prediction = editor.Prediction
              Hover = if help then hover else ""
              Signature = if help then signature else ""
              Decorations = if decorations.Length < 2 then decorations else Array.sortBy _.Offset decorations }
