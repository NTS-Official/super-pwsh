param(
    [Parameter(Mandatory)][string] $ServerScript,
    [string] $AssemblyPath = (Join-Path $PSScriptRoot '../bin/Debug/SuperPwsh/SuperPwsh.dll')
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;

public static class LanguageIntegration
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run(Assembly assembly, string serverScript, string cwd)
    {
        Type language = assembly.GetType("SuperPwsh.LanguageService", true);
        Type optionsType = assembly.GetType("SuperPwsh.EditorOptions", true);
        Type requestType = assembly.GetType("SuperPwsh.CompletionRequest", true);
        Type insightsType = assembly.GetType("SuperPwsh.Insights", true);
        object options = Activator.CreateInstance(optionsType, true);
        using var service = (IDisposable)Activator.CreateInstance(language, Members, null, new object[] { serverScript }, null);
        var results = Channel.CreateUnbounded<object>();
        object publish = typeof(LanguageIntegration).GetMethod(nameof(Collector), BindingFlags.NonPublic | BindingFlags.Static)
            .MakeGenericMethod(insightsType).Invoke(null, new object[] { results.Writer });
        MethodInfo update = language.GetMethod("Update", Members);
        MethodInfo requestActions = language.GetMethod("RequestActions", Members);
        MethodInfo requestRename = language.GetMethod("RequestRename", Members);
        CheckInvalidEdits(assembly);

        void Send(long version, string text, string directory, int? cursor = null)
        {
            object request = Activator.CreateInstance(requestType, Members, null,
                new object[] { text, cursor ?? text.Length, version, false, null }, null);
            update.Invoke(service, new[] { request, directory, options, publish });
        }

        object Expect(long version, Func<object, bool> success, string feature)
        {
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var seen = new List<string>();
            try
            {
                while (true)
                {
                    object next = results.Reader.ReadAsync(time.Token).AsTask().GetAwaiter().GetResult();
                    long revision = (long)Property(next, "Revision");
                    if (revision > version) throw new InvalidOperationException($"Unexpected revision {revision} in {feature}.");
                    if (revision != version) continue;
                    if (success(next)) return next;
                    seen.Add($"tokens={ArrayProperty(next, "Tokens").Length}, diagnostics={ArrayProperty(next, "Diagnostics").Length}, hover={Property(next, "Hover")}, signature={Property(next, "Signature")}, completions={Completions(next).Count()}");
                }
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Waiting for {feature}. Server status: {Property(service, "Status")}. Updates: {string.Join(" | ", seen)}");
            }
        }

        Send(1, "Get-Chil", cwd);
        Expect(1, value => Completions(value).Any(item => (string)Property(item, "CompletionText") == "Get-ChildItem"), "command completion");

        Send(2, "Get-ChildItem -Path ", cwd);
        Expect(2, value => ((string)Property(value, "Signature")).StartsWith("Get-ChildItem", StringComparison.Ordinal)
            && ArrayProperty(value, "Tokens").Length > 0
            && Property(value, "Completion") != null, "cumulative signature, tokens and completion");

        Send(3, "Get-ChildItem -Path .", cwd, 6);
        Expect(3, value => ((string)Property(value, "Hover")).Contains("Get-ChildItem", StringComparison.OrdinalIgnoreCase), "hover");

        Send(4, "if (", cwd);
        Expect(4, value => ArrayProperty(value, "Diagnostics").Length > 0, "syntax diagnostics");

        const string draft = "gci\nif($true){'文字😀'}";
        object editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { draft, 1, 5L, false, null }, null);
        requestActions.Invoke(service, new object[] { editRequest, cwd, options, 0, 3, publish });
        object edited = Expect(5, value => Property(value, "Actions") != null, "alias quick fix and formatting");
        if (Actions(edited).Count() != 2
            || !Actions(edited).Any(item => ((string)Property(item, "CompletionText")).StartsWith("Get-ChildItem", StringComparison.Ordinal))
            || !Actions(edited).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
                .Contains("\n{", StringComparison.Ordinal)))
            throw new InvalidOperationException("PSES provided unexpected alias fix or formatting edits: "
                + string.Join(" | ", Actions(edited).Select(item => $"{Property(item, "ListItemText")}: [{Property(item, "CompletionText")}]")));

        const string rename = "$before = '文字😀'\nWrite-Output $before";
        editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { rename, 3, 6L, false, null }, null);
        requestRename.Invoke(service, new object[] { editRequest, cwd, options, "after", publish });
        object renamed = Expect(6, value => Property(value, "Actions") != null, "variable rename");
        if (!Actions(renamed).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
            == "$after = '文字😀'\nWrite-Output $after"))
            throw new InvalidOperationException("PSES did not rename all current-input references.");

        const string function = "function Get-Before { 'hello' }\nGet-Before";
        editRequest = Activator.CreateInstance(requestType, Members, null,
            new object[] { function, function.IndexOf("Get-Before", StringComparison.Ordinal) + 2, 7L, false, null }, null);
        requestRename.Invoke(service, new object[] { editRequest, cwd, options, "Get-After", publish });
        object functionRename = Expect(7, value => Property(value, "Actions") != null, "function rename");
        if (!Actions(functionRename).Any(item => ((string)Property(item, "CompletionText")).ReplaceLineEndings("\n")
            == function.Replace("Get-Before", "Get-After")))
            throw new InvalidOperationException("PSES did not rename the function and its invocation.");

        language.GetMethod("Clear", Members).Invoke(service, null);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("super-pwsh-language-test-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "super-pwsh-target.txt"), "");
            Send(8, "Get-Item ./super-pwsh-tar", directory.FullName);
            Expect(8, value => Completions(value).Any(item => ((string)Property(item, "CompletionText"))
                .Contains("super-pwsh-target.txt", StringComparison.Ordinal)), "completion in the new working directory");

            optionsType.GetProperty("SemanticHighlighting", Members).SetValue(options, false);
            optionsType.GetProperty("Diagnostics", Members).SetValue(options, false);
            optionsType.GetProperty("ShowTooltips", Members).SetValue(options, false);
            language.GetMethod("Restart", Members).Invoke(service, null);
            Send(9, "Get-Chil", directory.FullName);
            Expect(9, value => Completions(value).Any() && ArrayProperty(value, "Tokens").Length == 0
                && ArrayProperty(value, "Diagnostics").Length == 0 && (string)Property(value, "Hover") == ""
                && (string)Property(value, "Signature") == "", "restart and disabled options");
        }
        finally
        {
            service.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static object Collector<T>(ChannelWriter<object> writer) => new Action<T>(value => writer.TryWrite(value));

    private static void CheckInvalidEdits(Assembly assembly)
    {
        const string uri = "untitled:current.ps1";
        Type documentType = assembly.GetType("SuperPwsh.LanguageDocument", true);
        object document = Activator.CreateInstance(documentType, Members, null, new object[] { uri, "abc😀xyz" }, null);
        MethodInfo rename = assembly.GetType("SuperPwsh.LanguageActions", true)
            .GetMethod("Rename", BindingFlags.NonPublic | BindingFlags.Static);
        object Edit(int first, int last) => new
        {
            range = new { start = new { line = 0, character = first }, end = new { line = 0, character = last } },
            newText = "replacement"
        };
        foreach (var changes in new[]
        {
            new Dictionary<string, object[]> { [uri] = new[] { Edit(0, 1) }, ["file:///C:/another.ps1"] = new[] { Edit(0, 1) } },
            new Dictionary<string, object[]> { [uri] = new[] { Edit(0, 2), Edit(1, 3) } },
            new Dictionary<string, object[]> { [uri] = new[] { Edit(4, 5) } },
        })
        {
            JsonElement reply = JsonSerializer.SerializeToElement(new { changes });
            if (rename.Invoke(null, new object[] { reply, document, "replacement" }) != null)
                throw new InvalidOperationException("Accepted cross-document, overlapping or invalid UTF-16 edits.");
        }
    }

    private static object Property(object instance, string name) => instance.GetType().GetProperty(name, Members).GetValue(instance);

    private static Array ArrayProperty(object instance, string name) => (Array)Property(instance, name);

    private static IEnumerable<object> Completions(object result) => Property(result, "Completion") is object snapshot
        ? ((System.Collections.IEnumerable)Property(snapshot, "Items")).Cast<object>() : Enumerable.Empty<object>();

    private static IEnumerable<object> Actions(object result) => Property(result, "Actions") is object snapshot
        ? ((System.Collections.IEnumerable)Property(snapshot, "Items")).Cast<object>() : Enumerable.Empty<object>();
}
'@

[LanguageIntegration]::Run($assembly, (Resolve-Path -LiteralPath $ServerScript).Path, $PSScriptRoot)
Write-Output 'PowerShell Editor Services integration passed.'
