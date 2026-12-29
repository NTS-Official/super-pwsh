namespace SuperPwsh

open System
open System.Collections.Generic
open System.Runtime.InteropServices

[<Sealed>]
type internal KeyBindings(map: Dictionary<string, string>, [<Optional>] messages: UiText) =
    static let ctrl, shift, alt = KeyModifiers.LeftCtrl, KeyModifiers.Shift, KeyModifiers.LeftAlt
    static let named = Dictionary<string, int>(dict [
            "Enter", 13; "Tab", 9; "Escape", 27; "Backspace", 8; "Delete", 46
            "Space", 32; ".", 190
            "F1", 112; "F2", 113; "F3", 114; "F4", 115; "F5", 116; "F6", 117
            "F7", 118; "F8", 119; "F9", 120; "F10", 121; "F11", 122; "F12", 123
            "PageUp", 33; "PageDown", 34; "Left", 37; "Up", 38; "Right", 39
            "Down", 40; "Home", 36; "End", 35
        ], StringComparer.OrdinalIgnoreCase)
    static let actions = Dictionary<string, struct (int * uint32)>(dict [
            "Ignore", struct (0, 0u); "AcceptLine", struct (13, 0u)
            "Complete", struct (9, 0u); "PreviousCompletion", struct (9, shift)
            "Escape", struct (27, 0u); "History", struct (int 'R', ctrl)
            "Up", struct (38, 0u); "Down", struct (40, 0u)
            "Left", struct (37, 0u); "Right", struct (39, 0u)
            "Help", struct (112, 0u); "Suggest", struct (32, ctrl)
            "PageUp", struct (33, 0u); "PageDown", struct (34, 0u)
            "CodeActions", struct (113, 0u); "Rename", struct (114, 0u)
            "CommandHelp", struct (112, shift); "ExpandAlias", struct (113, shift)
            "CommentHelp", struct (113, ctrl)
            "Commands", struct (120, 0u); "ModuleDetails", struct (120, shift)
            "Definition", struct (123, 0u); "References", struct (123, shift)
            "DocumentSymbols", struct (115, 0u); "WorkspaceSymbols", struct (115, shift)
            "FoldingRanges", struct (117, 0u); "CodeLens", struct (118, 0u)
            "FormatSelection", struct (119, shift)
            "SelectLeft", struct (37, shift); "SelectRight", struct (39, shift)
            "SelectUp", struct (38, shift); "SelectDown", struct (40, shift)
            "WordLeft", struct (37, ctrl); "WordRight", struct (39, ctrl)
            "SelectWordLeft", struct (37, ctrl ||| shift); "SelectWordRight", struct (39, ctrl ||| shift)
            "Home", struct (36, 0u); "End", struct (35, 0u)
            "BufferStart", struct (36, ctrl); "BufferEnd", struct (35, ctrl)
            "SelectHome", struct (36, shift); "SelectEnd", struct (35, shift)
            "SelectBufferStart", struct (36, ctrl ||| shift); "SelectBufferEnd", struct (35, ctrl ||| shift)
            "Backspace", struct (8, 0u); "Delete", struct (46, 0u)
            "DeleteWordLeft", struct (8, ctrl); "DeleteWordRight", struct (46, ctrl)
            "DeleteToStart", struct (int 'U', ctrl); "DeleteToEnd", struct (int 'K', ctrl)
            "NewLine", struct (13, shift); "Undo", struct (int 'Z', ctrl)
            "Redo", struct (int 'Y', ctrl); "CopyOrCancel", struct (int 'C', ctrl)
            "Cut", struct (int 'X', ctrl); "Paste", struct (int 'V', ctrl)
            "ExitIfEmpty", struct (int 'D', ctrl)
        ], StringComparer.OrdinalIgnoreCase)
    static let empty = KeyBindings(Dictionary(), UiText.Auto)

    let ui = if isNull messages then UiText.Auto else messages
    let chords = Dictionary<struct (int * uint32), struct (int * uint32)>()
    let labels = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

    let labelFor vk mods =
        let name =
            match vk with
            | 27 -> "Esc"
            | 8 -> "Bksp"
            | 33 -> "PgUp"
            | 34 -> "PgDn"
            | _ when vk >= 65 && vk <= 90 -> string (char vk)
            | _ -> (named |> Seq.find (fun pair -> pair.Value = vk)).Key
        let prefix flag value = if mods &&& flag <> 0u then value else ""
        prefix alt "M-" + prefix shift "S-" + prefix ctrl "^" + name

    do
        for KeyValue(key, action) in map do
            if isNull action || not (actions.ContainsKey(action)) then
                raise (ArgumentException(ui.Format("UnknownAction", action)))
            let parts = key.Split('+', StringSplitOptions.TrimEntries)
            let mutable mods = 0u
            for i in 0 .. parts.Length - 2 do
                let flag =
                    match parts[i].ToUpperInvariant() with
                    | "CTRL" -> ctrl
                    | "SHIFT" -> shift
                    | "ALT" -> alt
                    | _ -> 0u
                if flag = 0u || mods &&& flag <> 0u then raise (ArgumentException(ui.Format("InvalidModifiers", key)))
                mods <- mods ||| flag
            let last = (Array.last parts).ToUpperInvariant()
            let vk =
                match named.TryGetValue(last) with
                | true, code -> code
                | _ when last.Length = 1 && Char.IsAsciiLetter(last[0]) && mods &&& (ctrl ||| alt) <> 0u -> int last[0]
                | _ -> raise (ArgumentException(ui.Format("InvalidKey", key)))
            if not (chords.TryAdd(struct (vk, mods), actions[action])) then
                raise (ArgumentException(ui.Format("DuplicateKey", key)))
            labels.TryAdd(action, labelFor vk mods) |> ignore
        for KeyValue(action, struct (vk, mods)) in actions do
            if action <> "Ignore" && not (chords.ContainsKey(struct (vk, mods))) then
                labels.TryAdd(action, labelFor vk mods) |> ignore
        if not (chords.ContainsKey(struct (190, ctrl))) then labels.TryAdd("CodeActions", "^.") |> ignore

    static member Empty = empty
    member _.Label(action: string) = labels.GetValueOrDefault(action)
    member _.HasCustom = chords.Count <> 0

    // Legacy VT encodes Alt as ESC followed by a letter. Only consume explicit bindings.
    member _.TryVtAlt(ch: char, [<Out>] key: byref<KeyEventRecord>) =
        key <- KeyEventRecord()
        let control = ch >= '\x01' && ch <= '\x1a'
        let vk = if control then int '@' + int ch else int (Char.ToUpperInvariant(ch))
        let mods = alt ||| (if control then ctrl else 0u) ||| (if Char.IsAsciiLetterUpper(ch) then shift else 0u)
        if (control || Char.IsAsciiLetter(ch)) && chords.ContainsKey(struct (vk, mods)) then
            key <- KeyEventRecord(bKeyDown = 1, wRepeatCount = 1us, wVirtualKeyCode = uint16 vk,
                                  UnicodeChar = ch, dwControlKeyState = mods)
            true
        else false

    member _.Resolve(key: KeyEventRecord) =
        if chords.Count = 0 then key
        else
            let vk, ch = int key.wVirtualKeyCode, key.UnicodeChar
            let mods = (if key.Ctrl then ctrl else 0u) ||| (if key.Alt then alt else 0u) ||| (if key.Shift then shift else 0u)
            let mutable action = Unchecked.defaultof<struct (int * uint32)>
            // A physical chord takes precedence over its control-character alias.
            if chords.TryGetValue(struct (vk, mods), &action) ||
               (key.Ctrl && not key.Alt && ch >= '\x01' && ch <= '\x1a' && (vk = 0 || ch = '\n') &&
                chords.TryGetValue(struct (int '@' + int ch, mods), &action)) then
                let struct (code, flags) = action
                let mutable result = key
                result.wVirtualKeyCode <- uint16 code
                result.UnicodeChar <- '\000'
                result.dwControlKeyState <- flags
                result
            else key
