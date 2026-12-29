namespace SuperPwsh

open System
open System.Collections.Generic
open System.IO
open System.Linq
open System.Runtime.InteropServices
open System.Text.RegularExpressions

module internal ZigToolchain =
    let isVersion (version: string) =
        Regex.IsMatch(version, @"\A(?:master|[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)\z",
                      RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

    let isWrapperPath (tool: string) (path: string) =
        let wrapper = "any" + tool
        let directory = Path.GetDirectoryName(path)
        let folder =
            if String.Equals(Path.GetFileName(directory), "bin", StringComparison.OrdinalIgnoreCase) then
                Path.GetDirectoryName(directory)
            else directory
        let name = Path.GetFileName(folder)
        not (String.IsNullOrEmpty(name)) &&
            (name.Equals(wrapper, StringComparison.OrdinalIgnoreCase) ||
             name.Equals("." + wrapper, StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith(wrapper + "-", StringComparison.OrdinalIgnoreCase))

    // The standalone Windows download is also named zig.exe or zls.exe. Check its own
    // command strings once per PATH change, without executing it or loading a large compiler.
    let private isWrapperExecutable tool (file: string) =
        try
            let target = File.ResolveLinkTarget(file, true)
            let executable = if isNull target then file else target.FullName
            if isWrapperPath tool executable || Path.GetFileName(executable).Equals("any" + tool + ".exe", StringComparison.OrdinalIgnoreCase) then true
            else
                use stream = File.OpenRead(executable)
                if stream.Length = 0L || stream.Length > 8L * 1024L * 1024L then false
                else
                    let bytes = Array.zeroCreate<byte> (int stream.Length)
                    stream.ReadExactly(bytes)
                    bytes.AsSpan().IndexOf("ANYZIG_VERBOSE"B.AsSpan()) >= 0 &&
                    bytes.AsSpan().IndexOf("set-ad-hoc-version"B.AsSpan()) >= 0
        with
        // Inaccessible executables cannot be identified beyond their location.
        | :? IOException | :? UnauthorizedAccessException -> isWrapperPath tool file

    let resolve tool (path: string) =
        path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Seq.map (fun entry -> Path.Combine(entry.Trim('"'), tool + ".exe"))
        |> Seq.tryFind File.Exists
        |> Option.exists (isWrapperExecutable tool)

    let installedVersions directory =
        try
            Directory.EnumerateDirectories(directory)
            |> Seq.choose (fun folder ->
                let version = Path.GetFileName(folder)
                if version.Length <= 80 && isVersion version && version <> "master" &&
                   File.Exists(Path.Combine(folder, "zig.exe")) then Some version else None)
            |> Seq.truncate 128
            |> Seq.sortDescending
            |> Seq.toArray
        with
        // A missing or unreadable cache still allows explicit versions.
        | :? IOException | :? UnauthorizedAccessException -> [||]

[<NoComparison>]
type SpecInfo =
    { Name: string; Source: string; Enabled: bool }

    /// Keep positional deconstruction available to callers of GetSpecs.
    member spec.Deconstruct([<Out>] name: byref<string>, [<Out>] source: byref<string>, [<Out>] enabled: byref<bool>) =
        name <- spec.Name
        source <- spec.Source
        enabled <- spec.Enabled

[<Sealed>]
type internal SpecRegistry() =
    let custom = Dictionary<string, CliSpec>(StringComparer.OrdinalIgnoreCase)
    let selections = Dictionary<string, string * bool>()
    let wrappers = Dictionary<string, DateTime * CliSpec>()

    static member BuiltIns = SpecCatalog.builtIns.Value

    member _.Snapshot(options: EditorOptions) =
        let map = Dictionary<string, SpecCatalog.Entry>(StringComparer.OrdinalIgnoreCase)
        if options.SpecCompletion then
            let builtIns = SpecRegistry.BuiltIns
            let names = if options.BuiltInSpecs.Contains("*") then builtIns.Keys else options.BuiltInSpecs :> seq<_>
            for name in names do map.Add(name, SpecCatalog.index.Value[name])
            for tool in [| "zig"; "zls" |] do
                let name = "any" + tool
                if map.ContainsKey(name) && not (custom.ContainsKey(name)) then
                    let wrapper = lazy (lock wrappers (fun () ->
                        // Both wrappers select by the installed Zig version.
                        let directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "anyzig", "zig")
                        let stamp =
                            try Directory.GetLastWriteTimeUtc(directory)
                            with
                            | :? IOException | :? UnauthorizedAccessException -> DateTime.MinValue
                        let wrapper =
                            match wrappers.TryGetValue(name) with
                            | true, (previous, spec) when previous = stamp -> spec
                            | _ ->
                                let spec = SpecCatalog.versionSelector builtIns[tool] (ZigToolchain.installedVersions directory)
                                wrappers[name] <- stamp, spec
                                spec
                        wrapper))
                    map[name] <- { map[name] with Spec = wrapper }
                    if map.ContainsKey(tool) && not (custom.ContainsKey(tool)) then
                        let selectedSpec = lazy (lock selections (fun () ->
                            let path = Environment.GetEnvironmentVariable("PATH") |> Option.ofObj |> Option.defaultValue ""
                            let selected =
                                match selections.TryGetValue(tool) with
                                | true, (previous, selected) when previous = path -> selected
                                | _ ->
                                    let selected = ZigToolchain.resolve tool path
                                    selections[tool] <- path, selected
                                    selected
                            if selected then wrapper.Value else builtIns[tool]))
                        map[tool] <- { map[tool] with Spec = selectedSpec }
            for KeyValue(name, spec) in custom do
                map[name] <- { Aliases = spec.Aliases; Spec = lazy spec }
            for entry in map.Values.ToArray() do
                for alias in entry.Aliases do map.TryAdd(alias, entry) |> ignore
        SpecCatalog.view map

    member _.List(options: EditorOptions) =
        let comparer = StringComparer.OrdinalIgnoreCase
        SpecRegistry.BuiltIns.Keys.Concat(custom.Keys).Distinct(comparer).Order(comparer)
        |> Seq.map (fun name ->
            let session = custom.ContainsKey(name)
            { Name = name
              Source = if session then "Session" else "BuiltIn"
              Enabled = options.SpecCompletion && (session || options.BuiltInSpecs.Contains("*") ||
                                                     options.BuiltInSpecs.Contains(name, comparer)) })
        |> Seq.toArray

    member _.Register(json: string, force: bool, [<Optional>] messages: UiText) =
        let ui = if isNull messages then UiText.Auto else messages
        let spec = SpecCatalog.parse json ui
        let exists = custom.ContainsKey(spec.Name)
        if not force && (SpecRegistry.BuiltIns.ContainsKey(spec.Name) || exists) then
            raise (ArgumentException(ui.Format("SpecExists", spec.Name)))
        if not exists && custom.Count >= 256 then raise (ArgumentException(ui["SpecLimit"]))
        custom[spec.Name] <- spec

    member _.Remove(name: string, [<Optional>] messages: UiText) =
        if not (custom.Remove(name)) then
            let ui = if isNull messages then UiText.Auto else messages
            raise (ArgumentException(ui.Format("MissingSpec", name)))
