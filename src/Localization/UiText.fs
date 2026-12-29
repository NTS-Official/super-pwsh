namespace SuperPwsh

open System
open System.Collections.Frozen
open System.Globalization
open System.IO
open System.Text.Json

[<Sealed; AllowNullLiteral>]
type UiText private (language: string, messages: FrozenDictionary<string, string>) =
    static let load locale = lazy (
        use resource = typeof<UiText>.Assembly.GetManifestResourceStream($"SuperPwsh.Locale.{locale}.json")
        if isNull resource then raise (InvalidDataException($"Missing embedded locale {locale}"))
        use document = JsonDocument.Parse(resource)
        let messages = document.RootElement.EnumerateObject().ToFrozenDictionary(
                           (fun p -> p.Name), (fun p -> p.Value.GetString()), StringComparer.Ordinal)
        UiText(locale, messages))

    static let english = load "en-US"
    static let chinese = load "zh-CN"

    member internal _.Language = language
    static member internal Auto =
        if CultureInfo.CurrentUICulture.TwoLetterISOLanguageName = "zh" then chinese.Value else english.Value

    static member internal For(language: string) =
        if String.Equals(language, "Auto", StringComparison.OrdinalIgnoreCase) then UiText.Auto
        elif String.Equals(language, "zh-CN", StringComparison.OrdinalIgnoreCase) then chinese.Value
        else english.Value

    /// Look up a module message. An unknown key throws KeyNotFoundException.
    member _.Item
        with get(key: string) = messages[key]

    member internal _.Format(key: string, [<ParamArray>] arguments: obj array) =
        String.Format(CultureInfo.InvariantCulture, messages[key], arguments)
