using System.Management.Automation;
using System.Management.Automation.Language;

namespace SuperPwsh;

internal static class LocalCommands
{
    internal static Insights Read(CompletionRequest document)
    {
        var tree = Parser.ParseInput(document.Text, out _, out var errors);
        var issues = errors.Select(error => new Issue(error.Extent.StartOffset,
            error.Extent.EndOffset - error.Extent.StartOffset, error.Message, 1)).ToArray();
        var colors = new List<Ink>();
        string hover = "", signature = "";
        try
        {
            var host = (EngineIntrinsics)ScriptBlock.Create("$ExecutionContext").Invoke()[0].BaseObject;
            var functions = tree.FindAll(node => node is FunctionDefinitionAst, true)
                .Cast<FunctionDefinitionAst>().Select(function => function.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var command in tree.FindAll(node => node is CommandAst, true).Cast<CommandAst>().Take(96))
            {
                if (command.GetCommandName() is not { Length: > 0 } name || name.StartsWith(@"\\") || name.StartsWith("//")) continue;
                var extent = command.CommandElements[0].Extent;
                var resolved = host.InvokeCommand.GetCommand(name, CommandTypes.All);
                colors.Add(new Ink(extent.StartOffset, extent.EndOffset - extent.StartOffset,
                    resolved != null || functions.Contains(name) ? "validCommand" : "invalidCommand"));
                if (resolved == null || document.Cursor < extent.StartOffset ||
                    document.Cursor > command.Extent.EndOffset && !document.Text.AsSpan(command.Extent.EndOffset,
                        document.Cursor - command.Extent.EndOffset).Trim().IsEmpty) continue;
                hover = resolved switch
                {
                    AliasInfo alias => $"{alias.Name} → {alias.Definition}",
                    ApplicationInfo app => app.Path,
                    _ => $"{resolved.CommandType}  {resolved.Name}  {resolved.Source}"
                };
                if (resolved is FunctionInfo function && function.ScriptBlock.Ast is ScriptBlockAst body &&
                    body.ParamBlock is { } parameters)
                    signature = name + " " + string.Join(" ", parameters.Parameters.Select(param => "-" + param.Name.VariablePath.UserPath));
                var parameter = command.CommandElements.OfType<CommandParameterAst>()
                    .LastOrDefault(item => item.Extent.StartOffset <= document.Cursor);
                if (parameter != null && resolved is CmdletInfo or FunctionInfo &&
                    resolved.Parameters?.TryGetValue(parameter.ParameterName, out var metadata) == true)
                    hover = $"-{metadata.Name}  <{metadata.ParameterType.Name}>";
            }
        }
        catch (Exception error) when (error is RuntimeException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Session symbols: {0}", error.GetType().Name); }
        return new(document.Text, document.Cursor, document.Revision, colors.ToArray(), issues, hover, signature, null);
    }
}
