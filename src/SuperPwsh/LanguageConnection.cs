using System.Buffers;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;
using System.Text.Json;

namespace SuperPwsh;

internal sealed class LanguageConnection : IDisposable
{
    private readonly Process _process;
    private readonly IDisposable? _lifetime;
    private readonly string _directory;
    private readonly CancellationTokenSource _stop = new();
    private string _error = "";

    internal LanguageConnection(string script, string cwd)
    {
        if (!Path.IsPathFullyQualified(script) || !File.Exists(script))
            throw new FileNotFoundException("PowerShell Editor Services entry point was not found.", script);

        _directory = Directory.CreateTempSubdirectory("super-pwsh-").FullName;
        string executable = Path.Combine(Path.GetDirectoryName(typeof(PSObject).Assembly.Location)!, "pwsh.exe");
        var start = new ProcessStartInfo(File.Exists(executable) ? executable : "pwsh.exe")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in new[]
        {
            "-NoLogo", "-NoProfile", "-NonInteractive", "-File", script,
            "-HostName", "SuperPwsh", "-HostProfileId", "SuperPwsh", "-HostVersion", typeof(EditorSession).Assembly.GetName().Version!.ToString(3),
            "-SessionDetailsPath", Path.Combine(_directory, "session.json"),
            "-LogPath", Path.Combine(_directory, "server.log"), "-LogLevel", "Error",
            "-Stdio", "-LanguageServiceOnly"
        })
            start.ArgumentList.Add(argument);

        _process = new Process { StartInfo = start };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                Volatile.Write(ref _error, args.Data.Trim());
        };
        try
        {
            if (!_process.Start()) throw new InvalidOperationException("Failed to start PowerShell Editor Services.");
            _lifetime = ChildLifetime.Bind(_process);
            _process.BeginErrorReadLine();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string FailureDetails
    {
        get
        {
            string error = Volatile.Read(ref _error);
            if (error.Length != 0) return error;
            string path = Path.Combine(_directory, "server.log");
            if (!File.Exists(path)) return "";
            try { return File.ReadLines(path).LastOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim() ?? ""; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Unable to read PowerShell Editor Services log: {0}", ex.Message);
                return "";
            }
        }
    }

    internal async Task ReadMessages(Action<JsonElement> receive, Action<Exception> fail)
    {
        CancellationToken stop = _stop.Token;
        using var stream = new BufferedStream(_process.StandardOutput.BaseStream, 8192);
        byte[] header = new byte[8192];
        try
        {
            while (true)
            {
                int used = 0;
                while (true)
                {
                    if (used == header.Length) throw new InvalidDataException("Language server headers are too large.");
                    if (await stream.ReadAsync(header.AsMemory(used, 1), stop).ConfigureAwait(false) == 0)
                        throw new EndOfStreamException("PowerShell Editor Services closed its output.");
                    used++;
                    if (used >= 4 && header.AsSpan(used - 4, 4).SequenceEqual("\r\n\r\n"u8)) break;
                }

                string[] headers = Encoding.ASCII.GetString(header, 0, used - 4).Split("\r\n", StringSplitOptions.None);
                const string lengthHeader = "Content-Length:";
                string? contentLength = headers.FirstOrDefault(value => value.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase));
                if (contentLength is null || !int.TryParse(contentLength.AsSpan(lengthHeader.Length), out int length)
                    || length is < 1 or > 16 * 1024 * 1024)
                    throw new InvalidDataException("Language server message has an invalid Content-Length.");

                byte[] payload = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await stream.ReadExactlyAsync(payload.AsMemory(0, length), stop).ConfigureAwait(false);
                    using JsonDocument document = JsonDocument.Parse(payload.AsMemory(0, length));
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Language server message must be an object.");
                    receive(document.RootElement.Clone());
                }
                finally { ArrayPool<byte>.Shared.Return(payload); }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            if (!stop.IsCancellationRequested) fail(ex);
        }
    }

    internal async Task Send(object message, CancellationToken stop)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        Stream stream = _process.StandardInput.BaseStream;
        await stream.WriteAsync(header, deadline.Token).ConfigureAwait(false);
        await stream.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
        await stream.FlushAsync(deadline.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceWarning("Unable to stop PowerShell Editor Services: {0}", ex.Message);
        }
        finally
        {
            _lifetime?.Dispose();
            _process.Dispose();
            _stop.Dispose();
            try { Directory.Delete(_directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Unable to remove PowerShell Editor Services session files: {0}", ex.Message);
            }
        }
    }
}
