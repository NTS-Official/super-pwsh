namespace SuperPwsh

open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Text.Json
open System.Text.Json.Serialization

[<AbstractClass; AllowNullLiteral>]
type internal CliDescription() =
    [<JsonInclude>]
    member val Description = "" with get, set
    [<JsonInclude>]
    member val Descriptions = Dictionary<string, string>() with get, set

    member internal this.Describe(ui: UiText) =
        let localized = this.Descriptions.GetValueOrDefault(ui.Language)
        if not (String.IsNullOrWhiteSpace(localized)) then localized
        else
            let english = this.Descriptions.GetValueOrDefault("en-US")
            if String.IsNullOrWhiteSpace(english) then this.Description else english

[<AllowNullLiteral>]
type internal CliValue() =
    inherit CliDescription()
    [<JsonInclude>]
    member val Value: string = null with get, set
    [<JsonInclude>]
    member val Choices: string[] = [||] with get, set
    member internal this.TakesValue = not (isNull this.Value) || this.Choices.Length > 0

[<Sealed; AllowNullLiteral>]
type internal CliPositional() =
    inherit CliValue()
    [<JsonInclude>]
    member val Repeatable = false with get, set

[<Sealed; AllowNullLiteral>]
type internal CliOption() =
    inherit CliValue()
    [<JsonRequired; JsonInclude>]
    member val Name: string = null with get, set
    [<JsonInclude>]
    member val Aliases: string[] = [||] with get, set
    [<JsonInclude>]
    member val Joined = false with get, set
    [<JsonInclude>]
    member val Global = false with get, set
    [<JsonInclude>]
    member val Repeatable = true with get, set
    [<JsonInclude>]
    member val Excludes: string[] = [||] with get, set
    member internal this.Spellings = this.Aliases.Prepend(this.Name)
    static member Key(spelling: string) = spelling.TrimEnd('=', ':')

[<Sealed; AllowNullLiteral>]
type internal CliFlag(spelling: string, option: CliOption) =
    member _.Spelling = spelling
    member _.Option = option
    member _.AttachedOnly = spelling.EndsWith('=') || spelling.EndsWith(':')
    member _.SeparateValue = spelling.EndsWith('=') && Char.IsAsciiLetterOrDigit(spelling[0])

[<AllowNullLiteral>]
type internal CliNode() =
    inherit CliDescription()
    [<JsonRequired; JsonInclude>]
    member val Name: string = null with get, set
    [<JsonInclude>]
    member val Aliases: string[] = [||] with get, set
    [<JsonInclude>]
    member val Argument: string = null with get, set
    [<JsonInclude>]
    member val ShowPathsOnEmpty = true with get, set
    [<JsonInclude>]
    member val StopAtPositional = false with get, set
    [<JsonInclude>]
    member val Positionals: CliPositional[] = [||] with get, set
    [<JsonInclude>]
    member val Subcommands: CliNode[] = [||] with get, set
    [<JsonInclude>]
    member val Options: CliOption[] = [||] with get, set
    member val internal Children: Dictionary<string, CliNode> = null with get, set
    member val internal Flags: Dictionary<string, CliFlag> = null with get, set
    member val internal EffectiveOptions: CliFlag[] = [||] with get, set
    member val internal JoinedOptions: CliFlag[] = [||] with get, set
    member val internal SlashOptions = false with get, set

[<Sealed; AllowNullLiteral>]
type internal CliSpec() =
    inherit CliNode()
    [<JsonRequired; JsonInclude>]
    member val Version = 0 with get, set
    [<JsonInclude>]
    member val IgnoreCase = false with get, set
    [<JsonInclude>]
    member val ExecutableOnly = false with get, set
    member val internal VersionTarget: CliSpec = null with get, set
    member internal this.Comparison = if this.IgnoreCase then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

module internal SpecCatalog =
    let private jsonOptions =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                              UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                              AllowDuplicateProperties = false, MaxDepth = 32)

    let word (s: string) =
        not (String.IsNullOrEmpty(s)) && s.Length <= 80 && Char.IsAsciiLetterOrDigit(s[0]) &&
        s |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit(c) || c = '-' || c = '_' || c = '.' || c = '+')

    let private commandWord (s: string) =
        word s || (not (isNull s) && s.StartsWith('/') && word (s.Substring(1)))

    let private printable (s: string) = not (isNull s) && s.Length <= 256 && not (Seq.exists Char.IsControl s)

    let private validDescription (item: CliDescription) =
        printable item.Description && not (isNull item.Descriptions) &&
        item.Descriptions |> Seq.forall (fun pair -> word pair.Key && printable pair.Value)

    let private optionSpelling (spelling: string) =
        if isNull spelling || spelling.Length < 2 then false
        else
            let name = CliOption.Key(spelling)
            if spelling.Length - name.Length > 1 then false
            elif spelling[0] <> '-' && spelling[0] <> '/' then spelling.EndsWith('=') && word name
            else
                let stem = name.Substring(if name.StartsWith("--", StringComparison.Ordinal) then 2 else 1)
                stem = "?" || stem = "###" || (stem.Length <= 80 && Array.forall word (stem.Split(':')))

    let private deserialize (json: string) (ui: UiText) =
        if json.Length > 262144 then raise (ArgumentException(ui["SpecSize"]))
        let spec =
            try JsonSerializer.Deserialize<CliSpec>(json, jsonOptions)
            with :? JsonException as error ->
                raise (ArgumentException(ui.Format("SpecJson", (if isNull error.Path then "$" else error.Path)), error))
        if isNull spec then raise (ArgumentException(ui["SpecObject"]))
        if spec.Version <> 1 then raise (ArgumentException(ui["SpecVersion"]))
        spec

    let private validate (spec: CliSpec) (ui: UiText) =
        let mutable budget = 4096
        let comparer = if spec.IgnoreCase then StringComparer.OrdinalIgnoreCase else StringComparer.Ordinal
        let validValue (value: CliValue) =
            if isNull value || not (validDescription value) || isNull value.Choices ||
               (not (isNull value.Value) && (value.Choices.Length > 0 || not (Array.contains value.Value [|"text"; "native"; "path"|]))) then false
            else
                budget <- budget - 1 - value.Choices.Length
                budget >= 0 && value.Choices.Distinct(comparer).Count() = value.Choices.Length &&
                Array.forall (fun v -> printable v && v.Length > 0) value.Choices

        let rec visit (node: CliNode) depth (inherited: CliFlag[]) =
            let validName = if depth = 0 then word else commandWord
            budget <- budget - 1
            if budget < 0 || depth > 8 || isNull node || not (validName node.Name && validDescription node) ||
               (not (isNull node.Argument) && node.Argument <> "native" && node.Argument <> "path") ||
               isNull node.Options || isNull node.Subcommands || isNull node.Positionals ||
               isNull node.Aliases || not (Array.forall validName node.Aliases) then
                raise (ArgumentException(ui["InvalidNode"]))
            let invalid key = raise (ArgumentException(ui.Format(key, node.Name)))
            budget <- budget - node.Aliases.Length
            if budget < 0 || node.Aliases.Prepend(node.Name).Distinct(comparer).Count() <> node.Aliases.Length + 1 then
                invalid "InvalidAliases"
            if not node.ShowPathsOnEmpty && node.Argument <> "path" &&
               (node.Positionals.Length = 0 || isNull node.Positionals[0] || node.Positionals[0].Value <> "path") then
                invalid "PathRequired"
            for index in 0 .. node.Positionals.Length - 1 do
                let positional = node.Positionals[index]
                if not (validValue positional) || not positional.TakesValue ||
                   (positional.Repeatable && index <> node.Positionals.Length - 1) then invalid "InvalidPositional"

            let flags = Dictionary<string, CliFlag>(comparer)
            let effective = ResizeArray<CliFlag>()
            for option in node.Options do
                if not (validValue option) || isNull option.Aliases || isNull option.Excludes then invalid "InvalidOption"
                budget <- budget - option.Aliases.Length - option.Excludes.Length
                if budget < 0 || not (Array.forall optionSpelling option.Excludes) then invalid "InvalidExclusions"
                for spelling in option.Spellings do
                    if not (optionSpelling spelling) then
                        raise (ArgumentException(ui.Format("InvalidSpelling", node.Name, spelling)))
                    let flag = CliFlag(spelling, option)
                    if option.Joined && not option.TakesValue then invalid "InvalidOption"
                    if (flag.AttachedOnly && not option.TakesValue) || not (flags.TryAdd(CliOption.Key(spelling), flag)) then
                        raise (ArgumentException(ui.Format("DuplicateFlag", node.Name, spelling)))
                    effective.Add(flag)
            for flag in inherited do
                if flags.TryAdd(CliOption.Key(flag.Spelling), flag) then effective.Add(flag)
            for option in node.Options do
                for excluded in option.Excludes do
                    match flags.TryGetValue(CliOption.Key(excluded)) with
                    | true, other when other.Option <> option -> ()
                    | _ -> invalid "UnknownExclusion"
            node.Flags <- flags
            node.EffectiveOptions <- effective.ToArray()
            node.JoinedOptions <-
                node.EffectiveOptions
                |> Array.filter (fun flag ->
                    flag.Option.Joined && not flag.AttachedOnly &&
                    (flag.Spelling = flag.Option.Name || not (flag.Spelling.StartsWith("--", StringComparison.Ordinal))))
                |> Array.sortByDescending (fun flag -> flag.Spelling.Length)
            node.SlashOptions <- effective |> Seq.exists (fun flag -> flag.Spelling[0] = '/')
            node.Children <- Dictionary(comparer)
            let globals = node.EffectiveOptions |> Array.filter (fun flag -> flag.Option.Global)
            for child in node.Subcommands do
                visit child (depth + 1) globals
                for alias in child.Aliases.Prepend(child.Name) do
                    if not (node.Children.TryAdd(alias, child)) then
                        raise (ArgumentException(ui.Format("DuplicateCommand", alias)))
        visit spec 0 [||]
        spec

    let parse json ui = validate (deserialize json ui) ui

    let private readBuiltIn name =
        use reader = new StreamReader(typeof<CliSpec>.Assembly.GetManifestResourceStream(name))
        deserialize (reader.ReadToEnd()) (UiText.For("en-US"))

    let versionSelector (tool: CliSpec) (versions: string[]) =
        let spec = readBuiltIn $"SuperPwsh.Specs.any{tool.Name}.json"
        let command = spec.Subcommands |> Array.find (fun node -> node.Name = "any")
        let adHoc = command.Subcommands |> Array.find (fun node -> node.Name = "set-ad-hoc-version")
        // Only an explicit Zig invocation accepts master. Both wrappers save a concrete Zig version.
        if versions.Length > 0 then
            for node in [|spec :> CliNode; adHoc|] do
                node.Positionals[0].Value <- null
                node.Positionals[0].Choices <- Array.append node.Positionals[0].Choices versions
        let wrapper = validate spec (UiText.For("en-US"))
        wrapper.VersionTarget <- tool
        wrapper.Subcommands <- Array.append wrapper.Subcommands tool.Subcommands
        for KeyValue(name, child) in tool.Children do wrapper.Children.Add(name, child)
        wrapper.Options <- tool.Options
        wrapper.EffectiveOptions <- tool.EffectiveOptions
        wrapper.Flags <- tool.Flags
        wrapper.JoinedOptions <- tool.JoinedOptions
        wrapper.SlashOptions <- tool.SlashOptions
        wrapper

    // Enumeration of keys must never materialize values, even for a wildcard prompt.
    type Entry = { Aliases: string[]; Spec: Lazy<CliSpec> }

    let view (entries: Dictionary<string, Entry>) =
        let pairs () = entries |> Seq.map (fun pair -> KeyValuePair(pair.Key, pair.Value.Spec.Value))
        { new IReadOnlyDictionary<string, CliSpec> with
            member _.Count = entries.Count
            member _.Keys = entries.Keys
            member _.Values = entries.Values |> Seq.map (fun entry -> entry.Spec.Value)
            member _.ContainsKey name = entries.ContainsKey(name)
            member _.Item with get name = entries[name].Spec.Value
            member _.TryGetValue(name, value) =
                match entries.TryGetValue(name) with
                | true, entry -> value <- entry.Spec.Value; true
                | _ -> value <- null; false
            member _.GetEnumerator() = (pairs ()).GetEnumerator()
          interface System.Collections.IEnumerable with
            member _.GetEnumerator() = (pairs () :> System.Collections.IEnumerable).GetEnumerator() }

    let index = lazy (StartupProfile.measure "index" (fun () ->
        let entries = Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase)
        use reader = new StreamReader(typeof<CliSpec>.Assembly.GetManifestResourceStream("SuperPwsh.SpecIndex.tsv"))
        while not reader.EndOfStream do
            let fields = reader.ReadLine().Split('\t')
            let resource = fields[1]
            let spec = lazy (validate (readBuiltIn resource) (UiText.For("en-US")))
            entries.Add(fields[0], { Aliases = fields[2..]; Spec = spec })
        entries))

    let builtIns = lazy (view index.Value)
