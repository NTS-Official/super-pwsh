namespace SuperPwsh

open System
open System.Collections.Frozen
open System.Globalization
open System.IO
open System.Text.Json

[<Sealed; AllowNullLiteral>]
type UiText private (language: string, messages: FrozenDictionary<string, string>) =
    static let catalogs =
        use resource = typeof<UiText>.Assembly.GetManifestResourceStream("SuperPwsh.Localization.json")
        if isNull resource then raise (InvalidDataException("Missing embedded SuperPwsh.Localization.json"))
        use document = JsonDocument.Parse(resource)
        document.RootElement.EnumerateObject().ToFrozenDictionary(
            (fun catalog -> catalog.Name),
            (fun catalog ->
                let messages = catalog.Value.EnumerateObject().ToFrozenDictionary(
                                   (fun p -> p.Name), (fun p -> p.Value.GetString()), StringComparer.Ordinal)
                UiText(catalog.Name, messages)),
            StringComparer.OrdinalIgnoreCase)

    member internal _.Language = language
    static member internal Auto =
        catalogs[if CultureInfo.CurrentUICulture.TwoLetterISOLanguageName = "zh" then "zh-CN" else "en-US"]

    static member internal For(language: string) =
        if String.Equals(language, "Auto", StringComparison.OrdinalIgnoreCase) then UiText.Auto
        else
            match catalogs.TryGetValue(language) with
            | true, catalog -> catalog
            | _ -> catalogs["en-US"]

    /// Look up a module message. An unknown key throws KeyNotFoundException.
    member _.Item
        with get(key: string) = messages[key]

    member internal _.Format(key: string, [<ParamArray>] arguments: obj array) =
        String.Format(CultureInfo.InvariantCulture, messages[key], arguments)
