using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace SuperPwsh;

internal sealed class LanguageService : IDisposable
{
    private sealed record Work(CompletionRequest Request, string Cwd, bool Tokens, bool Diagnostics, bool Tooltips,
        Action<Insights> Publish, EditIntent? Edit = null);
    private abstract record EditIntent;
    private sealed record FixSelection(int Start, int End) : EditIntent;
    private sealed record RenameSymbol(string Name) : EditIntent;

    private abstract record Signal;
    private sealed record Changed : Signal;
    private sealed record Received(Session Session, JsonElement Message) : Signal;
    private sealed record Failed(Session Session, Exception Error) : Signal;
    private sealed record DiagnosticsDeadline(Session Session, Work Work) : Signal;

    private enum ActionStage { None, AwaitingDiagnostics, Fixes, Formatting, Rename, Complete }

    private sealed class Session(LanguageConnection connection, string cwd, long generation) : IDisposable
    {
        internal readonly Dictionary<int, string> Pending = [];
        internal LanguageConnection Connection { get; } = connection;
        internal string Cwd { get; } = cwd;
        internal long Generation { get; } = generation;
        internal int NextId { get; set; }
        internal bool Ready { get; set; }
        internal string[] Legend { get; set; } = [];
        internal bool? DiagnosticsEnabled { get; set; }
        internal LanguageDocument? Document { get; set; }
        internal Work? Active { get; set; }
        internal Insights? Snapshot { get; set; }
        internal JsonElement RawDiagnostics { get; set; }
        internal ActionStage Stage { get; set; }
        internal List<CompletionItem> Edits { get; } = [];
        internal CancellationTokenSource? DiagnosticsWait { get; set; }
        internal CancellationTokenSource Startup { get; } = new();

        public void Dispose()
        {
            CancelDiagnosticsWait();
            Startup.Cancel();
            Startup.Dispose();
            Pending.Clear();
            Connection.Dispose();
        }

        internal void CancelDiagnosticsWait()
        {
            DiagnosticsWait?.Cancel();
            DiagnosticsWait?.Dispose();
            DiagnosticsWait = null;
        }
    }

    private readonly string _script;
    private readonly object _gate = new();
    private readonly Channel<Signal> _signals = Channel.CreateUnbounded<Signal>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private Work? _latest;
    private string? _cwd;
    private long _generation;
    private int _publishingThread;
    private bool _changeQueued;
    private bool _disposed;
    private string _status = "Stopped";

    internal LanguageService(string serverScript)
    {
        _script = serverScript;
        _worker = Task.Run(Run);
        AppDomain.CurrentDomain.ProcessExit += StopAtProcessExit;
    }

    internal string Status => Volatile.Read(ref _status);

    internal void Update(CompletionRequest request, string cwd, EditorOptions options, Action<Insights> publish)
        => QueueWork(new Work(request, cwd, options.SemanticHighlighting, options.Diagnostics, options.ShowTooltips, publish));

    internal void RequestActions(CompletionRequest request, string cwd, EditorOptions options, int start, int end, Action<Insights> publish)
        => QueueWork(new Work(request, cwd, options.SemanticHighlighting, options.Diagnostics, options.ShowTooltips, publish,
            new FixSelection(Math.Clamp(start, 0, request.Text.Length), Math.Clamp(end, 0, request.Text.Length))));

    internal void RequestRename(CompletionRequest request, string cwd, EditorOptions options, string newName, Action<Insights> publish)
        => QueueWork(new Work(request, cwd, options.SemanticHighlighting, options.Diagnostics, options.ShowTooltips, publish,
            new RenameSymbol(newName)));

    private void QueueWork(Work work)
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _latest, work);
            _cwd = work.Cwd;
            QueueChange();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _latest, null);
            QueueChange();
        }
    }

    internal void Restart()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _generation++;
            if (_latest is { } work) Volatile.Write(ref _latest, work with { });
            QueueChange();
        }
    }

    private void QueueChange()
    {
        if (_changeQueued) return;
        _changeQueued = true;
        _signals.Writer.TryWrite(new Changed());
    }

    private async Task Run()
    {
        Session? session = null;
        (string Cwd, long Generation)? failed = null;
        CancellationToken stop = _stop.Token;
        try
        {
            await foreach (Signal signal in _signals.Reader.ReadAllAsync(stop).ConfigureAwait(false))
            {
                try
                {
                    switch (signal)
                    {
                        case Changed:
                            string? cwd;
                            long generation;
                            lock (_gate)
                            {
                                _changeQueued = false;
                                cwd = _cwd;
                                generation = _generation;
                            }
                            if (cwd is null) break;
                            if (session is not null && (session.Generation != generation || !SameDirectory(session.Cwd, cwd)))
                            {
                                session.Dispose();
                                session = null;
                            }
                            if (failed is { } attempt && attempt.Generation == generation && SameDirectory(attempt.Cwd, cwd)) break;
                            if (session is null)
                            {
                                Volatile.Write(ref _status, "Starting");
                                try { session = new Session(new LanguageConnection(_script, cwd), cwd, generation); }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
                                {
                                    failed = (cwd, generation);
                                    Volatile.Write(ref _status, $"{(ex is FileNotFoundException ? "Unavailable" : "Failed")} ({ex.Message})");
                                    break;
                                }
                                await Initialize(session, stop).ConfigureAwait(false);
                            }
                            if (session.Ready) await ApplyLatest(session, stop).ConfigureAwait(false);
                            break;

                        case Received received when ReferenceEquals(received.Session, session):
                            await Receive(received.Session, received.Message, stop).ConfigureAwait(false);
                            break;
                        case DiagnosticsDeadline timeout when ReferenceEquals(timeout.Session, session)
                            && ReferenceEquals(timeout.Work, session.Active) && session.Stage == ActionStage.AwaitingDiagnostics:
                            await SendFixes(session, stop).ConfigureAwait(false);
                            break;

                        case Failed failure when ReferenceEquals(failure.Session, session):
                            throw failure.Error;
                    }
                }
                catch (Exception ex) when (!stop.IsCancellationRequested && session is not null)
                {
                    string details = session.Connection.FailureDetails;
                    string reason = details.Length == 0 ? ex.Message : $"{ex.Message} {details}";
                    Volatile.Write(ref _status, $"Failed ({reason})");
                    failed = (session.Cwd, session.Generation);
                    session.Dispose();
                    session = null;
                }
            }
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            Trace.TraceInformation("PowerShell Editor Services stopped: {0}", ex.Message);
        }
        finally
        {
            session?.Dispose();
            Volatile.Write(ref _status, "Stopped");
        }
    }

    private async Task Initialize(Session session, CancellationToken stop)
    {
        _ = session.Connection.ReadMessages(
            message => _signals.Writer.TryWrite(new Received(session, message)),
            error => _signals.Writer.TryWrite(new Failed(session, error)));
        _ = Task.Delay(TimeSpan.FromSeconds(30), session.Startup.Token).ContinueWith(
            _ => _signals.Writer.TryWrite(new Failed(session, new TimeoutException("PowerShell Editor Services initialization timed out."))),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        await Request(session, "initialize", new
        {
            processId = Environment.ProcessId,
            rootUri = (string?)null,
            workspaceFolders = Array.Empty<object>(),
            initializationOptions = new { enableProfileLoading = false, initialWorkingDirectory = session.Cwd },
            capabilities = new
            {
                general = new { positionEncodings = new[] { "utf-16" } },
                workspace = new { configuration = true, workspaceEdit = new { documentChanges = true } },
                textDocument = new
                {
                    completion = new { completionItem = new { snippetSupport = false, documentationFormat = new[] { "plaintext" } } },
                    hover = new { contentFormat = new[] { "plaintext" } },
                    signatureHelp = new { signatureInformation = new { documentationFormat = new[] { "plaintext" } } },
                    codeAction = new { codeActionLiteralSupport = new { codeActionKind = new { valueSet = new[] { "quickfix", "refactor" } } } },
                    rename = new { prepareSupport = false },
                    semanticTokens = new
                    {
                        requests = new { full = true }, formats = new[] { "relative" },
                        tokenModifiers = Array.Empty<string>(),
                        tokenTypes = new[] { "namespace", "type", "class", "enum", "interface", "struct",
                            "typeParameter", "parameter", "variable", "property", "enumMember", "event",
                            "function", "method", "macro", "keyword", "modifier", "comment", "string",
                            "number", "regexp", "operator", "decorator" }
                    }
                }
            }
        }, stop).ConfigureAwait(false);
    }

    private async Task ApplyLatest(Session session, CancellationToken stop)
    {
        Work? work = Volatile.Read(ref _latest);
        if (ReferenceEquals(work, session.Active) && (work is not null || session.Document is null)) return;
        if (work is not null && !SameDirectory(session.Cwd, work.Cwd)) return;

        foreach (int id in session.Pending.Keys)
            await Notify(session, "$/cancelRequest", new { id }, stop).ConfigureAwait(false);
        session.Pending.Clear();
        session.CancelDiagnosticsWait();
        session.Stage = ActionStage.None;
        session.Edits.Clear();

        bool hasText = work is not null && !string.IsNullOrWhiteSpace(work.Request.Text);
        bool analyze = work is not null && (work.Diagnostics || work.Edit is FixSelection);
        bool sameDocument = hasText && session.Document is not null && session.Document.Text == work!.Request.Text
            && session.DiagnosticsEnabled == analyze;
        if (!sameDocument && session.Document is { } previous)
        {
            await Notify(session, "textDocument/didClose", new { textDocument = new { uri = previous.Uri } }, stop).ConfigureAwait(false);
            session.Document = null;
            session.RawDiagnostics = default;
        }

        Insights? previousSnapshot = sameDocument ? session.Snapshot : null;
        session.Active = null;
        session.Snapshot = null;
        if (!hasText || work is null || !ReferenceEquals(work, Volatile.Read(ref _latest))) return;

        if (session.DiagnosticsEnabled != analyze)
        {
            await Notify(session, "workspace/didChangeConfiguration", new
            {
                settings = new { powershell = new { analyzeOpenDocumentsOnly = true, scriptAnalysis = new { enable = analyze } } }
            }, stop).ConfigureAwait(false);
            session.DiagnosticsEnabled = analyze;
        }
        if (session.Document is null)
        {
            var opened = new LanguageDocument($"untitled:SuperPwsh-{++session.NextId}.ps1", work.Request.Text);
            session.Document = opened;
            await Notify(session, "textDocument/didOpen", new
            {
                textDocument = new { uri = opened.Uri, languageId = "powershell", version = 1, text = opened.Text }
            }, stop).ConfigureAwait(false);
        }

        LanguageDocument document = session.Document;
        session.Active = work;
        session.Snapshot = new Insights(work.Request.Text, work.Request.Cursor, work.Request.Revision,
            work.Tokens ? previousSnapshot?.Tokens ?? [] : [], work.Diagnostics ? previousSnapshot?.Diagnostics ?? [] : [],
            "", "", null);
        if (work.Edit is not null)
        {
            await BeginActions(session, work, stop).ConfigureAwait(false);
            return;
        }
        if (previousSnapshot is not null) Publish(session);

        var textDocument = new { uri = document.Uri };
        int cursor = Math.Clamp(work.Request.Cursor, 0, document.Text.Length);
        var position = document.Position(cursor);
        await Request(session, "textDocument/completion", new { textDocument, position, context = new { triggerKind = 1 } }, stop).ConfigureAwait(false);
        if (work.Tokens && session.Legend.Length != 0)
            await Request(session, "textDocument/semanticTokens/full", new { textDocument }, stop).ConfigureAwait(false);
        if (work.Tooltips)
        {
            await Request(session, "textDocument/hover", new { textDocument, position }, stop).ConfigureAwait(false);
            int signatureOffset = cursor;
            while (signatureOffset > 0 && document.Text[signatureOffset - 1] is ' ' or '\t') signatureOffset--;
            await Request(session, "textDocument/signatureHelp", new { textDocument, position = document.Position(signatureOffset) }, stop)
                .ConfigureAwait(false);
        }
    }

    private async Task Receive(Session session, JsonElement message, CancellationToken stop)
    {
        JsonElement id = message.Field("id");
        string method = message.Field("method").String();
        JsonElement parameters = message.Field("params");
        if (method.Length != 0 && id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            if (method == "workspace/configuration")
            {
                var settings = parameters.Field("items").Elements().Select(item => item.Field("section").String() switch
                {
                    "powershell.rename" when session.Stage == ActionStage.Rename && session.Active?.Edit is RenameSymbol
                        && ReferenceEquals(session.Active, Volatile.Read(ref _latest)) => new { acceptDisclaimer = true, createParameterAlias = false },
                    _ => null
                }).ToArray();
                await session.Connection.Send(new { jsonrpc = "2.0", id, result = settings }, stop).ConfigureAwait(false);
            }
            else
                await session.Connection.Send(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found." } },
                    stop).ConfigureAwait(false);
            return;
        }

        if (method == "textDocument/publishDiagnostics")
        {
            if (session.Document is { } open && parameters.Field("uri").String() == open.Uri)
            {
                session.RawDiagnostics = parameters.Field("diagnostics");
                if (session.Active is { } work && ReferenceEquals(work, Volatile.Read(ref _latest)) && session.Snapshot is { } previous)
                {
                    if (work.Diagnostics)
                        session.Snapshot = previous with { Diagnostics = LanguageResults.Diagnostics(parameters, open) };
                    if (session.Stage == ActionStage.AwaitingDiagnostics)
                        await SendFixes(session, stop).ConfigureAwait(false);
                    if (work.Edit is null) Publish(session);
                }
            }
            return;
        }

        if (!session.Pending.Remove(id.Number(), out string? request)) return;
        JsonElement failure = message.Field("error");
        if (failure.ValueKind == JsonValueKind.Object)
        {
            string error = failure.Field("message").String();
            if (request == "initialize") throw new InvalidDataException($"PowerShell Editor Services rejected initialization. {error}");
            Trace.TraceWarning("PowerShell Editor Services {0}: {1}", request, error);
            if (session.Active?.Edit is null) return;
        }

        JsonElement result = message.Field("result");
        if (request == "initialize")
        {
            if (result.ValueKind != JsonValueKind.Object) throw new InvalidDataException("PowerShell Editor Services sent an invalid initialization response.");
            session.Startup.Cancel();
            session.Legend = result.Field("capabilities").Field("semanticTokensProvider").Field("legend").Field("tokenTypes")
                .Elements().Select(token => token.String()).ToArray();
            await Notify(session, "initialized", new { }, stop).ConfigureAwait(false);
            session.Ready = true;
            Volatile.Write(ref _status, "Ready");
            await ApplyLatest(session, stop).ConfigureAwait(false);
            return;
        }

        if (session.Active is not { } active || !ReferenceEquals(active, Volatile.Read(ref _latest))
            || session.Document is not { } document || session.Snapshot is not { } snapshot) return;
        if (active.Edit is not null)
        {
            await ReceiveActions(session, request, result, stop).ConfigureAwait(false);
            return;
        }
        session.Snapshot = request switch
        {
            "textDocument/semanticTokens/full" => snapshot with { Tokens = LanguageResults.Tokens(result, document, session.Legend) },
            "textDocument/hover" => snapshot with { Hover = LanguageResults.Hover(result) },
            "textDocument/signatureHelp" => snapshot with { Signature = LanguageResults.Signature(result) },
            "textDocument/completion" => snapshot with { Completion = LanguageResults.Completion(result, document, active.Request) },
            _ => snapshot
        };
        Publish(session);
    }

    private async Task BeginActions(Session session, Work work, CancellationToken stop)
    {
        LanguageDocument document = session.Document!;
        if (work.Edit is RenameSymbol rename)
        {
            session.Stage = ActionStage.Rename;
            await Request(session, "textDocument/rename", new
            {
                textDocument = new { uri = document.Uri },
                position = document.Position(Math.Clamp(work.Request.Cursor, 0, document.Text.Length)),
                newName = rename.Name
            }, stop).ConfigureAwait(false);
            return;
        }

        if (session.RawDiagnostics.ValueKind == JsonValueKind.Array)
        {
            await SendFixes(session, stop).ConfigureAwait(false);
            return;
        }

        session.Stage = ActionStage.AwaitingDiagnostics;
        session.DiagnosticsWait = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _ = Task.Delay(TimeSpan.FromSeconds(3), session.DiagnosticsWait.Token).ContinueWith(
            _ => _signals.Writer.TryWrite(new DiagnosticsDeadline(session, work)), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private async Task SendFixes(Session session, CancellationToken stop)
    {
        if (session.Active is not { Edit: FixSelection selection } work
            || !ReferenceEquals(work, Volatile.Read(ref _latest))) return;
        session.CancelDiagnosticsWait();

        LanguageDocument document = session.Document!;
        int first = Math.Min(selection.Start, selection.End);
        int last = Math.Max(selection.Start, selection.End);
        if (first == last)
        {
            while (first > 0 && document.Text[first - 1] is not ('\n' or '\r')) first--;
            while (last < document.Text.Length && document.Text[last] is not ('\n' or '\r')) last++;
        }
        JsonElement[] diagnostics = session.RawDiagnostics.Elements()
            .Where(item => document.Range(item.Field("range")) is { } range
                && range.Start <= last && range.Start + range.Length >= first)
            .Take(128).ToArray();
        session.Stage = ActionStage.Fixes;
        await Request(session, "textDocument/codeAction", new
        {
            textDocument = new { uri = document.Uri },
            range = new { start = document.Position(first), end = document.Position(last) },
            context = new { diagnostics, triggerKind = 1 }
        }, stop).ConfigureAwait(false);
    }

    private async Task ReceiveActions(Session session, string method, JsonElement result, CancellationToken stop)
    {
        LanguageDocument document = session.Document!;
        if (session.Stage == ActionStage.Fixes && method == "textDocument/codeAction")
        {
            session.Edits.AddRange(LanguageActions.CodeActions(result, document));
            session.Stage = ActionStage.Formatting;
            await Request(session, "textDocument/formatting", new
            {
                textDocument = new { uri = document.Uri },
                options = new { tabSize = 4, insertSpaces = true }
            }, stop).ConfigureAwait(false);
            return;
        }

        if (session.Stage == ActionStage.Formatting && method == "textDocument/formatting")
        {
            if (LanguageActions.Format(result, document) is { } format) session.Edits.Add(format);
        }
        else if (session.Stage == ActionStage.Rename && method == "textDocument/rename" && session.Active?.Edit is RenameSymbol rename)
        {
            if (LanguageActions.Rename(result, document, rename.Name) is { } edit) session.Edits.Add(edit);
        }
        else return;

        session.Stage = ActionStage.Complete;
        CompletionRequest request = session.Active!.Request;
        session.Snapshot = session.Snapshot! with
        {
            Actions = new CompletionSnapshot(request.Revision, request.Text, request.Cursor, 0, request.Text.Length,
                session.Edits.DistinctBy(item => item.CompletionText, StringComparer.Ordinal).ToArray())
        };
        Publish(session);
    }

    private void Publish(Session session)
    {
        if (session.Active is not { } active || !ReferenceEquals(active, Volatile.Read(ref _latest)) || session.Snapshot is null)
            return;
        Volatile.Write(ref _publishingThread, Environment.CurrentManagedThreadId);
        try { active.Publish(session.Snapshot); }
        catch (Exception ex) { Trace.TraceError("PowerShell Editor Services publication failed: {0}", ex); }
        finally { Volatile.Write(ref _publishingThread, 0); }
    }

    private static bool SameDirectory(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static Task Notify(Session session, string method, object parameters, CancellationToken stop) =>
        session.Connection.Send(new { jsonrpc = "2.0", method, @params = parameters }, stop);

    private static Task Request(Session session, string method, object parameters, CancellationToken stop)
    {
        int id = ++session.NextId;
        session.Pending.Add(id, method);
        return session.Connection.Send(new { jsonrpc = "2.0", id, method, @params = parameters }, stop);
    }

    private void StopAtProcessExit(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Volatile.Write(ref _latest, null);
            _signals.Writer.TryComplete();
        }
        AppDomain.CurrentDomain.ProcessExit -= StopAtProcessExit;
        _stop.Cancel();
        try
        {
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref _publishingThread))
                _worker.GetAwaiter().GetResult();
        }
        finally { _stop.Dispose(); }
    }
}
