namespace SuperPwsh

open System
open System.Collections.Generic
open System.Linq
open System.Management.Automation
open System.Management.Automation.Language
open System.Runtime.InteropServices

type private CliScope(root: CliSpec) =
    static let pythonTools = HashSet<string>([|"pip"; "pipx"; "pytest"; "uvicorn"; "flask"; "fastapi"; "twine"|], StringComparer.Ordinal)
    static let zigTools =
        dict [ "cc", "clang"; "c++", "clang"; "ar", "llvm-ar"; "ranlib", "llvm-ranlib"
               "lib", "llvm-lib"; "dlltool", "llvm-dlltool"; "rc", "llvm-rc"
               "objdump", "llvm-objdump"; "objcopy", "llvm-objcopy" ]
    static let lldFlavors =
        dict [ "gnu", "ld.lld"; "darwin", "ld64.lld"; "link", "lld-link"; "wasm", "wasm-ld" ]
    let used, excluded = HashSet<CliOption>(), HashSet<CliOption>()
    let mutable spec = root
    let mutable node = root :> CliNode
    let mutable pending: CliFlag = null
    let mutable position, ended = 0, false

    member _.Spec = spec
    member _.Node = node
    member _.Pending = pending
    member _.PositionalIndex = position
    member _.EndOfOptions = ended
    member _.RecognizesOptions = not ended && not (node.StopAtPositional && position > 0)
    member _.Positional =
        if position < node.Positionals.Length then node.Positionals[position]
        elif node.Positionals.Length > 0 && (Array.last node.Positionals).Repeatable then Array.last node.Positionals
        else null

    member _.IsBuiltIn =
        match SpecCatalog.index.Value.TryGetValue(spec.Name) with
        | true, original -> original.Spec.IsValueCreated && spec = original.Spec.Value
        | _ -> false

    member _.ParseFlag(word: string) =
        // Check exact flags and delimiters before shorter prefixes such as /I and -o.
        let joined () =
            match node.JoinedOptions |> Array.tryFind (fun flag -> word.StartsWith(flag.Spelling, spec.Comparison)) with
            | Some flag -> struct (flag, flag.Spelling.Length)
            | None -> struct (null, -1)
        let rec find start =
            let index = word.IndexOfAny([|'='; ':'|], start)
            if index < 0 then joined ()
            else
                let delimiter = word[index]
                match node.Flags.TryGetValue(word.Substring(0, index)) with
                | true, flag when flag.Option.TakesValue &&
                                  (if flag.AttachedOnly then flag.Spelling.EndsWith(delimiter)
                                   elif delimiter = ':' then flag.Spelling[0] = '/'
                                   else flag.Spelling[0] = '-') -> struct (flag, index + 1)
                | _ -> find (index + 1)
        match node.Flags.TryGetValue(word) with
        | true, flag -> struct (flag, -1)
        | _ when word.Length < 2 -> struct (null, -1)
        | _ -> find 1

    member _.LooksLikeOption(word: string) =
        word.StartsWith('-') || (node.SlashOptions && word.StartsWith('/') && word.AsSpan(1).IndexOfAny('/', '\\') < 0)

    member _.OfferFlag(flag: CliFlag) =
        let option = flag.Option
        (option.Repeatable || not (used.Contains(option))) && not (excluded.Contains(option)) &&
        not (option.Excludes |> Array.exists (fun key ->
            match node.Flags.TryGetValue(CliOption.Key(key)) with
            | true, other -> used.Contains(other.Option)
            | _ -> false))

    member this.Accept(word: string, specs: IReadOnlyDictionary<string, CliSpec>) =
        let mutable child = null
        let enter (target: CliSpec) =
            spec <- target
            node <- target
            position <- 0
            used.Clear()
            excluded.Clear()
            true
        let forward name =
            match specs.TryGetValue(name) with
            | true, target -> enter target
            | _ -> false
        if not (isNull pending) then
            let spelling = pending.Spelling
            pending <- null
            match spec.Name, spelling with
            | "python", "-m" when this.IsBuiltIn -> pythonTools.Contains(word) && forward word
            | "lld", "-flavor" when this.IsBuiltIn ->
                match lldFlavors.TryGetValue(word) with
                | true, driver -> forward driver
                | _ -> false
            | _ -> true
        elif this.RecognizesOptions && word = "--" then
            ended <- true
            true
        elif this.RecognizesOptions && position = 0 && node.Children.TryGetValue(word, &child) then
            let mutable tool = null
            if node = spec && zigTools.TryGetValue(word, &tool) &&
               (not (isNull spec.VersionTarget) || (spec.Name = "zig" && this.IsBuiltIn)) then forward tool
            else
                node <- child
                true
        elif not ended && position = 0 && node = spec && not (isNull spec.VersionTarget) && ZigToolchain.isVersion word &&
             (word <> "master" || spec.VersionTarget.Name = "zig") then
            enter spec.VersionTarget
        else
            let struct (flag, valueStart) = if this.RecognizesOptions then this.ParseFlag(word) else struct (null, -1)
            if not (isNull flag) && flag.Option.Name = "/link" && this.IsBuiltIn then
                match spec.Name with
                | "cl" | "ml" | "ml64" -> forward "link"
                | "clang-cl" -> forward "lld-link"
                | _ -> false
            elif not (isNull flag) then
                used.Add(flag.Option) |> ignore
                for exclusion in flag.Option.Excludes do
                    match node.Flags.TryGetValue(CliOption.Key(exclusion)) with
                    | true, other -> excluded.Add(other.Option) |> ignore
                    | _ -> ()
                if flag.Option.TakesValue && ((not flag.AttachedOnly && valueStart < 0) ||
                                              (flag.SeparateValue && valueStart = word.Length)) then pending <- flag
                true
            elif this.RecognizesOptions && this.LooksLikeOption(word) then false
            elif not ended && node.Children.Count > 0 && isNull node.Argument && isNull this.Positional then false
            else
                position <- position + 1
                true

module internal SpecCompletion =
    let private commandAtCursor (request: CompletionRequest) =
        let ast, tokens, _ = Parser.ParseInput(request.Text)
        let cursor = request.Cursor
        let mutable result: CommandAst = null
        if not (tokens |> Array.exists (fun token ->
            token.Kind = TokenKind.Comment && token.Extent.StartOffset <= cursor && cursor <= token.Extent.EndOffset)) then
            for candidate in ast.FindAll((fun node -> node :? CommandAst), true) do
                let command = candidate :?> CommandAst
                let start, finish = command.Extent.StartOffset, command.Extent.EndOffset
                if start <= cursor && (finish >= cursor || not (request.Text.AsSpan(finish, cursor - finish).ContainsAnyExcept(' ', '\t'))) &&
                   (isNull result || start > result.Extent.StartOffset) then result <- command
        if isNull result || result.Redirections.Count > 0 || result.CommandElements.Count = 0 then null else result

    let private literalPrefix (raw: string) caret =
        if raw.Length = 0 || (raw[0] <> '\'' && raw[0] <> '"') then
            if raw.IndexOfAny([|'\''; '"'; char 96; '$'|]) < 0 then Some(raw.Substring(0, caret), false) else None
        else
            let quote = raw[0]
            let finish = if raw.Length > 1 && raw.EndsWith(quote) then raw.Length - 1 else raw.Length
            let prefix = raw.Substring(1, Math.Clamp(caret, 1, finish) - 1)
            if quote = '\'' then Some(prefix.Replace("''", "'"), true)
            elif raw.Contains('$') || raw.Contains(char 96) then None
            else Some(prefix, true)

    let private completeSlot (scope: CliScope) (items: ResizeArray<CompletionItem>) (ui: UiText)
                             (raw: string) offset caret =
        let pending = if isNull scope.Pending then null else scope.Pending.Option
        let struct (attached, valueStart) =
            if scope.RecognizesOptions && isNull pending then scope.ParseFlag(raw) else struct (null, -1)
        let slot =
            if valueStart < 0 then Some(raw, offset, caret, pending, '\000')
            elif attached.Spelling.Length = valueStart && attached.Option.Joined &&
                 (caret < valueStart || scope.Node.EffectiveOptions |> Array.exists (fun flag -> flag.Spelling.StartsWith(raw, scope.Spec.Comparison))) then
                Some(raw, offset, caret, pending, '\000')
            elif caret < valueStart then Some(raw.Substring(0, valueStart), offset, caret, pending, raw[valueStart - 1])
            elif isNull attached || not attached.Option.TakesValue then None
            else Some(raw.Substring(valueStart), offset + valueStart, caret - valueStart, attached.Option, '\000')
        match slot with
        | None -> Native
        | Some(word, start, cursor, value, suffix) ->
            let range = { Start = start; Length = word.Length }
            let source = if suffix = '\000' then word else word.Substring(0, word.Length - 1)
            match literalPrefix source cursor with
            | None -> Native
            | Some(prefix, quoted) ->
                let offer (name: string) (description: CliDescription) kind =
                    if items.Count < 64 && name.StartsWith(prefix, scope.Spec.Comparison) then
                        let isFlag = kind = CompletionResultType.ParameterName
                        let literal c = Char.IsAsciiLetterOrDigit(c) || "_.-/\\:+".Contains(c)
                        let text =
                            if not quoted && (isFlag || Seq.forall literal name) then name
                            else "'" + CodeGeneration.EscapeSingleQuotedStringContent(name) + "'"
                        let insertion =
                            if isFlag && suffix <> '\000' && not (text.EndsWith(suffix)) then text + string suffix else text
                        if insertion <> word || cursor < word.Length then
                            items.Add(CompletionItem(insertion, name, description.Describe(ui), kind, Nullable range))
                let choices (slot: CliValue) =
                    for choice in slot.Choices do offer choice slot CompletionResultType.ParameterValue
                    Suppress
                if not (isNull value) then
                    if value.Choices.Length > 0 then choices value
                    elif value.Value = "path" then NativePathHint.Lookup(prefix, range)
                    else Native
                else
                    if scope.RecognizesOptions then
                        if scope.PositionalIndex = 0 && suffix = '\000' then
                            for child in scope.Node.Subcommands do
                                for name in child.Aliases.Prepend(child.Name) do
                                    offer name child CompletionResultType.ParameterValue
                        for flag in scope.Node.EffectiveOptions do
                            if items.Count < 64 && flag.Spelling.StartsWith(prefix, scope.Spec.Comparison) &&
                               scope.OfferFlag(flag) && (suffix = '\000' || (flag.Option.TakesValue &&
                                   (not flag.AttachedOnly || flag.Spelling.EndsWith(suffix)))) then
                                offer flag.Spelling flag.Option CompletionResultType.ParameterName
                    let positional = scope.Positional
                    let argument = if isNull positional || isNull positional.Value then scope.Node.Argument else positional.Value
                    if scope.RecognizesOptions && scope.LooksLikeOption(prefix) then Native
                    elif not (isNull positional) && positional.Choices.Length > 0 then choices positional
                    elif argument <> "path" then Native
                    elif not scope.Node.ShowPathsOnEmpty && not scope.EndOfOptions &&
                         scope.PositionalIndex = 0 && word.Length = 0 then Suppress
                    else NativePathHint.Lookup(prefix, range)

    let private arguments (scope: CliScope) specs (command: CommandAst) cursor =
        let rec consume index =
            if index = command.CommandElements.Count || command.CommandElements[index].Extent.StartOffset > cursor then
                Some("", cursor)
            else
                let element = command.CommandElements[index]
                let extent = element.Extent
                let literal =
                    match element with
                    | :? ConstantExpressionAst -> true
                    | :? CommandParameterAst as parameter -> isNull parameter.Argument || parameter.Argument :? ConstantExpressionAst
                    | _ -> false
                if not literal || extent.Text.Contains(char 96) || extent.Text = "--%" then None
                elif cursor <= extent.EndOffset then Some(extent.Text, extent.StartOffset)
                else
                    let word = match element with :? StringConstantExpressionAst as s -> s.Value | _ -> extent.Text
                    if scope.Accept(word, specs) then consume (index + 1) else None
        consume 1

    let add (specs: IReadOnlyDictionary<string, CliSpec>) (request: CompletionRequest) (items: ResizeArray<CompletionItem>) ui (available: string -> bool) =
        let cursor = request.Cursor
        let command = if specs.Count = 0 || cursor <= 0 || cursor > request.Text.Length then null else commandAtCursor request
        let name = if isNull command then null else command.GetCommandName()
        if isNull name then Native
        else
            let head = command.CommandElements[0].Extent
            if cursor <= head.EndOffset then
                let prefix = request.Text.Substring(head.StartOffset, cursor - head.StartOffset)
                let range = { Start = head.StartOffset; Length = head.EndOffset - head.StartOffset }
                for key in specs.Keys do
                    if items.Count < 64 && prefix.Length > 0 &&
                       (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        (key + ".exe").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) &&
                       (available key || available (key + ".exe")) then
                        let spec = specs[key]
                        let label = if spec.ExecutableOnly then key + ".exe" else key
                        if label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && label <> head.Text && available label then
                            items.Add(CompletionItem(label, label, spec.Describe(ui), CompletionResultType.Command, Nullable range))
                Native
            else
                let leaf = name.Substring(name.LastIndexOfAny([|'\\'; '/'|]) + 1)
                let executable = leaf.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                let tool =
                    if executable then leaf.Substring(0, leaf.Length - 4)
                    elif specs.ContainsKey(leaf) then leaf
                    else IO.Path.GetFileNameWithoutExtension(leaf)
                let found =
                    if specs.ContainsKey(tool) && available name then specs.TryGetValue(tool)
                    else false, null
                match found with
                | true, root when not root.ExecutableOnly || executable ->
                    let root =
                        let key = tool.ToLowerInvariant()
                        if name = leaf || (key <> "zig" && key <> "zls") then root
                        else
                            match specs.TryGetValue("any" + key) with
                            | true, wrapper when not (isNull wrapper.VersionTarget) && (root = wrapper || root = wrapper.VersionTarget) ->
                                if ZigToolchain.isWrapperPath key name then wrapper else wrapper.VersionTarget
                            | _ -> root
                    let scope = CliScope(root)
                    match arguments scope specs command cursor with
                    | Some(raw, offset) ->
                        // Only the current argument is forwarded. Subsequent flags still belong to the driver.
                        let target, skip =
                            if not scope.IsBuiltIn || not scope.RecognizesOptions then "", 0
                            elif not (isNull scope.Pending) && scope.Pending.Spelling = "-Xlinker" then
                                match scope.Spec.Name with
                                | "gcc" | "g++" | "gfortran" -> "ld", 0
                                | "clang" when raw.StartsWith('/') -> "lld-link", 0
                                | "clang" -> "ld.lld", 0
                                | _ -> "", 0
                            elif scope.Spec.Name = "clang-cl" && isNull scope.Pending &&
                                 (raw.StartsWith("/clang:", StringComparison.Ordinal) || raw.StartsWith("-clang:", StringComparison.Ordinal)) then
                                "clang", 7
                            else "", 0
                        match specs.TryGetValue(target) with
                        | true, nested when cursor >= offset + skip ->
                            completeSlot (CliScope(nested)) items ui (raw.Substring(skip)) (offset + skip) (cursor - offset - skip)
                        | _ -> completeSlot scope items ui raw offset (cursor - offset)
                    | None -> Native
                | _ -> Native

// Bare names use the shared prompt index. Explicit paths are checked literally.
[<Sealed; AllowNullLiteral>]
type internal FastCompletion(history: HistoryStore, options: EditorOptions, [<Optional>] specs: IReadOnlyDictionary<string, CliSpec>,
                             [<Optional>] available: Func<string,bool>) =
    let allowed name = not options.OnlyInstalledCommands || isNull available || available.Invoke(name)
    member _.Complete(request: CompletionRequest, [<Out>] pathHint: byref<NativePathHint>) =
        let items = ResizeArray<CompletionItem>()
        let snap = CompletionSnapshot(request.Revision, request.Text, request.Cursor, request.Cursor, 0, items)
        pathHint <- Native
        if request.Text.Length > 4096 || String.IsNullOrWhiteSpace(request.Text) then snap
        else
            if options.SpecCompletion && not (isNull specs) then
                pathHint <- SpecCompletion.add specs request items options.Ui allowed
            if not options.HistoryCompletion || request.Cursor <> request.Text.Length then snap
            else
                let matches = history.CompletionPrefixes(request.Text)
                if matches.Count = 0 then snap
                else
                    let range = Nullable { Start = 0; Length = request.Cursor }
                    let older = matches.ConvertAll(fun line -> CompletionItem(line, line, options.Ui["History"], CompletionResultType.History, range))
                    snap.Append(snap.WithItems(older), options.AutoAppendDirectorySeparator)
