namespace SuperPwsh;

internal sealed record Ink(int Start, int Length, string Kind);
internal sealed record Issue(int Start, int Length, string Message, int Severity);
internal sealed record Insights(string Text, int Cursor, long Revision, Ink[] Tokens, Issue[] Diagnostics,
                                string Hover, string Signature, CompletionSnapshot? Completion)
{
    internal CompletionSnapshot? Actions { get; init; }
}
internal sealed record DisplayHints(Ink[] Tokens, Issue[] Diagnostics, string Hover, string Signature,
                                    bool Expanded, string Prediction);
