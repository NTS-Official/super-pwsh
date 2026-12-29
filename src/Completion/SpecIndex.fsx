open System
open System.IO
open System.Text.Json
open System.Collections.Generic

let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
let rows =
    Directory.GetFiles("src/Resources/spec", "*.json")
    |> Array.sort
    |> Array.map (fun file ->
        use doc = JsonDocument.Parse(File.ReadAllBytes file, JsonDocumentOptions(AllowDuplicateProperties = false))
        let root = doc.RootElement
        let name = root.GetProperty("name").GetString()
        if not (names.Add(name)) then failwith $"Duplicate command in {file}"
        let fields = [
            name
            "SuperPwsh.Specs." + Path.GetFileName(file)
            match root.TryGetProperty("aliases") with
            | true, aliases -> for alias in aliases.EnumerateArray() do alias.GetString()
            | _ -> () ]
        for field in fields do
            if String.IsNullOrWhiteSpace(field) || field.IndexOfAny([|'\t'; '\r'; '\n'|]) >= 0 then
                failwith $"Invalid index field in {file}"
        String.Join("\t", fields))

File.WriteAllLines(fsi.CommandLineArgs[1], rows)
