namespace SuperPwsh

open System
open System.Buffers
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Linq
open System.Management.Automation
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<Sealed>]
type internal LanguageConnection(script: string, cwd: string) =
    do
        if not (Path.IsPathFullyQualified(script) && File.Exists(script)) then
            raise (FileNotFoundException("PowerShell Editor Services entry point was not found.", script))

    let directory = Directory.CreateTempSubdirectory("super-pwsh-").FullName
    let logPath = Path.Combine(directory, "server.log")
    let stop = new CancellationTokenSource()
    let child = new Process()
    let mutable lifetime: IDisposable = null
    let mutable lastError = ""
    let mutable reader: Task = Task.CompletedTask

    let dispose () =
        stop.Cancel()
        try
            try
                if not child.HasExited then
                    child.Kill(entireProcessTree = true)
                    child.WaitForExit(2000) |> ignore
            with error when (error :? InvalidOperationException || error :? Win32Exception) ->
                Trace.TraceWarning("Unable to stop PowerShell Editor Services: {0}", error.Message)
        finally
            if not (isNull lifetime) then lifetime.Dispose()
            child.Dispose()
            // Closing the pipes unblocks the sole reader before releasing its token.
            reader.GetAwaiter().GetResult()
            stop.Dispose()
            try Directory.Delete(directory, recursive = true)
            with error when (error :? IOException || error :? UnauthorizedAccessException) ->
                Trace.TraceWarning("Unable to remove PowerShell Editor Services session files: {0}", error.Message)

    do
        let executable = Path.Combine(Path.GetDirectoryName(typeof<PSObject>.Assembly.Location), "pwsh.exe")
        let start = child.StartInfo
        start.FileName <- if File.Exists(executable) then executable else "pwsh.exe"
        start.WorkingDirectory <- cwd
        start.UseShellExecute <- false
        start.RedirectStandardInput <- true
        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true
        start.CreateNoWindow <- true
        let version = typeof<LanguageConnection>.Assembly.GetName().Version.ToString(3)
        for arg in [ "-NoLogo"; "-NoProfile"; "-NonInteractive"; "-File"; script
                     "-HostName"; "SuperPwsh"; "-HostProfileId"; "SuperPwsh"; "-HostVersion"; version
                     "-SessionDetailsPath"; Path.Combine(directory, "session.json")
                     "-LogPath"; logPath; "-LogLevel"; "Error"; "-Stdio"; "-LanguageServiceOnly" ] do
            start.ArgumentList.Add(arg)
        child.ErrorDataReceived.Add(fun args ->
            if not (String.IsNullOrWhiteSpace(args.Data)) then Volatile.Write(&lastError, args.Data.Trim()))
        try
            if not (child.Start()) then invalidOp "Failed to start PowerShell Editor Services."
            lifetime <- ChildLifetime.Bind(child)
            child.BeginErrorReadLine()
        with _ ->
            dispose ()
            reraise ()

    member _.FailureDetails =
        let error = Volatile.Read(&lastError)
        if error.Length > 0 || not (File.Exists(logPath)) then error
        else
            try
                match File.ReadLines(logPath).LastOrDefault(fun line -> not (String.IsNullOrWhiteSpace(line))) with
                | null -> ""
                | line -> line.Trim()
            with ex when (ex :? IOException || ex :? UnauthorizedAccessException) ->
                Trace.TraceWarning("Unable to read PowerShell Editor Services log: {0}", ex.Message)
                ""

    member _.ReadMessages(receive: JsonElement -> unit, fail: exn -> unit) =
        let token = stop.Token
        reader <- task {
            try
                use stream = new BufferedStream(child.StandardOutput.BaseStream, 8192)
                let header = Array.zeroCreate<byte> 8192
                let delimiter = "\r\n\r\n"B
                while not token.IsCancellationRequested do
                    let mutable used = 0
                    while used < 4 || not (header.AsSpan(used - 4, 4).SequenceEqual(delimiter.AsSpan())) do
                        if used = header.Length then raise (InvalidDataException("Language server headers are too large."))
                        let! count = stream.ReadAsync(header.AsMemory(used, 1), token)
                        if count = 0 then raise (EndOfStreamException("PowerShell Editor Services closed its output."))
                        used <- used + 1
                    let headers = Encoding.ASCII.GetString(header, 0, used - 4).Split("\r\n", StringSplitOptions.None)
                    let prefix = "Content-Length:"
                    let field = headers.FirstOrDefault(fun value -> value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    let mutable length = 0
                    if isNull field || not (Int32.TryParse(field.AsSpan(prefix.Length), &length)) ||
                       length < 1 || length > 16 * 1024 * 1024 then
                        raise (InvalidDataException("Language server message has an invalid Content-Length."))
                    let payload = ArrayPool<byte>.Shared.Rent(length)
                    try
                        do! stream.ReadExactlyAsync(payload.AsMemory(0, length), token)
                        use doc = JsonDocument.Parse(ReadOnlyMemory(payload, 0, length))
                        if doc.RootElement.ValueKind <> JsonValueKind.Object then
                            raise (InvalidDataException("Language server message must be an object."))
                        receive (doc.RootElement.Clone())
                    finally
                        ArrayPool<byte>.Shared.Return(payload)
            with error ->
                if not token.IsCancellationRequested then fail error
        }

    member _.Send(message: obj, token: CancellationToken) = task {
        let payload = JsonSerializer.SerializeToUtf8Bytes(message)
        let header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n")
        use deadline = CancellationTokenSource.CreateLinkedTokenSource(token)
        deadline.CancelAfter(TimeSpan.FromSeconds(5.))
        let stream = child.StandardInput.BaseStream
        do! stream.WriteAsync(ReadOnlyMemory(header), deadline.Token)
        do! stream.WriteAsync(ReadOnlyMemory(payload), deadline.Token)
        do! stream.FlushAsync(deadline.Token)
    }

    interface IDisposable with
        member _.Dispose() = dispose ()
