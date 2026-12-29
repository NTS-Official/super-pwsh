namespace SuperPwsh

open System.Collections.Generic

[<Sealed>]
type internal EditJournal() =
    let undo = List<EditPoint>()
    let redo = List<EditPoint>()
    let mutable typing = false

    member _.BreakTyping() = typing <- false

    member this.Record(before: EditPoint) = this.Record(before, false)

    member this.Record(before: EditPoint, isTyping: bool) =
        if not isTyping || not typing then this.Push(undo, before)
        typing <- isTyping
        redo.Clear()

    member this.Restore(buffer: LineBuffer, isRedo: bool) =
        typing <- false
        let source = if isRedo then redo else undo
        if source.Count = 0 then false
        else
            this.Push((if isRedo then undo else redo), buffer.Capture())
            buffer.Restore(source[source.Count - 1])
            source.RemoveAt(source.Count - 1)
            true

    member private _.Push(stack: List<EditPoint>, value: EditPoint) =
        if stack.Count = 0 || stack[stack.Count - 1] <> value then
            stack.Add(value)
            let mutable keep = stack.Count - 1
            let mutable chars = int64 value.Text.Length
            while keep > 0 && stack.Count - keep < 100 && (chars <- chars + int64 stack[keep - 1].Text.Length; chars <= 1_048_576L) do
                keep <- keep - 1
            if keep > 0 then stack.RemoveRange(0, keep)
