namespace SuperPwsh

open System
open System.Collections.Generic
open System.Globalization

[<Sealed>]
type internal Palette private (colors: Dictionary<string, string>, candidateCommand: string) =
    static let defaults = Palette(Theme.CatppuccinMocha, Dictionary(StringComparer.OrdinalIgnoreCase), UiText.Auto)
    member _.CandidateCommand = candidateCommand
    member _.Item with get(name: string) = colors[name]

    static member private Rgb(hex: string, role: string, ui: UiText) =
        let mutable number = 0
        if isNull hex || hex.Length <> 7 || hex[0] <> '#' || not (Int32.TryParse(hex.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, &number)) then
            raise (ArgumentException(ui["InvalidColor"]))
        let foreground = if String.Equals(role, "SelectionBackground", StringComparison.OrdinalIgnoreCase) then 48 else 38
        $"\x1b[{foreground};2;{number >>> 16};{(number >>> 8) &&& 255};{number &&& 255}m"

    new(theme: Theme, overrides: Dictionary<string, string>, ui: UiText) =
        let names = [| "Text"; "Subtext"; "Muted"; "Rule"; "Command"; "String"; "Parameter"; "Keyword"; "SelectionText"; "SelectionBackground"; "Operator"; "Error"; "ValidCommand"; "InvalidCommand"; "Prediction"; "DiagnosticWarning"; "DiagnosticInfo"; "Tooltip"; "Signature" |]
        let values =
            if theme = Theme.TokyoNight then
                [| "#c0caf5"; "#a9b1d6"; "#737aa2"; "#565f89"; "#7aa2f7"; "#9ece6a"; "#ff9e64"; "#bb9af7"; "#c0caf5"; "#33467c"; "#7dcfff"; "#f7768e"; "#9ece6a"; "#f7768e"; "#737aa2"; "#e0af68"; "#7dcfff"; "#a9b1d6"; "#7dcfff" |]
            else
                [| "#cdd6f4"; "#a6adc8"; "#6c7086"; "#585b70"; "#89b4fa"; "#a6e3a1"; "#fab387"; "#cba6f7"; "#b4befe"; "#48465a"; "#89dceb"; "#f38ba8"; "#a6e3a1"; "#f38ba8"; "#6c7086"; "#f9e2af"; "#89dceb"; "#a6adc8"; "#89dceb" |]
        let ansi = [| 39; 37; 90; 90; 94; 92; 93; 95; 97; 44; 96; 91; 92; 91; 90; 93; 96; 37; 96 |]
        let colors = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        for index in 0 .. names.Length - 1 do
            colors.Add(names[index], if theme = Theme.Terminal16 then $"\x1b[{ansi[index]}m" else Palette.Rgb(values[index], names[index], ui))
        let mutable commandOverride = false
        for pair in overrides do
            if not (colors.ContainsKey(pair.Key)) then raise (ArgumentException(ui.Format("UnknownColor", pair.Key)))
            colors[pair.Key] <- Palette.Rgb(pair.Value, pair.Key, ui)
            if String.Equals(pair.Key, "Command", StringComparison.OrdinalIgnoreCase) then commandOverride <- true
        let candidateCommand = colors[if commandOverride then "Command" else "String"]
        Palette(colors, candidateCommand)

    new(theme: Theme, overrides: Dictionary<string, string>) = Palette(theme, overrides, UiText.Auto)
    static member Default = defaults
