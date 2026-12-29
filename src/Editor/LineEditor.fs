namespace SuperPwsh

open System
open System.Collections.Generic
open System.Diagnostics
open System.Management.Automation
open System.Management.Automation.Language
open System.Runtime.InteropServices

type internal ActionMode =
    | Closed = 0
    | TypingName = 1
    | Waiting = 2
    | Preview = 3
    | Message = 4

type internal NavigationKind =
    | None = 0
    | Definition = 1
    | References = 2
    | Symbols = 3
    | WorkspaceSymbols = 4
    | FoldingRanges = 5
    | CodeLens = 6
    | CommandHelp = 7
    | Commands = 8
    | ModuleDetails = 9

type internal NavigationTarget =
    { Label: string
      Detail: string
      Range: Nullable<EditRange> }

[<Struct>]
type internal PasteTarget =
    { Visible: EditPoint
      Origin: EditPoint voption
      History: bool }

type private Pick = NoPick | First | Last
type private RevisionChange = Refresh | Dismiss
type private EditKind = Typing | Edit
type internal EditorAction = CodeActions | Rename | Format | ExpandAlias | CommentHelp | Navigate of NavigationKind

// The input thread owns this state. Navigation changes the preview without revising the document.
[<Sealed>]
type internal LineEditor(history: HistoryStore, [<Optional>] clipboard: ITextClipboard, [<Optional>] options: EditorOptions,
                         [<Optional>] fast: FastCompletion, [<Optional>] observer: ICompletionObserver) =
    let options = if isNull options then EditorOptions() else options
    let buffer, menu, journal = LineBuffer(), MenuState(), EditJournal()
    let mutable submitted: string = null
    let mutable canceled, secondary, expanded, dismissed, tipVisible = false, false, false, false, false
    let mutable revision = 0L
    let mutable actionState = ActionMode.Closed
    let mutable action = CodeActions
    let mutable navigationTargets: NavigationTarget[] = [||]
    let mutable navigationIndex = 0
    let mutable renameText, notice = "", ""
    let mutable origin: EditPoint voption = ValueNone
    let mutable recall: IReadOnlyList<string> = null
    let mutable recallIndex = -1
    let mutable goal = Nullable<int>()
    let mutable acceptSuggestions, requestDue, awaiting = false, false, false
    let mutable pickOnArrival = NoPick
    let mutable packetDown, highSurrogate = '\000', '\000'

    let baseText () = match origin with ValueSome state -> state.Text | _ -> buffer.Text
    let baseCursor () = match origin with ValueSome state -> state.Cursor | _ -> buffer.Cursor
    let matches (snap: CompletionSnapshot) = not (isNull snap) && snap.Matches(revision, baseText (), baseCursor ())
    let currentGrid () = menu.Mode = MenuMode.CompletionGrid && matches menu.Completions
    let historyOpen () = menu.Mode = MenuMode.HistoryList
    let readClipboard () = if isNull clipboard then null else clipboard.Read()
    let copySelection () = not (isNull clipboard) && clipboard.Write(buffer.SelectedText)
    let navigation () = match action with Navigate kind -> kind | _ -> NavigationKind.None

    let invalidate change =
        if actionState <> ActionMode.Closed then menu.Hide()
        actionState <- ActionMode.Closed
        action <- CodeActions
        navigationTargets <- [||]
        navigationIndex <- 0
        renameText <- ""
        acceptSuggestions <- change = Refresh
        dismissed <- false
        expanded <- false
        tipVisible <- false
        revision <- revision + 1L
        if acceptSuggestions && not (isNull observer) then observer.Edited(revision, buffer.Text, buffer.Cursor)
        secondary <- acceptSuggestions && buffer.Length > 0
        requestDue <- secondary
        awaiting <- secondary
        // Keep the old grid visible during refresh. Only currentGrid can make it selectable.
        if awaiting && menu.Mode = MenuMode.CompletionGrid then menu.ClearSelection() else menu.Hide()
        pickOnArrival <- NoPick

    let preview () =
        if menu.HasSelection && (menu.Mode <> MenuMode.CompletionGrid || currentGrid ()) then
            if origin.IsNone then origin <- ValueSome(buffer.Capture())
            journal.BreakTyping()
            match menu.GetSelectedHistory(), menu.GetSelectedCompletion() with
            | entry, _ when not (isNull entry) -> buffer.SetText(entry)
            | _, item when not (isNull item) ->
                let range = menu.Completions.RangeOf(item)
                buffer.Restore(origin.Value)
                let struct (text, caret) = item.Insertion(options.AutoAppendDirectorySeparator)
                buffer.ReplaceRange(range.Start, range.Length, text, Nullable caret)
            | _ -> ()

    let previewNavigation () =
        if options.LiveInsertOnNavigate || actionState = ActionMode.Preview then preview ()

    let undoPreview () =
        if origin.IsSome then buffer.Restore(origin.Value)
        origin <- ValueNone
        menu.ClearSelection()

    let publish (snapshot: CompletionSnapshot) keepSelection =
        let pick = pickOnArrival
        pickOnArrival <- NoPick
        menu.UpdateCompletions(snapshot, keepSelection)
        if pick <> NoPick && currentGrid () && menu.PickCompletion((pick = Last)) then previewNavigation ()

    let enterRunsSelection () =
        let item = menu.GetSelectedCompletion()
        actionState = ActionMode.Closed &&
        (options.EnterBehaviorWhenSelected = EnterBehavior.ConfirmAndExecute ||
         (options.EnterBehaviorWhenSelected = EnterBehavior.ExecuteHistoryOnly &&
          (historyOpen () || (not (isNull item) && item.ResultType = CompletionResultType.History))))

    let recordPreview () =
        match origin with
        | ValueSome state when state.Text <> buffer.Text -> journal.Record(state)
        | _ -> ()
        origin <- ValueNone

    let confirm execute =
        if not menu.HasSelection || (menu.Mode = MenuMode.CompletionGrid && not (currentGrid ())) then undoPreview ()
        else
            if not options.LiveInsertOnNavigate then preview ()
            recordPreview ()
            if execute then submitted <- buffer.Text else invalidate Refresh

    let toggleHistory () =
        undoPreview ()
        pickOnArrival <- NoPick
        if historyOpen () then
            if not (menu.RestoreCompletionPreview(revision, buffer.Text, buffer.Cursor)) && not awaiting then invalidate Refresh
        else
            buffer.ClearSelection()
            if not (matches menu.Completions) then menu.ForgetCompletions()
            menu.ShowHistory(history.Search(buffer.Text))

    let stepRecall delta =
        if isNull recall && delta > 0 then
            let entries = history.RecallNewestFirst()
            if entries.Count > 0 then
                recall <- entries
                recallIndex <- -1
        if not (isNull recall) then
            let next = Math.Clamp(recallIndex + delta, -1, recall.Count - 1)
            if next <> recallIndex then
                recallIndex <- next
                buffer.SetText(if next < 0 then "" else recall[next])
                if next < 0 then recall <- null
                goal <- Nullable()
                invalidate Dismiss

    let textEdited () =
        recall <- null
        if buffer.Length = 0 then invalidate Dismiss
        elif not (historyOpen ()) then invalidate Refresh
        else
            revision <- revision + 1L
            requestDue <- false
            awaiting <- false
            pickOnArrival <- NoPick
            menu.ForgetCompletions()
            menu.ShowHistory(history.Search(buffer.Text))

    let selectCompletion pick confirmSingle =
        if historyOpen () && pick = Last then
            if menu.PickPrevious() then previewNavigation ()
        elif currentGrid () && menu.PickCompletion((pick = Last)) then
            previewNavigation ()
            if confirmSingle && menu.CurrentItemCount = 1 then confirm false
        elif buffer.Length > 0 then
            // Navigation may reuse an unsent or in-flight request for this revision.
            if not awaiting then invalidate Refresh
            pickOnArrival <- pick

    let change kind edit =
        let before = match origin with ValueSome state -> state | _ -> buffer.Capture()
        let takeover = origin.IsSome
        origin <- ValueNone
        goal <- Nullable()
        if edit () || takeover then
            if buffer.Text <> before.Text then
                journal.Record(before, kind = Typing && not takeover && not before.Anchor.HasValue)
            textEdited ()

    let move extend collapseLeft step =
        let wasHistory, hadSelection, hadPreview = historyOpen (), buffer.HasSelection, origin.IsSome
        let moved =
            match collapseLeft with
            | Some left when not extend && hadSelection ->
                buffer.CollapseSelection(left)
                true
            | _ ->
                if extend then buffer.StartSelection() else buffer.ClearSelection()
                step ()
        recordPreview ()
        if moved || wasHistory || hadPreview || hadSelection then
            invalidate (if wasHistory || menu.Mode = MenuMode.CompletionGrid || awaiting then Refresh else Dismiss)

    let insert kind text = change kind (fun () -> buffer.Insert(text); true)

    let insertCharacter ch =
        if Char.IsHighSurrogate(ch) then highSurrogate <- ch
        elif not (Char.IsLowSurrogate(ch) && highSurrogate = '\000') then
            let text = if Char.IsLowSurrogate(ch) then String([| highSurrogate; ch |]) else string ch
            highSurrogate <- '\000'
            insert (if Char.IsWhiteSpace(ch) then Edit else Typing) text

    let closeActions () =
        undoPreview ()
        invalidate Dismiss
        dismissed <- true

    let jumpToNavigationTarget (range: EditRange) =
        let target =
            if navigation () = NavigationKind.FoldingRanges then
                { buffer.Capture() with Cursor = range.Start + range.Length; Anchor = Nullable(range.Start) }
            else { buffer.Capture() with Cursor = range.Start; Anchor = Nullable() }
        closeActions ()
        buffer.Restore(target)
        goal <- Nullable()

    let appendName (text: string) =
        if not (String.IsNullOrEmpty(text)) then
            let name = renameText + text
            if name.Length <= 128 && Seq.forall (fun c -> Char.IsLetterOrDigit(c) || c = '_' || c = '-') name then
                renameText <- name

    let paste text (beforeEscape: PasteTarget voption) =
        if actionState = ActionMode.TypingName then appendName text
        else
            let target =
                if actionState = ActionMode.Closed then beforeEscape
                else
                    closeActions ()
                    ValueNone
            journal.BreakTyping()
            highSurrogate <- '\000'
            if not (String.IsNullOrEmpty(text)) then
                let normalized = LineBuffer.NormalizeNewlines(text)
                let printable c = not (Char.IsControl(c)) || c = '\t' || c = '\n'
                let value = if Seq.forall printable normalized then normalized else String.filter printable normalized
                if value.Length > 0 then
                    match target with
                    | ValueSome state ->
                        buffer.Restore(state.Visible)
                        origin <- state.Origin
                        if state.History then menu.ShowHistory([||]) else menu.Hide()
                    | ValueNone -> ()
                    insert Edit value

    let actionKey (key: KeyEventRecord) =
        let code = int key.wVirtualKeyCode
        let requested =
            match code, key.Ctrl, key.Shift with
            | _ when key.Alt -> ValueNone
            | 112, false, true -> ValueSome (Navigate NavigationKind.CommandHelp)
            | 190, true, false | 113, false, false -> ValueSome CodeActions
            | 113, false, true -> ValueSome ExpandAlias
            | 113, true, false -> ValueSome CommentHelp
            | 114, false, false -> ValueSome Rename
            | 119, false, true -> ValueSome Format
            | 123, false, false -> ValueSome (Navigate NavigationKind.Definition)
            | 123, false, true -> ValueSome (Navigate NavigationKind.References)
            | 115, false, false -> ValueSome (Navigate NavigationKind.Symbols)
            | 115, false, true -> ValueSome (Navigate NavigationKind.WorkspaceSymbols)
            | 117, false, false -> ValueSome (Navigate NavigationKind.FoldingRanges)
            | 118, false, false -> ValueSome (Navigate NavigationKind.CodeLens)
            | 120, false, false -> ValueSome (Navigate NavigationKind.Commands)
            | 120, false, true -> ValueSome (Navigate NavigationKind.ModuleDetails)
            | _ -> ValueNone
        match requested with
        | ValueSome next ->
            undoPreview ()
            recall <- null
            invalidate Dismiss
            if buffer.Length <= 65536 &&
               (next = Navigate NavigationKind.WorkspaceSymbols || not (String.IsNullOrWhiteSpace(buffer.Text))) then
                journal.BreakTyping()
                highSurrogate <- '\000'
                action <- next
                if not options.LanguageServerEnabled && next <> CodeActions then
                    actionState <- ActionMode.Message
                    notice <- options.Ui["LanguageServerDisabled"]
                else
                    actionState <- if next = Rename then ActionMode.TypingName else ActionMode.Waiting
            true
        | ValueNone when actionState = ActionMode.Closed -> false
        | ValueNone when code = 27 || key.IsCtrl('C') || key.IsCtrl('Z') ->
            closeActions ()
            true
        | ValueNone when actionState = ActionMode.TypingName ->
            if code = 13 && renameText.Length > 0 && (Char.IsLetter(renameText[0]) || renameText[0] = '_') then
                revision <- revision + 1L
                actionState <- ActionMode.Waiting
            elif code = 8 && renameText.Length > 0 then renameText <- renameText.Substring(0, renameText.Length - 1)
            elif key.IsCtrl('V') then
                let value = readClipboard ()
                if not (isNull value) then appendName (value.TrimStart('$'))
            elif not key.Alt && not key.Ctrl then appendName (string key.UnicodeChar)
            true
        | ValueNone when (code = 13 || code = 9) && not (key.Alt || key.Ctrl || key.Shift) ->
            if actionState = ActionMode.Preview && navigationTargets.Length > 0 then
                let range = navigationTargets[navigationIndex].Range
                if range.HasValue then jumpToNavigationTarget range.Value
            elif actionState = ActionMode.Preview && menu.HasSelection then confirm false
            elif actionState = ActionMode.Message then closeActions ()
            true
        | ValueNone when actionState = ActionMode.Message && action = Rename ->
            // A late rejection must not redirect the remainder of a name into the command.
            true
        | ValueNone when actionState = ActionMode.Preview && navigationTargets.Length > 0 && not (key.Alt || key.Ctrl || key.Shift) &&
                         (code >= 33 && code <= 40) ->
            let last = navigationTargets.Length - 1
            navigationIndex <-
                match code with
                | 33 -> max 0 (navigationIndex - max 1 menu.VisibleRows)
                | 34 -> min last (navigationIndex + max 1 menu.VisibleRows)
                | 35 -> last
                | 36 -> 0
                | 37 | 38 -> if navigationIndex = 0 then last else navigationIndex - 1
                | _ -> if navigationIndex = last then 0 else navigationIndex + 1
            true
        | ValueNone ->
            let moved =
                actionState = ActionMode.Preview && not key.Ctrl && not key.Alt &&
                match code with
                | 38 | 37 | 9 -> menu.PickPrevious()
                | 40 | 39 -> menu.MoveRight() || menu.PickCompletion(false)
                | _ -> false
            if moved then preview () else closeActions ()
            moved

    let prediction () =
        if not options.HistoryCompletion || buffer.Length = 0 || buffer.Cursor <> buffer.Length ||
           buffer.HasSelection || menu.HasSelection || historyOpen () || dismissed then ""
        else
            match history.CompletionPrefixes(buffer.Text).Find(fun value -> not (value.Contains('\n'))) with
            | null -> ""
            | value -> value.Substring(buffer.Length)

    let vertical up shift =
        let multiline =
            if up then buffer.Text.AsSpan(0, buffer.Cursor).Contains('\n')
            else buffer.Text.AsSpan(buffer.Cursor).Contains('\n')
        if shift || (not menu.HasSelection && not (historyOpen ()) && multiline) then
            move shift None (fun () -> buffer.MoveVertical((if up then -1 else 1), &goal))
        elif historyOpen () || menu.HasSelection then
            if not menu.HasSelection || not up then
                if menu.MoveDown() then previewNavigation ()
            elif menu.MoveUp() then previewNavigation ()
            elif historyOpen () then toggleHistory ()
            else undoPreview ()
        elif up then toggleHistory ()
        else selectCompletion First false

    let horizontal left ctrl shift =
        if not ctrl && not shift && currentGrid () && menu.HasSelection then
            if (if left then menu.MoveLeft() else menu.MoveRight()) then previewNavigation ()
        else
            let suffix = if left || shift then "" else prediction ()
            if suffix.Length > 0 then
                let mutable finish = 0
                while finish < suffix.Length && Char.IsWhiteSpace(suffix[finish]) do finish <- finish + 1
                while finish < suffix.Length && not (Char.IsWhiteSpace(suffix[finish])) do finish <- finish + 1
                paste (if ctrl then suffix.Substring(0, finish) else suffix) ValueNone
            elif ctrl then move shift None (if left then buffer.MoveWordLeft else buffer.MoveWordRight)
            else move shift (Some left) (if left then buffer.MoveLeft else buffer.MoveRight)

    let editKey (key: KeyEventRecord) =
        let code, ch = int key.wVirtualKeyCode, key.UnicodeChar
        let ctrl, shift = key.Ctrl && not key.Alt, key.Shift
        let edit = change Edit
        let newline () = paste "\n" ValueNone
        match code with
        | _ when key.IsCtrl('C') ->
            if buffer.HasSelection then
                if copySelection () then buffer.ClearSelection()
            else
                canceled <- true
                buffer.Clear()
                submitted <- ""
        | _ when key.IsCtrl('X') ->
            if buffer.HasSelection && copySelection () then edit buffer.DeleteSelection
        | _ when key.IsCtrl('V') -> paste (readClipboard ()) ValueNone
        | _ when key.IsCtrl('Z') || key.IsCtrl('Y') ->
            if origin.IsSome then undoPreview ()
            elif journal.Restore(buffer, key.IsCtrl('Y')) then textEdited ()
        | _ when key.IsCtrl('D') && buffer.Length = 0 -> submitted <- "exit"
        | _ when key.IsCtrl('R') -> toggleHistory ()
        | _ when key.IsCtrl('W') -> edit buffer.DeleteWordBackward
        | _ when key.IsCtrl('U') -> edit buffer.DeleteToStart
        | _ when key.IsCtrl('K') -> edit buffer.DeleteToEnd
        | _ when key.IsCtrl('A') -> move shift None buffer.MoveHome
        | _ when key.IsCtrl('E') -> move shift None buffer.MoveEnd
        | _ when (code = 13 && shift) || key.IsCtrl('J') -> newline ()
        | 13 ->
            if menu.HasSelection then confirm (enterRunsSelection ())
            else
                let _, _, errors = Parser.ParseInput(buffer.Text)
                if errors |> Array.exists (fun error -> error.IncompleteInput) then newline ()
                else submitted <- buffer.Text
        | 9 ->
            if shift then selectCompletion Last false
            elif menu.HasSelection then confirm false
            else
                if historyOpen () then toggleHistory ()
                selectCompletion First true
        | 27 ->
            if historyOpen () then toggleHistory ()
            elif menu.HasSelection then undoPreview ()
            elif buffer.HasSelection then buffer.ClearSelection()
            elif menu.Mode <> MenuMode.Hidden || awaiting || (options.LayoutMode = LayoutMode.StackedSections && secondary) then
                invalidate Dismiss
                dismissed <- true
            elif buffer.Length > 0 then edit (fun () -> buffer.Clear(); true)
        | 38 | 40 -> vertical (code = 38) shift
        | 37 | 39 -> horizontal (code = 37) ctrl shift
        | 36 -> move shift None (if ctrl then buffer.MoveHome else buffer.MoveLineStart)
        | 35 -> move shift None (if ctrl then buffer.MoveEnd else buffer.MoveLineEnd)
        | 8 -> edit (if ctrl || ch = '\x7f' then buffer.DeleteWordBackward else buffer.Backspace)
        | 46 -> edit (if ctrl then buffer.DeleteWordForward else buffer.Delete)
        | 0 when ch = '\x7f' -> edit buffer.DeleteWordBackward
        | _ when not (ctrl || key.Alt || Char.IsControl(ch)) -> insertCharacter ch
        | _ -> ()

    let dispatch (raw: KeyEventRecord) =
        if not raw.Alt && not raw.Shift && (raw.UnicodeChar = '\x1c' ||
           (raw.Ctrl && (raw.wVirtualKeyCode = 0xdcus || raw.UnicodeChar = '\\'))) then
            options.ShowHints <- not options.ShowHints
        else
            let key = options.Bindings.Resolve(raw)
            let code, ctrl = int key.wVirtualKeyCode, key.Ctrl && not key.Alt
            match code with
            | _ when actionKey key -> ()
            | 112 when not key.Alt && not ctrl ->
                expanded <- not expanded
                dismissed <- false
            | 27 when expanded || (tipVisible && not menu.HasSelection && not buffer.HasSelection) ->
                expanded <- false
                tipVisible <- false
                dismissed <- true
            | 32 when ctrl ->
                undoPreview ()
                invalidate Refresh
            | 33 | 34 when menu.CurrentItemCount > 0 ->
                let step = if code = 33 then menu.MoveUp else menu.MoveDown
                let mutable rows = max 1 menu.VisibleRows
                while rows > 0 && step () do rows <- rows - 1
                previewNavigation ()
            // Unbound modifiers must not submit or navigate. LF is the Ctrl+J alias.
            | 13 when key.Alt || (ctrl && (key.Shift || key.UnicodeChar <> '\n')) -> ()
            | 9 | 27 | 38 | 40 when key.Ctrl || key.Alt -> ()
            | 35 | 36 | 37 | 39 | 8 | 46 when key.Alt -> ()
            | _ ->
                let arrow = code = 38 || code = 40
                if not arrow then goal <- Nullable()
                if Char.IsControl(key.UnicodeChar) || key.Ctrl || key.Alt then
                    highSurrogate <- '\000'
                    journal.BreakTyping()
                if arrow && not key.Shift && menu.Mode = MenuMode.Hidden && (not (isNull recall) || buffer.Length = 0) then
                    stepRecall (if code = 38 then 1 else -1)
                elif not (isNull recall) && (code = 27 || key.IsCtrl('Z')) then
                    recall <- null
                    buffer.Clear()
                    invalidate Dismiss
                else
                    recall <- null
                    editKey key

    member _.Buffer = buffer
    member _.Menu = menu
    member _.SubmittedLine = submitted
    member _.Canceled = canceled
    member _.Finished = not (isNull submitted)
    member _.AwaitingCompletion = awaiting
    member _.FilterText = baseText ()
    member _.ShowSecondaryHistory = secondary
    member _.Document = CompletionRequest(baseText (), baseCursor (), revision)
    member _.Expanded = expanded
    member _.Dismissed = dismissed
    member _.TipVisible with get () = tipVisible and set value = tipVisible <- value
    member _.Prediction = prediction ()
    member _.EnterRunsSelection = enterRunsSelection ()
    member _.ActionState = actionState
    member _.Action = action
    member _.RenameText = renameText
    member _.Navigation = navigation ()
    member _.NavigationTargets: IReadOnlyList<NavigationTarget> = navigationTargets
    member _.NavigationIndex = navigationIndex
    member _.FormatRequested = action = Format
    member _.ActionPrompt =
        match actionState with
        | ActionMode.TypingName -> options.Ui["RenamePrompt"] + " > " + renameText + "▏"
        | ActionMode.Waiting -> options.Ui["Waiting"]
        | ActionMode.Preview when not options.ShowPanelHeaders ->
            match action with
            | Format -> options.Ui["Format"]
            | ExpandAlias -> options.Ui["ExpandAlias"]
            | CommentHelp -> options.Ui["CommentHelp"]
            | _ -> options.Ui["CodeActions"]
        | ActionMode.Message -> notice
        | _ -> ""

    member _.ShowActions(actions: CompletionSnapshot, emptyMessage: string) =
        let rejectedRename = actionState = ActionMode.TypingName && actions.Items.Count = 0
        if (actionState = ActionMode.Waiting || rejectedRename) && navigation () = NavigationKind.None &&
           actions.Matches(revision, buffer.Text, buffer.Cursor) then
            let valid = actions.Validated()
            if valid.Items.Count = 0 then
                actionState <- ActionMode.Message
                notice <- emptyMessage
            else
                actionState <- ActionMode.Preview
                let previewItems = CompletionSnapshot(valid.Revision, valid.InputText, valid.Cursor, valid.ReplacementIndex,
                                                      valid.ReplacementLength, valid.Items, isCodeAction = true)
                publish previewItems false
                menu.PickCompletion(false) |> ignore
                preview ()

    member _.ShowNavigation(targets: NavigationTarget[], emptyMessage: string) =
        if actionState = ActionMode.Waiting && navigation () <> NavigationKind.None then
            navigationTargets <-
                targets |> Array.map (fun target ->
                    if target.Range.HasValue && not (target.Range.Value.Valid(buffer.Text)) then
                        { target with Range = Nullable() }
                    else target)
            if navigationTargets.Length = 0 then
                actionState <- ActionMode.Message
                notice <- emptyMessage
            elif navigation () = NavigationKind.Definition && navigationTargets.Length = 1 && navigationTargets[0].Range.HasValue then
                jumpToNavigationTarget navigationTargets[0].Range.Value
            else actionState <- ActionMode.Preview

    // A batch may revise the document many times. Only request its final state.
    member this.FlushRequest(send: Action<CompletionRequest>) =
        if requestDue && not this.Finished then
            requestDue <- false
            let request = CompletionRequest(baseText (), baseCursor (), revision, pickOnArrival <> NoPick)
            let start = if isNull observer then 0L else Stopwatch.GetTimestamp()
            let mutable pathHint = Native
            let first = if isNull fast then null else fast.Complete(request, &pathHint)
            if not (isNull observer) then observer.Computed(revision, Stopwatch.GetElapsedTime(start).TotalMilliseconds)
            awaiting <- options.NativeCompletion && (request.AllowEmpty || not (String.IsNullOrWhiteSpace(request.Text)))
            if awaiting then send.Invoke(CompletionRequest(request.Text, request.Cursor, revision, request.AllowEmpty, pathHint))
            if not (isNull first) && (first.Items.Count > 0 || not awaiting) then publish first false
            elif not awaiting then publish (CompletionSnapshot(revision, request.Text, request.Cursor, request.Cursor, 0, [||])) false

    member this.Apply(snap: CompletionSnapshot) =
        if this.Finished || not awaiting || not (matches snap) then false
        else
            requestDue <- false
            awaiting <- false
            this.Merge(snap)

    member this.Merge(snap: CompletionSnapshot) =
        if not acceptSuggestions || this.Finished || not (matches snap) then false
        else
            let first, valid = menu.Completions, snap.Validated()
            let append = matches first && first.Items.Count > 0
            publish (if append then first.Append(valid, options.AutoAppendDirectorySeparator) else valid) append
            true

    member _.GridWritten() =
        if currentGrid () && not (isNull observer) then observer.Visible(revision)

    member _.CapturePasteTarget() = { Visible = buffer.Capture(); Origin = origin; History = historyOpen () }
    member _.Paste(text, target) = paste text target
    member _.VtEscapeMayEndLine =
        options.Bindings.Resolve(KeyEventRecord(bKeyDown = 1, wVirtualKeyCode = 27us, UnicodeChar = '\x1b')).MayEndLine
    member _.TryVtAltBinding(ch, [<Out>] key: byref<KeyEventRecord>) = options.Bindings.TryVtAlt(ch, &key)

    member this.HandleKey(key: KeyEventRecord, [<Out>] remaining: byref<uint16>) =
        remaining <- 0us
        if this.Finished then false
        else
            // ConPTY pairs anonymous down/up packets. An unpaired release still carries text.
            let anonymous = key.wVirtualKeyCode = 0us
            let accept = key.bKeyDown <> 0 || (anonymous && key.UnicodeChar >= ' ' && packetDown <> key.UnicodeChar)
            packetDown <- if key.bKeyDown <> 0 && anonymous then key.UnicodeChar else '\000'
            match int key.wVirtualKeyCode with
            | 16 | 17 | 18 | 20 | 144 | 145 -> false
            | _ when not accept -> false
            | _ ->
                let mutable count = max 1 (int key.wRepeatCount)
                while count > 0 && not this.Finished do
                    dispatch key
                    count <- count - 1
                remaining <- uint16 count
                true
