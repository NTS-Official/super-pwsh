namespace SuperPwsh

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Linq
open System.Runtime.InteropServices
open System.Text
open System.Text.Json

[<Sealed; AllowNullLiteral>]
type internal HistoryStore([<Optional>] historyPath: string, [<Optional>] options: EditorOptions, [<Optional>] prior: string) =
    // Preserve case for identity and ignore it for matching. The tail is the newest entry.
    let path = if isNull historyPath then HistoryRules.DefaultPath else historyPath
    let mutable policy = if isNull options then EditorOptions() else options
    let entries = LinkedList<string>()
    let mutable byCommand: Dictionary<string, LinkedListNode<string>> = null
    let gate = obj()

    let rebuildIndex () =
        if policy.HistoryDuplicates <> HistoryDuplicates.All then byCommand <- null
        else
            byCommand <- Dictionary(StringComparer.Ordinal)
            let mutable node = entries.Last
            while not (isNull node) do
                let previous = node.Previous
                if not (byCommand.TryAdd(node.Value, node)) then entries.Remove(node)
                node <- previous

    let remove (node: LinkedListNode<string>) =
        if not (isNull byCommand) then byCommand.Remove(node.Value) |> ignore
        entries.Remove(node)

    let trim () =
        while entries.Count > policy.MaxHistory do remove entries.First

    let remember (command: string) =
        let mutable existing = null
        if policy.HistoryDuplicates <> HistoryDuplicates.None && not (isNull entries.Last) && entries.Last.Value = command then
            false
        elif not (isNull byCommand) && byCommand.TryGetValue(command, &existing) then
            entries.Remove(existing)
            entries.AddLast(existing)
            true // A moved entry is appended to JSONL to preserve order across sessions.
        else
            let node = entries.AddLast(command)
            if not (isNull byCommand) then byCommand.Add(command, node)
            trim ()
            true

    let tryHistoryIO operation action =
        try action ()
        with error when (error :? IOException || error :? UnauthorizedAccessException) ->
            // Keep in-memory editing available even if the history file is locked.
            Trace.TraceWarning("History {0} failed: {1}", operation, error.GetType().Name)

    let load () =
        if File.Exists(path) then
            tryHistoryIO "read" (fun () ->
                for line in File.ReadLines(path, Encoding.UTF8) do
                    try
                        let value = JsonSerializer.Deserialize<string>(line)
                        if not (isNull value) then
                            let text = LineBuffer.NormalizeNewlines(value)
                            if policy.Rules.Classify(text, policy.HistoryMode) <> HistoryDisposition.Skip then
                                remember text |> ignore
                    with :? JsonException -> ()) // A partial line must not hide later entries.

    let seenSet () =
        if policy.HistoryDuplicates = HistoryDuplicates.Consecutive then HashSet<string>(StringComparer.Ordinal) else null

    let subsequence (query: string) (item: string) =
        let mutable index, offset = 0, 0
        while index < query.Length && offset < item.Length do
            if Char.ToUpperInvariant(item[offset]) = Char.ToUpperInvariant(query[index]) then index <- index + 1
            offset <- offset + 1
        index = query.Length

    do
        rebuildIndex ()
        if policy.HistoryMode = HistoryMode.File then
            if File.Exists(prior) then
                tryHistoryIO "import" (fun () ->
                    let command = StringBuilder()
                    for line in File.ReadLines(prior) do
                        if line.EndsWith(char 96) then command.Append(line, 0, line.Length - 1).Append('\n') |> ignore
                        else
                            let value = command.Append(line).ToString()
                            command.Clear() |> ignore
                            if policy.Rules.Classify(value, policy.HistoryMode) = HistoryDisposition.Disk then
                                remember value |> ignore)
            load ()

    static member GetDefaultHistoryPath() = HistoryRules.DefaultPath

    member _.SetPolicy(options: EditorOptions) =
        lock gate (fun () ->
            let old = policy
            let modeChanged = old.HistoryMode <> options.HistoryMode
            policy <- options
            if modeChanged then entries.Clear()
            elif old.SkipCommands <> options.SkipCommands then
                let mutable node = entries.First
                while not (isNull node) do
                    let next = node.Next
                    if options.Rules.Classify(node.Value, options.HistoryMode) = HistoryDisposition.Skip then remove node
                    node <- next
            if modeChanged || old.HistoryDuplicates <> options.HistoryDuplicates then rebuildIndex ()
            trim ()
            if modeChanged && options.HistoryMode = HistoryMode.File then load ())

    member _.Add(command: string) =
        let text = LineBuffer.NormalizeNewlines(command)
        lock gate (fun () ->
            let rule = policy.Rules.Classify(text, policy.HistoryMode)
            if rule <> HistoryDisposition.Skip && remember text && rule = HistoryDisposition.Disk then
                tryHistoryIO "append" (fun () ->
                    let directory = Path.GetDirectoryName(path)
                    if not (String.IsNullOrEmpty(directory)) then Directory.CreateDirectory(directory) |> ignore
                    File.AppendAllText(path, JsonSerializer.Serialize(text) + Environment.NewLine)))

    member _.RecallNewestFirst() =
        lock gate (fun () ->
            let items, seen = ResizeArray<string>(entries.Count), seenSet ()
            let mutable node = entries.Last
            while not (isNull node) do
                if isNull seen || seen.Add(node.Value) then items.Add(node.Value)
                node <- node.Previous
            items :> IReadOnlyList<string>)

    member _.CompletionPrefixes(text: string) =
        lock gate (fun () ->
            let matches = ResizeArray<string>(4)
            let mutable node, scanned = entries.Last, 0
            while not (isNull node) && scanned < 512 && matches.Count < 6 do
                let entry = node.Value
                if entry.Length > text.Length && entry.Length <= 4096 &&
                   entry.StartsWith(text, StringComparison.OrdinalIgnoreCase) && not (matches.Contains(entry)) then
                    matches.Add(entry)
                node <- node.Previous
                scanned <- scanned + 1
            matches)

    member _.Search(query: string, [<Optional; DefaultParameterValue(80)>] maxCount: int,
                    [<Optional>] excluded: IReadOnlySet<string>) =
        let prefix, substring, fuzzy = ResizeArray<string>(), ResizeArray<string>(), ResizeArray<string>()
        lock gate (fun () ->
            let seen = seenSet ()
            let mutable node = entries.Last
            while not (isNull node) && prefix.Count < maxCount do
                let item = node.Value
                let group =
                    if item.StartsWith(query, StringComparison.OrdinalIgnoreCase) then prefix
                    elif policy.HistoryMatch = HistoryMatch.Prefix || substring.Count = maxCount then null
                    elif item.Contains(query, StringComparison.OrdinalIgnoreCase) then substring
                    elif policy.HistoryMatch = HistoryMatch.Fuzzy && fuzzy.Count < maxCount && subsequence query item then fuzzy
                    else null
                if not (isNull group) && (isNull excluded || not (excluded.Contains(item))) &&
                   (isNull seen || seen.Add(item)) then group.Add(item)
                node <- node.Previous)
        for group in [substring; fuzzy] do
            if group.Count > 0 then prefix.AddRange(group.Take(maxCount - prefix.Count))
        prefix
