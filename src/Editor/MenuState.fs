namespace SuperPwsh

open System.Collections.Generic
open System.Runtime.InteropServices

type internal MenuMode =
    | Hidden = 0
    | CompletionGrid = 1
    | HistoryList = 2

[<Sealed>]
type internal MenuState() =
    let mutable mode = MenuMode.Hidden
    let mutable completions: CompletionSnapshot = null
    let mutable history: IReadOnlyList<string> = [||]
    // A visible menu with index -1 is a preview. Editing still targets the original line.
    let mutable selected, top = -1, 0

    member _.Mode = mode
    member _.Completions = completions
    member _.HistoryItems = history
    member _.SelectedIndex = selected
    member _.ScrollTopRow = top
    member val GridColumns = 1 with get, set
    member val VisibleRows = 8 with get, set

    member this.HasSelection = selected >= 0 && selected < this.CurrentItemCount
    member this.CurrentItemCount =
        match mode with
        | MenuMode.CompletionGrid when not (isNull completions) -> completions.Items.Count
        | MenuMode.HistoryList -> history.Count
        | _ -> 0

    member _.ClearSelection() =
        selected <- -1
        top <- 0

    member this.Hide() =
        mode <- MenuMode.Hidden
        completions <- null
        this.ClearSelection()

    member this.RestoreCompletionPreview(revision, text, cursor) =
        if not (isNull completions) && completions.Items.Count > 0 && completions.Matches(revision, text, cursor) then
            mode <- MenuMode.CompletionGrid
            this.ClearSelection()
            true
        else
            this.Hide()
            false

    member this.UpdateCompletions(snapshot: CompletionSnapshot, [<Optional; DefaultParameterValue(false)>] keepSelection: bool) =
        completions <- snapshot
        if mode <> MenuMode.HistoryList then
            mode <- if snapshot.Items.Count = 0 then MenuMode.Hidden else MenuMode.CompletionGrid
            if mode = MenuMode.Hidden || not keepSelection then this.ClearSelection()

    member _.ForgetCompletions() = completions <- null

    member this.ShowHistory(matches: IReadOnlyList<string>) =
        history <- matches
        mode <- MenuMode.HistoryList
        this.ClearSelection()

    member private this.Columns = if mode = MenuMode.CompletionGrid then max 1 this.GridColumns else 1

    member this.EnsureSelectedVisible() =
        if selected >= 0 then
            let row = selected / this.Columns
            let visible = max 1 this.VisibleRows
            if row < top then top <- row
            elif row >= top + visible then top <- row - visible + 1

    member private this.Select(index) =
        if index < 0 || index >= this.CurrentItemCount then false
        else
            selected <- index
            this.EnsureSelectedVisible()
            true

    member this.PickPrevious() =
        this.Select(if selected <= 0 then this.CurrentItemCount - 1 else selected - 1)

    member this.PickCompletion(previous: bool) =
        mode = MenuMode.CompletionGrid && (if previous then this.PickPrevious() else this.Select(0))

    member this.MoveDown() = this.Select(if selected < 0 then 0 else selected + this.Columns)
    member this.MoveLeft() = mode = MenuMode.CompletionGrid && this.Select(selected - 1)
    member this.MoveRight() = mode = MenuMode.CompletionGrid && selected >= 0 && this.Select(selected + 1)

    member this.MoveUp() =
        if selected < 0 then false
        elif selected >= this.Columns then this.Select(selected - this.Columns)
        else
            this.ClearSelection()
            false

    member this.GetSelectedCompletion() =
        if mode = MenuMode.CompletionGrid && this.HasSelection then completions.Items[selected] else null

    member this.GetSelectedHistory() =
        if mode = MenuMode.HistoryList && this.HasSelection then history[selected] else null
