namespace SuperPwsh

open System
open System.Collections.Generic
open System.Linq
open System.Management.Automation
open System.Runtime.InteropServices

[<Struct>]
type internal EditRange =
    { Start: int
      Length: int }

    member this.Valid(input: string) =
        let splits i = i > 0 && i < input.Length && Char.IsSurrogatePair(input, i - 1)
        this.Start >= 0 && this.Start <= input.Length && this.Length >= 0 && this.Length <= input.Length - this.Start &&
        not (splits this.Start || splits (this.Start + this.Length))

type internal NativePathHint =
    | Native
    | Suppress
    | Lookup of Prefix: string * Range: EditRange

[<Struct>]
type internal CompletionRequest =
    val Text: string
    val Cursor: int
    val Revision: int64
    val AllowEmpty: bool
    val PathHint: NativePathHint

    new(text, cursor, revision, [<Optional; DefaultParameterValue(false)>] allowEmpty: bool,
        [<Optional>] pathHint: NativePathHint) =
        { Text = text; Cursor = cursor; Revision = revision; AllowEmpty = allowEmpty
          PathHint = if isNull (box pathHint) then Native else pathHint }

[<Sealed; AllowNullLiteral>]
type internal CompletionItem(completionText: string, listItemText: string, toolTip: string,
                             resultType: CompletionResultType, [<Optional>] range: Nullable<EditRange>) =
    member _.CompletionText = completionText
    member _.ListItemText = listItemText
    member _.ToolTip = toolTip
    member _.ResultType = resultType
    member _.Range = range

    static member FromNative(item: CompletionResult, [<Optional>] range: Nullable<EditRange>) =
        let label = if String.IsNullOrEmpty(item.ListItemText) then item.CompletionText else item.ListItemText
        let tip = if isNull item.ToolTip then "" else TextWidth.WithoutSgr(item.ToolTip)
        CompletionItem(item.CompletionText, TextWidth.WithoutSgr(label), tip, item.ResultType, range)

    member _.Insertion(appendSeparator: bool) =
        let value = LineBuffer.NormalizeNewlines(completionText)
        let length = value.Length
        if not appendSeparator || resultType <> CompletionResultType.ProviderContainer || length = 0 then
            struct (value, length)
        else
            // CompleteInput sometimes includes the invocation operator. Keep a balanced
            // quote and leave the caret inside it for the next directory component.
            let last = value[length - 1]
            let opening = if value.StartsWith("& ", StringComparison.Ordinal) then 2 else 0
            let quoted = last = '\'' || last = '"'
            let caret = if quoted then length - 1 else length
            if quoted && (caret <= opening || value[opening] <> last) then struct (value, length)
            elif value[caret - 1] = '\\' || value[caret - 1] = '/' then struct (value, caret)
            else struct (value.Insert(caret, "\\"), caret + 1)

[<Sealed; AllowNullLiteral>]
type internal CompletionSnapshot(revision: int64, inputText: string, cursor: int, replacementIndex: int,
                                 replacementLength: int, items: IReadOnlyList<CompletionItem>,
                                 [<Optional; DefaultParameterValue(false)>] isCodeAction: bool) =
    member _.Revision = revision
    member _.InputText = inputText
    member _.Cursor = cursor
    member _.ReplacementIndex = replacementIndex
    member _.ReplacementLength = replacementLength
    member _.Items = items
    member _.IsCodeAction = isCodeAction
    member _.Matches(version: int64, text: string, position: int) =
        revision = version && cursor = position && inputText = text

    member _.RangeOf(item: CompletionItem) =
        item.Range.GetValueOrDefault({ Start = replacementIndex; Length = replacementLength })

    member _.WithItems(next: IReadOnlyList<CompletionItem>) =
        CompletionSnapshot(revision, inputText, cursor, replacementIndex, replacementLength, next, isCodeAction)

    member this.Validated() =
        let valid item = this.RangeOf(item).Valid(inputText)
        if items.All(valid) then this else this.WithItems(items.Where(valid).ToArray())

    // Equal labels can apply different edits. Compare the splice and the final caret.
    member this.EditKey(item: CompletionItem, appendSeparator: bool) =
        let range = this.RangeOf(item)
        let struct (value, caret) = item.Insertion(appendSeparator)
        let prefix = inputText.AsSpan(range.Start, range.Length).CommonPrefixLength(value.AsSpan())
        struct (range.Start + prefix, range.Length - prefix, value.Substring(prefix), range.Start + caret)

    member this.Append(native: CompletionSnapshot, appendSeparator: bool) =
        if items.Count = 0 then native
        elif native.Items.Count = 0 then this
        else
            let seen = HashSet<struct (int * int * string * int)>()
            let merged = ResizeArray<CompletionItem>(items.Count + native.Items.Count)
            for item in items do
                seen.Add(this.EditKey(item, appendSeparator)) |> ignore
                merged.Add(item)
            for item in native.Items do
                if seen.Add(native.EditKey(item, appendSeparator)) then
                    merged.Add(CompletionItem(item.CompletionText, item.ListItemText, item.ToolTip, item.ResultType,
                                              Nullable(native.RangeOf(item))))
            this.WithItems(merged)

[<AllowNullLiteral>]
type internal ICompletionObserver =
    abstract Edited: revision: int64 * text: string * cursor: int -> unit
    abstract Computed: revision: int64 * milliseconds: float -> unit
    abstract Visible: revision: int64 -> unit
    abstract NativeReady: revision: int64 -> unit
