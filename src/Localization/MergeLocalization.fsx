open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

let catalogDirectory, outputPath = fsi.CommandLineArgs[1], fsi.CommandLineArgs[2]

let readCatalog locale =
    let path = Path.Combine(catalogDirectory, locale + ".json")
    use doc = JsonDocument.Parse(File.ReadAllText path, JsonDocumentOptions(AllowDuplicateProperties = false))
    doc.RootElement.EnumerateObject()
    |> Seq.map (fun property ->
        let value = property.Value.GetString()
        if String.IsNullOrWhiteSpace value || Seq.exists Char.IsControl value then
            failwithf "%s has an invalid message for %s" path property.Name
        property.Name, value)
    |> Map.ofSeq

// A translation may reorder arguments, but must preserve every placeholder.
let placeholders (value: string) =
    CompositeFormat.Parse value |> ignore
    Regex.Matches(value, @"\{(\d+)\}")
    |> Seq.map (fun entry -> entry.Groups[1].Value)
    |> Seq.sort
    |> Seq.toList

let catalogs = [ "en-US"; "zh-CN" ] |> Seq.map (fun locale -> locale, readCatalog locale) |> Map.ofSeq
let english = catalogs["en-US"]
for KeyValue(locale, messages) in catalogs do
    for key in Set.union (set english.Keys) (set messages.Keys) do
        match english.TryFind key, messages.TryFind key with
        | Some original, Some translated when placeholders original = placeholders translated -> ()
        | _ -> failwithf "Missing key or inconsistent placeholders for %s in %s" key locale

File.WriteAllText(outputPath, JsonSerializer.Serialize catalogs)
