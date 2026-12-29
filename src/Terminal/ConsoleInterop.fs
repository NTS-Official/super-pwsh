namespace SuperPwsh

#nowarn "9" // INPUT_RECORD is a Win32 discriminated union with overlapping fields.

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices

module internal KeyModifiers =
    [<Literal>]
    let RightAlt = 0x0001u
    [<Literal>]
    let LeftAlt = 0x0002u
    [<Literal>]
    let RightCtrl = 0x0004u
    [<Literal>]
    let LeftCtrl = 0x0008u
    [<Literal>]
    let Shift = 0x0010u

[<Struct; StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)>]
type internal KeyEventRecord =
    [<FieldOffset(0)>] val mutable bKeyDown: int
    [<FieldOffset(4)>] val mutable wRepeatCount: uint16
    [<FieldOffset(6)>] val mutable wVirtualKeyCode: uint16
    [<FieldOffset(8)>] val mutable wVirtualScanCode: uint16
    [<FieldOffset(10)>] val mutable UnicodeChar: char
    [<FieldOffset(12)>] val mutable dwControlKeyState: uint32

    member k.Ctrl = k.dwControlKeyState &&& (KeyModifiers.LeftCtrl ||| KeyModifiers.RightCtrl) <> 0u
    member k.Shift = k.dwControlKeyState &&& KeyModifiers.Shift <> 0u
    member k.Alt = k.dwControlKeyState &&& (KeyModifiers.LeftAlt ||| KeyModifiers.RightAlt) <> 0u
    member k.IsCtrl(letter: char) =
        k.Ctrl && not k.Alt && (k.wVirtualKeyCode = uint16 letter || int k.UnicodeChar = int letter - int '@')
    member k.MayEndLine = k.bKeyDown <> 0 && (k.wVirtualKeyCode = 13us || k.IsCtrl('C') || k.IsCtrl('D'))

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal ConsoleCoord = { X: int16; Y: int16 }

[<Struct; StructLayout(LayoutKind.Explicit)>]
type internal InputRecord =
    [<FieldOffset(0)>] val mutable EventType: uint16
    [<FieldOffset(4)>] val mutable KeyEvent: KeyEventRecord
    [<FieldOffset(4)>] val mutable WindowBufferSizeEvent: ConsoleCoord

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private ConsoleRect = { Left: int16; Top: int16; Right: int16; Bottom: int16 }

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private ScreenBufferInfo =
    { Size: ConsoleCoord
      Cursor: ConsoleCoord
      Attributes: uint16
      Window: ConsoleRect
      MaximumWindowSize: ConsoleCoord }

[<Struct>]
type internal ConsoleView =
    { Left: int; Top: int; Width: int; Height: int; Col: int; Row: int }

module private WinConsole =
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern nativeint GetStdHandle(int index)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool GetConsoleMode(nativeint handle, uint32& mode)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool SetConsoleMode(nativeint handle, uint32 mode)
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern bool PeekConsoleInputW(nativeint input, [<Out>] InputRecord[] buffer, uint32 length, uint32& count)
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern bool ReadConsoleInputW(nativeint input, [<Out>] InputRecord[] buffer, uint32 length, uint32& count)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern uint32 WaitForMultipleObjects(uint32 count, nativeint[] handles, bool waitAll, uint32 timeout)
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)>]
    extern bool WriteConsoleW(nativeint output, string buffer, uint32 length, uint32& written, nativeint reserved)
    [<DllImport("kernel32.dll", ExactSpelling = true)>]
    extern bool ReadConsoleOutputW(nativeint output, [<Out>] uint32[] cells, ConsoleCoord size, ConsoleCoord start, ConsoleRect& rect)
    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool GetConsoleScreenBufferInfo(nativeint handle, ScreenBufferInfo& info)

    let check success =
        if not success then raise (Win32Exception(Marshal.GetLastWin32Error()))

open WinConsole

[<Sealed>]
type internal ConsoleModeScope(vtInput: bool) =
    // Carry only the unused repeats of the final key. Later events belong to the next reader.
    static let mutable repeatedBoundary = ValueNone
    let input, output = GetStdHandle(-10), GetStdHandle(-11)
    let mutable inMode, outMode = 0u, 0u
    let hasInput = input <> 0n && GetConsoleMode(input, &inMode)
    let hasOutput = output <> 0n && GetConsoleMode(output, &outMode)
    let mutable bracketed, disposed = false, false

    let restore () =
        if not disposed then
            disposed <- true
            try
                if bracketed then Console.Write("\x1b[?2004l")
            finally
                if hasInput then SetConsoleMode(input, inMode) |> ignore
                if hasOutput then SetConsoleMode(output, outMode) |> ignore

    do
        try
            if hasInput then
                // Disable processed, line, echo and VT input. Keep window events for resize.
                let raw = (inMode &&& ~~~0x0207u) ||| 8u
                check (SetConsoleMode(input, if vtInput then raw ||| 0x0200u else raw))
            if hasOutput then
                // Prefer delayed autowrap when the console supports it.
                check (SetConsoleMode(output, outMode ||| 12u) || SetConsoleMode(output, outMode ||| 4u))
            if vtInput then
                if not (hasInput && hasOutput) then invalidOp "VT paste requires an interactive console"
                bracketed <- true
                Console.Write("\x1b[?2004h")
        with _ ->
            restore ()
            reraise ()

    new() = new ConsoleModeScope(false)
    static member KeyEventType = 1us
    static member WindowBufferSizeEventType = 4us
    static member LeftCtrlPressed = KeyModifiers.LeftCtrl
    static member RightCtrlPressed = KeyModifiers.RightCtrl
    static member LeftAltPressed = KeyModifiers.LeftAlt
    static member RightAltPressed = KeyModifiers.RightAlt
    static member ShiftPressed = KeyModifiers.Shift
    static member TrailingCell = '\uffff'
    static member MaxReadCells = 131072

    // Write UTF-16 directly so legacy console code pages cannot replace emoji.
    static member WriteFrame(frame: string) =
        let handle = GetStdHandle(-11)
        let mutable offset = 0
        while offset < frame.Length do
            let mutable count = min 16384 (frame.Length - offset)
            if offset + count < frame.Length && Char.IsSurrogatePair(frame, offset + count - 1) then
                count <- count - 1
            let mutable written = 0u
            check (WriteConsoleW(handle, frame.Substring(offset, count), uint32 count, &written, 0n))
            if written = 0u || written > uint32 count then
                raise (IOException("WriteConsoleW returned an invalid character count."))
            offset <- offset + int written

    // Use one request for both the viewport and the caret during a resize.
    static member View() =
        let mutable info = Unchecked.defaultof<ScreenBufferInfo>
        check (GetConsoleScreenBufferInfo(GetStdHandle(-11), &info))
        let rect = info.Window
        let left, top = int rect.Left, int rect.Top
        { Left = left; Top = top
          Width = int rect.Right - left + 1; Height = int rect.Bottom - top + 1
          Col = int (Math.Clamp(info.Cursor.X, rect.Left, rect.Right)) - left
          Row = int (Math.Clamp(info.Cursor.Y, rect.Top, rect.Bottom)) - top }

    static member ReadCells(left: int, top: int, width: int, height: int) =
        if width <= 0 || height <= 0 || int64 width * int64 height > int64 ConsoleModeScope.MaxReadCells ||
           left < 0 || top < 0 || left > int Int16.MaxValue - width || top > int Int16.MaxValue - height then null
        else
            let requested: ConsoleRect =
                { Left = int16 left; Top = int16 top
                  Right = int16 (left + width - 1); Bottom = int16 (top + height - 1) }
            let mutable rect = requested
            let cells = Array.zeroCreate<uint32> (width * height)
            let size = { X = int16 width; Y = int16 height }
            if not (ReadConsoleOutputW(GetStdHandle(-11), cells, size, { X = 0s; Y = 0s }, &rect)) ||
               rect <> requested then null
            else
                String.Create(cells.Length, cells, fun span values ->
                    for i in 0 .. span.Length - 1 do
                        span[i] <- if values[i] &&& 0x02000000u <> 0u then ConsoleModeScope.TrailingCell else char values[i])

    member _.WaitForInputOrWake(wake: nativeint, [<Optional; DefaultParameterValue(100u)>] timeoutMs: uint32) =
        if repeatedBoundary.IsSome then 0
        else
            match WaitForMultipleObjects(2u, [|input; wake|], false, timeoutMs) with
            | 0u -> 0
            | 1u -> 1
            | UInt32.MaxValue -> raise (Win32Exception(Marshal.GetLastWin32Error()))
            | _ -> -1

    static member ReadablePrefix(records: ReadOnlySpan<InputRecord>, [<Optional; DefaultParameterValue(false)>] vt: bool) =
        let mutable count, stop = 0, false
        while count < records.Length && not stop do
            let record = records[count]
            let key = record.KeyEvent
            count <- count + 1
            if record.EventType = ConsoleModeScope.KeyEventType && key.bKeyDown <> 0 then
                // Stop on a possible VT submit/cancel suffix to preserve type-ahead.
                stop <- key.MayEndLine || (vt && "\r\x03\x04u~M".Contains(key.UnicodeChar))
        count

    member _.DrainConsoleEvents(buffer: InputRecord[], [<Optional; DefaultParameterValue(Int32.MaxValue)>] limit: int) =
        match repeatedBoundary with
        | ValueSome record ->
            repeatedBoundary <- ValueNone
            buffer[0] <- record
            1
        | ValueNone ->
            let mutable peeked, read = 0u, 0u
            check (PeekConsoleInputW(input, buffer, uint32 (min limit buffer.Length), &peeked))
            let count = ConsoleModeScope.ReadablePrefix(ReadOnlySpan(buffer, 0, int peeked), bracketed)
            if count <> 0 then check (ReadConsoleInputW(input, buffer, uint32 count, &read))
            int read

    static member CarryBoundaryRepeat(record: InputRecord, remaining: uint16) =
        let mutable repeat = record
        repeat.KeyEvent.wRepeatCount <- remaining
        repeatedBoundary <- ValueSome repeat

    interface IDisposable with
        member _.Dispose() = restore ()
