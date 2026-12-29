namespace SuperPwsh

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Linq
open System.Management.Automation
open System.Management.Automation.Language
open System.Runtime.InteropServices
open System.Text

module internal LocalCommands =
    let Read(document: CompletionRequest) =
        let tree, _, errors = Parser.ParseInput(document.Text)
        let issues =
            errors |> Array.map (fun error ->
                { Start = error.Extent.StartOffset; Length = error.Extent.EndOffset - error.Extent.StartOffset
                  Message = error.Message; Severity = 1 })
        let colors = ResizeArray<Ink>()
        let mutable hover, signature = "", ""
        try
            let host = ScriptBlock.Create("$ExecutionContext").Invoke().[0].BaseObject :?> EngineIntrinsics
            let functions =
                tree.FindAll((fun node -> node :? FunctionDefinitionAst), true)
                |> Seq.map (fun node -> (node :?> FunctionDefinitionAst).Name)
                |> fun names -> HashSet<string>(names, StringComparer.OrdinalIgnoreCase)
            let commands = tree.FindAll((fun node -> node :? CommandAst), true).Cast<CommandAst>().Take(96)
            for command in commands do
                let name = command.GetCommandName()
                if not (String.IsNullOrEmpty(name) || name.StartsWith(@"\\") || name.StartsWith("//")) then
                    let extent = command.CommandElements[0].Extent
                    let resolved = host.InvokeCommand.GetCommand(name, CommandTypes.All)
                    let kind = if not (isNull resolved) || functions.Contains(name) then "validCommand" else "invalidCommand"
                    colors.Add({ Start = extent.StartOffset; Length = extent.EndOffset - extent.StartOffset; Kind = kind })
                    let finish = command.Extent.EndOffset
                    if not (isNull resolved) && document.Cursor >= extent.StartOffset &&
                       (document.Cursor <= finish || document.Text.AsSpan(finish, document.Cursor - finish).Trim().IsEmpty) then
                        hover <-
                            match resolved with
                            | :? AliasInfo as alias -> $"{alias.Name} → {alias.Definition}"
                            | :? ApplicationInfo as app -> app.Path
                            | _ -> $"{resolved.CommandType}  {resolved.Name}  {resolved.Source}"
                        match resolved with
                        | :? FunctionInfo as fn ->
                            match fn.ScriptBlock.Ast with
                            | :? ScriptBlockAst as body when not (isNull body.ParamBlock) ->
                                let parameters = body.ParamBlock.Parameters |> Seq.map (fun p -> "-" + p.Name.VariablePath.UserPath)
                                signature <- name + " " + String.concat " " parameters
                            | _ -> ()
                        | _ -> ()
                        let parameter = command.CommandElements.OfType<CommandParameterAst>().LastOrDefault(fun p -> p.Extent.StartOffset <= document.Cursor)
                        if not (isNull parameter) && (resolved :? CmdletInfo || resolved :? FunctionInfo) && not (isNull resolved.Parameters) then
                            match resolved.Parameters.TryGetValue(parameter.ParameterName) with
                            | true, metadata -> hover <- $"-{metadata.Name}  <{metadata.ParameterType.Name}>"
                            | _ -> ()
        with error when (error :? RuntimeException || error :? InvalidOperationException || error :? ArgumentException ||
                         error :? IOException || error :? UnauthorizedAccessException) ->
            Trace.TraceWarning("Session symbols: {0}", error.GetType().Name)
        { Insights.Empty(document) with Tokens = colors.ToArray(); Diagnostics = issues; Hover = hover; Signature = signature }

[<Sealed; AbstractClass>]
type internal LocalRefactors private () =
    static let quote text = "'" + CodeGeneration.EscapeSingleQuotedStringContent(text) + "'"

    static let parameterTable (command: CommandAst) =
        let elements = command.CommandElements
        let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let table = StringBuilder()
        let rec append index =
            if index >= elements.Count then Some(table.ToString())
            else
                match elements[index], elements[index + 1] with
                | (:? CommandParameterAst as parameter), (:? ConstantExpressionAst as value)
                    when isNull parameter.Argument && Seq.forall Char.IsLetterOrDigit parameter.ParameterName &&
                         names.Add(parameter.ParameterName) ->
                    let expression =
                        match value with
                        | :? StringConstantExpressionAst as bare when bare.StringConstantType = StringConstantType.BareWord -> quote bare.Value
                        | _ -> value.Extent.Text
                    table.Append("    ").Append(parameter.ParameterName).Append(" = ").Append(expression).Append('\n') |> ignore
                    append (index + 2)
                | _ -> None
        if elements.Count < 5 || elements.Count % 2 = 0 then None else append 1

    static member ForSelection(request: CompletionRequest, start: int, finish: int, [<Optional>] messages: UiText) =
        let ui = if isNull messages then UiText.Auto else messages
        let items = ResizeArray<CompletionItem>()
        let text = request.Text
        let tree, tokens, errors = Parser.ParseInput(text)
        let target (node: Ast) = node.Extent.StartOffset <= start && node.Extent.EndOffset >= finish
        if errors.Length = 0 then
            match tree.Find((fun node -> node :? StringConstantExpressionAst && target node), true) with
            | :? StringConstantExpressionAst as literal
                when (literal.StringConstantType = StringConstantType.DoubleQuoted || literal.StringConstantType = StringConstantType.SingleQuoted) &&
                     not (Seq.exists Char.IsControl literal.Value) ->
                let quoted =
                    if literal.StringConstantType = StringConstantType.DoubleQuoted then quote literal.Value
                    else "\"" + literal.Value.Replace("`", "``").Replace("$", "`$").Replace("\"", "`\"") + "\""
                let changed = text.Substring(0, literal.Extent.StartOffset) + quoted + text.Substring(literal.Extent.EndOffset)
                let reparsed, _, issues = Parser.ParseInput(changed)
                let sameLiteral (node: Ast) =
                    match node with
                    | :? StringConstantExpressionAst as value ->
                        value.Extent.StartOffset = literal.Extent.StartOffset && value.Extent.Text = quoted && value.Value = literal.Value
                    | _ -> false
                if issues.Length = 0 && not (isNull (reparsed.Find(sameLiteral, true))) then
                    items.Add(CompletionItem(changed, ui["ConvertQuotes"], ui["PreserveValue"], CompletionResultType.Text))
            | _ -> ()
            if not (isNull tree.EndBlock) && tree.EndBlock.Statements.Count = 1 then
                match tree.EndBlock.Statements[0] with
                | :? PipelineAst as pipeline when pipeline.PipelineElements.Count = 1 ->
                    match pipeline.PipelineElements[0] with
                    | :? CommandAst as command when target command && not (isNull (command.GetCommandName())) &&
                                                    command.GetCommandName().Contains('-') && command.InvocationOperator = TokenKind.Unknown &&
                                                    command.Redirections.Count = 0 && text.Trim() = command.Extent.Text &&
                                                    not (Array.exists (fun (token: Token) -> token.Kind = TokenKind.Comment) tokens) ->
                        match parameterTable command with
                        | Some table ->
                            let changed = "$commandParams = @{\n" + table + "}\n" + command.CommandElements[0].Extent.Text + " @commandParams"
                            items.Add(CompletionItem(changed, ui["SplatParameters"], ui["CreateParams"], CompletionResultType.Text))
                        | None -> ()
                    | _ -> ()
                | _ -> ()
        CompletionSnapshot(request.Revision, text, request.Cursor, 0, text.Length, items)
