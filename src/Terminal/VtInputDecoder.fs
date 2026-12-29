namespace SuperPwsh

open System
open System.Runtime.InteropServices
open System.Text

// Never request DEC ?9001. Unread key reports would leak to the next cooked reader.
[<Sealed>]
type internal VtInputDecoder(editor: LineEditor) =
    let pasteEnd, lateStart = "\x1b[201~", "[200~"
    let sequence = StringBuilder()
    let mutable paste, possibleName = (null: StringBuilder), (null: StringBuilder)
    let mutable endMatched, latePrefix = 0, -1
    let mutable oversize, discardSequence = false, false
    let mutable escapeAt = 0L
    let mutable escapeDraft = ValueNone

    let send (vk: int) ch modifiers =
        let key = KeyEventRecord(bKeyDown = 1, wRepeatCount = 1us, wVirtualKeyCode = uint16 vk,
                                 UnicodeChar = ch, dwControlKeyState = modifiers)
        let mutable remaining = 0us
        editor.HandleKey(key, &remaining)

    let character ch =
        match ch with
        | '\r' | '\t' -> send (int ch) ch 0u
        | '\x7f' -> send 8 '\b' 0u
        | '\b' -> send 8 '\x7f' KeyModifiers.LeftCtrl
        | _ when ch >= '\x01' && ch <= '\x1a' -> send (int '@' + int ch) ch KeyModifiers.LeftCtrl
        | _ -> send 0 ch 0u

    let replayBracket (body: string) closed =
        // Printable bracketed text must not trigger a remapped submit/cancel binding.
        if not editor.VtEscapeMayEndLine then send 27 '\x1b' 0u |> ignore
        let mutable dirty = character '['
        for ch in body do dirty <- character ch || dirty
        (closed && character ']') || dirty

    let flushName bracket =
        let name = possibleName
        possibleName <- null
        if isNull name then false
        elif bracket then replayBracket (name.ToString()) true
        else
            // Without a closing bracket the first character was a report terminator.
            let mutable dirty = false
            for i in 1 .. name.Length - 1 do dirty <- character name[i] || dirty
            dirty

    let decodeKey (args: string) final =
        let fields = args.Split(';')
        let mutable code, mods = 1, 1
        if fields.Length > 3 || (fields[0].Length > 0 && not (Int32.TryParse(fields[0], &code))) ||
           (fields.Length > 1 && not (Int32.TryParse(fields[1], &mods))) || mods < 1 || mods > 8 then false
        else
            let modifier mask flag = if (mods - 1) &&& mask <> 0 then flag else 0u
            let flags = modifier 1 KeyModifiers.Shift ||| modifier 2 KeyModifiers.LeftAlt ||| modifier 4 KeyModifiers.LeftCtrl
            if final = 'u' || (final = '~' && code = 27 && fields.Length = 3) then
                if fields[0].Length = 0 || (final = '~' && not (Int32.TryParse(fields[2], &code))) || not (Rune.IsValid(code)) then false
                elif code > int Char.MaxValue then
                    if flags &&& (KeyModifiers.LeftCtrl ||| KeyModifiers.LeftAlt) <> 0u then false
                    else
                        let pair = Char.ConvertFromUtf32(code)
                        let first = send 0 pair[0] 0u
                        send 0 pair[1] 0u || first
                else
                    let key =
                        match code with
                        | 13 | 9 | 27 -> code
                        | 8 | 127 -> 8
                        | 46 -> 190
                        | 92 -> 0xdc
                        | _ when code >= 97 && code <= 122 -> code - 32
                        | _ when code >= 65 && code <= 90 -> code
                        | _ -> 0
                    send key (if code = 127 then '\b' else char code) flags
            elif final = 'Z' then send 9 '\t' (flags ||| KeyModifiers.Shift)
            else
                let vk =
                    match final with
                    | 'A' -> 38 | 'B' -> 40 | 'C' -> 39 | 'D' -> 37
                    | 'H' -> 36 | 'F' -> 35 | 'M' -> 13
                    | 'P' -> 112 | 'Q' -> 113 | 'R' -> 114 | 'S' when code = 1 -> 115
                    | '~' ->
                        match code with
                        | 1 | 7 -> 36 | 3 -> 46 | 4 | 8 -> 35 | 5 -> 33 | 6 -> 34
                        | 11 -> 112 | 12 -> 113 | 13 -> 114 | 14 -> 115 | 15 -> 116
                        | 17 -> 117 | 18 -> 118 | 19 -> 119 | 20 -> 120 | 21 -> 121
                        | 23 -> 122 | 24 -> 123 | _ -> 0
                    | _ -> 0
                vk <> 0 && send vk '\000' flags

    let consumePaste ch =
        if ch = pasteEnd[endMatched] then
            endMatched <- endMatched + 1
            if endMatched < pasteEnd.Length then false
            else
                if oversize then Console.Write('\a') else editor.Paste(paste.ToString(), escapeDraft)
                escapeDraft <- ValueNone
                paste <- null
                endMatched <- 0
                oversize <- false
                true
        else
            if not oversize then paste.Append(pasteEnd, 0, endMatched) |> ignore
            endMatched <- if ch = '\x1b' then 1 else 0
            if not oversize && endMatched = 0 then paste.Append(ch) |> ignore
            // Discard an oversized paste as one frame, including any embedded Enter keys.
            if not oversize && paste.Length > 4 * 1024 * 1024 then
                oversize <- true
                paste.Clear() |> ignore
            false

    let finishSequence ch =
        let args = sequence.ToString(2, sequence.Length - 2)
        let csi, skip = sequence[1] = '[', discardSequence
        sequence.Clear() |> ignore
        discardSequence <- false
        if skip then false
        elif csi && ch = '~' && args = "200" then
            paste <- StringBuilder()
            false
        elif decodeKey args ch then true
        elif csi && ch = ']' && Seq.forall Char.IsAsciiDigit args then replayBracket args true
        else
            if csi && args.Length = 0 && Char.IsAsciiLetter(ch) && not ("IOPQRS".Contains(ch)) then
                possibleName <- StringBuilder().Append(ch)
            false

    let rec consume ch =
        if latePrefix >= 0 then
            if ch = lateStart[latePrefix] then
                latePrefix <- latePrefix + 1
                if latePrefix = lateStart.Length then
                    latePrefix <- -1
                    paste <- StringBuilder()
                false
            else
                let held = latePrefix
                latePrefix <- -1
                escapeDraft <- ValueNone
                let mutable changed = false
                for i in 0 .. held - 1 do changed <- character lateStart[i] || changed
                consume ch || changed
        elif not (isNull paste) then consumePaste ch
        elif not (isNull possibleName) then
            if ch = ']' then flushName true
            elif possibleName.Length < 128 && (Char.IsLetterOrDigit(ch) || "_.+[".Contains(ch)) then
                possibleName.Append(ch) |> ignore
                false
            else
                let dirty = flushName false
                consume ch || dirty
        elif sequence.Length = 0 then
            if ch <> '\x1b' then character ch
            else
                sequence.Append(ch) |> ignore
                escapeAt <- Environment.TickCount64
                false
        elif sequence.Length = 1 && ch <> '[' && ch <> 'O' then
            sequence.Clear() |> ignore
            let mutable key, remaining = KeyEventRecord(), 0us
            if editor.TryVtAltBinding(ch, &key) then editor.HandleKey(key, &remaining)
            elif ch = '\r' || ch = '\t' then send (int ch) ch KeyModifiers.LeftAlt
            else
                let dirty = send 27 '\x1b' 0u
                consume ch || dirty
        elif sequence.Length = 1 then
            sequence.Append(ch) |> ignore
            false
        elif Char.IsControl(ch) && sequence[1] = '[' && not discardSequence &&
             Seq.forall Char.IsAsciiDigit (sequence.ToString(2, sequence.Length - 2)) then
            let digits = sequence.ToString(2, sequence.Length - 2)
            sequence.Clear() |> ignore
            let dirty = replayBracket digits false
            consume ch || dirty
        elif ch >= '@' && ch <= '~' then finishSequence ch
        else
            if sequence.Length < 48 && not discardSequence then sequence.Append(ch) |> ignore
            else discardSequence <- true
            false

    member _.WaitMilliseconds =
        if sequence.Length = 1 then int (Math.Clamp(40L - (Environment.TickCount64 - escapeAt), 0L, 40L)) else 80

    member _.FinishLoneEscape([<Optional>] now: Nullable<int64>) =
        if sequence.Length <> 1 || now.GetValueOrDefault(Environment.TickCount64) - escapeAt < 40L then false
        else
            // Recognize a delayed paste even after a standalone Esc has received visual feedback.
            escapeDraft <- ValueSome(editor.CapturePasteTarget())
            latePrefix <- 0
            sequence.Clear() |> ignore
            send 27 '\x1b' 0u

    member _.Feed(key: KeyEventRecord, [<Out>] remaining: byref<uint16>) =
        remaining <- 0us
        if key.bKeyDown = 0 then false
        elif key.wVirtualKeyCode <> 0us && isNull paste && sequence.Length = 0 && latePrefix < 0 then
            let flushed = flushName false
            editor.HandleKey(key, &remaining) || flushed
        elif key.UnicodeChar = '\000' then key.wVirtualKeyCode = 32us && key.Ctrl && send 32 '\000' KeyModifiers.LeftCtrl
        else
            let mutable dirty = false
            let mutable count = max 1 (int key.wRepeatCount)
            while count > 0 && not editor.Finished do
                dirty <- consume key.UnicodeChar || dirty
                count <- count - 1
            remaining <- uint16 count
            dirty
