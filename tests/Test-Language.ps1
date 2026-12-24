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

        language.GetMethod("Clear", Members).Invoke(service, null);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("super-pwsh-language-test-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "super-pwsh-target.txt"), "");
            Send(5, "Get-Item ./super-pwsh-tar", directory.FullName);
            Expect(5, value => Completions(value).Any(item => ((string)Property(item, "CompletionText"))
                .Contains("super-pwsh-target.txt", StringComparison.Ordinal)), "completion in the new working directory");

            optionsType.GetProperty("SemanticHighlighting", Members).SetValue(options, false);
            optionsType.GetProperty("Diagnostics", Members).SetValue(options, false);
            optionsType.GetProperty("ShowTooltips", Members).SetValue(options, false);
            language.GetMethod("Restart", Members).Invoke(service, null);
            Send(6, "Get-Chil", directory.FullName);
            Expect(6, value => Completions(value).Any() && ArrayProperty(value, "Tokens").Length == 0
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

    private static object Property(object instance, string name) => instance.GetType().GetProperty(name, Members).GetValue(instance);

    private static Array ArrayProperty(object instance, string name) => (Array)Property(instance, name);

    private static IEnumerable<object> Completions(object result) => Property(result, "Completion") is object snapshot
        ? ((System.Collections.IEnumerable)Property(snapshot, "Items")).Cast<object>() : Enumerable.Empty<object>();
}
'@

[LanguageIntegration]::Run($assembly, (Resolve-Path -LiteralPath $ServerScript).Path, $PSScriptRoot)
Write-Output 'PowerShell Editor Services integration passed.'
