namespace SuperPwsh

open System.Runtime.InteropServices

[<AllowNullLiteral>]
type internal ITextClipboard =
    abstract Read: unit -> string
    abstract Write: text: string -> bool

module private WinClipboard =
    [<Literal>]
    let UnicodeText = 13u

    [<DllImport("user32")>]
    extern bool OpenClipboard(nativeint owner)
    [<DllImport("user32")>]
    extern bool CloseClipboard()
    [<DllImport("user32")>]
    extern bool EmptyClipboard()
    [<DllImport("user32")>]
    extern nativeint GetClipboardData(uint32 format)
    [<DllImport("user32")>]
    extern nativeint SetClipboardData(uint32 format, nativeint data)
    [<DllImport("kernel32")>]
    extern nativeint GetConsoleWindow()
    [<DllImport("kernel32")>]
    extern nativeint GlobalAlloc(uint32 flags, unativeint bytes)
    [<DllImport("kernel32")>]
    extern nativeint GlobalLock(nativeint memory)
    [<DllImport("kernel32")>]
    extern bool GlobalUnlock(nativeint memory)
    [<DllImport("kernel32")>]
    extern nativeint GlobalFree(nativeint memory)
    [<DllImport("kernel32")>]
    extern unativeint GlobalSize(nativeint memory)

    let withClipboard owner unavailable action =
        if not (OpenClipboard(owner)) then unavailable
        else
            try action ()
            finally CloseClipboard() |> ignore

    let withMemory data unavailable action =
        let pointer = GlobalLock(data)
        if pointer = 0n then unavailable
        else
            try action pointer
            finally GlobalUnlock(data) |> ignore

open WinClipboard

type internal WindowsClipboard private () =
    static let instance = WindowsClipboard()
    static member Instance = instance :> ITextClipboard

    interface ITextClipboard with
        member _.Read() =
            withClipboard (GetConsoleWindow()) null (fun () ->
                let data = GetClipboardData(UnicodeText)
                let chars = if data = 0n then 0un else GlobalSize(data) / 2un
                if chars = 0un || chars > unativeint System.Int32.MaxValue then null
                else
                    withMemory data null (fun pointer ->
                        let text = Marshal.PtrToStringUni(pointer, int chars)
                        match text.IndexOf('\000') with
                        | -1 -> text
                        | index -> text.Substring(0, index)))

        member _.Write(text) =
            let owner = GetConsoleWindow()
            if owner = 0n then false
            else
                let chars = (LineBuffer.NormalizeNewlines(text).Replace("\n", "\r\n") + "\000").ToCharArray()
                let mutable data = GlobalAlloc(2u, unativeint chars.Length * 2un)
                try
                    data <> 0n &&
                    withMemory data false (fun pointer -> Marshal.Copy(chars, 0, pointer, chars.Length); true) &&
                    withClipboard owner false (fun () ->
                        if EmptyClipboard() && SetClipboardData(UnicodeText, data) <> 0n then
                            data <- 0n // Windows owns the allocation after SetClipboardData succeeds.
                            true
                        else false)
                finally
                    if data <> 0n then GlobalFree(data) |> ignore
