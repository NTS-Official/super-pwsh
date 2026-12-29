namespace SuperPwsh

open System
open System.Collections.Generic
open System.IO
open System.Management.Automation

/// Owned by one editor session. Only immutable prompt views reach the input thread.
[<AllowNullLiteral>]
type internal InstalledCommands() =
    let mutable cache = None
    let extensions (value: string) =
        Array.append [|".ps1"|] (value.Split(';', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries))
        |> Array.filter (fun ext -> ext.StartsWith('.') && ext.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)

    let scan (path: string) cwd (suffixes: string[]) =
        let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let visited = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let allowed = HashSet<string>(suffixes, StringComparer.OrdinalIgnoreCase)
        for entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) do
            try
                let directory = Path.GetFullPath(entry.Trim().Trim('"'), cwd)
                if visited.Add(directory) then
                    for file in Directory.EnumerateFiles(directory) do
                        if allowed.Contains(Path.GetExtension(file)) then
                            names.Add(Path.GetFileName(file)) |> ignore
                            names.Add(Path.GetFileNameWithoutExtension(file)) |> ignore
            with
            | :? IOException | :? UnauthorizedAccessException | :? ArgumentException | :? NotSupportedException ->
                () // Missing or inaccessible PATH entries cannot supply commands.
        names

    // The host loop can populate the same thread-safe Lazy while the prompt is drawn.
    member _.Warm() =
        match cache with
        | Some(_, files: Lazy<HashSet<string>>) -> files.Force() |> ignore
        | None -> ()

    member _.Clear() = cache <- None

    member _.Snapshot(host: EngineIntrinsics, cwd: string) =
        let env key = Environment.GetEnvironmentVariable(key) |> Option.ofObj |> Option.defaultValue ""
        let path, ext = env "PATH", env "PATHEXT"
        let suffixes = extensions ext
        let relative = path.Split(Path.PathSeparator) |> Array.exists (fun p -> not (Path.IsPathFullyQualified(p.Trim().Trim('"'))))
        let key = path, ext, (if relative then cwd else "")
        let files =
            match cache with
            | Some(previous, files) when previous = key -> files
            | _ ->
                let files = lazy (scan path cwd suffixes)
                cache <- Some(key, files)
                files
        // The runspace belongs to the host thread. Functions and aliases can change between prompts.
        let session = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        if not (isNull host) then
            let kinds = CommandTypes.Alias ||| CommandTypes.Function ||| CommandTypes.Filter ||| CommandTypes.Cmdlet ||| CommandTypes.Configuration
            for command in host.InvokeCommand.GetCommands("*", kinds, true) do
                session.Add(command.Name) |> ignore
        Func<string,bool>(fun name ->
            if name.IndexOfAny([|Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar; ':'|]) < 0 then session.Contains(name) || files.Value.Contains(name)
            else
                try
                    let file = Path.GetFullPath(name, cwd)
                    File.Exists(file) || (not (Path.HasExtension(file)) && suffixes |> Array.exists (fun ext -> File.Exists(file + ext)))
                with
                | :? ArgumentException | :? NotSupportedException | :? IOException -> false)
