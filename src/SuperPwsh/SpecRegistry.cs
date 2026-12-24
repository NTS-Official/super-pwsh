using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuperPwsh;

internal class CliNode
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string[] Aliases { get; init; } = [];
    public string? Argument { get; init; }
    public bool ShowPathsOnEmpty { get; init; } = true;
    public bool StopAtPositional { get; init; }
    public CliPositional[] Positionals { get; init; } = [];
    public CliNode[] Subcommands { get; init; } = [];
    public CliOption[] Options { get; init; } = [];
    internal Dictionary<string, CliNode> Children { get; set; } = null!;
    internal Dictionary<string, CliFlag> Flags { get; set; } = null!;
    internal CliFlag[] EffectiveOptions { get; set; } = [];
    internal bool SlashOptions { get; set; }
}

internal sealed class CliSpec : CliNode
{
    public required int Version { get; init; }
    public bool IgnoreCase { get; init; }
    public bool ExecutableOnly { get; init; }
    internal StringComparison Comparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

internal class CliValue
{
    public string Description { get; init; } = "";
    public string? Value { get; init; }
    public string[] Choices { get; init; } = [];
    internal bool TakesValue => Value != null || Choices.Length != 0;
}

internal sealed class CliPositional : CliValue
{
    public bool Repeatable { get; init; }
}

internal sealed class CliOption : CliValue
{
    public required string Name { get; init; }
    public string[] Aliases { get; init; } = [];
    public bool Global { get; init; }
    public bool Repeatable { get; init; } = true;
    public string[] Excludes { get; init; } = [];
    internal IEnumerable<string> Spellings => Aliases.Prepend(Name);
    internal static string Key(string spelling) => spelling.TrimEnd('=', ':');
}

internal sealed record CliFlag(string Spelling, CliOption Option)
{
    internal bool AttachedOnly => Spelling[^1] is '=' or ':';
    internal bool SeparateValue => Spelling[^1] == '=' && char.IsAsciiLetterOrDigit(Spelling[0]);
}

public sealed record SpecInfo(string Name, string Source, bool Enabled);

internal sealed class SpecRegistry
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 32 };
    internal static readonly IReadOnlyDictionary<string, CliSpec> BuiltIns = LoadBuiltIns();
    private readonly Dictionary<string, CliSpec> _custom = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyDictionary<string, CliSpec> Snapshot(EditorOptions options)
    {
        var map = new Dictionary<string, CliSpec>(StringComparer.OrdinalIgnoreCase);
        if (!options.SpecCompletion) return map;
        foreach (string name in options.BuiltInSpecs.Contains("*") ? BuiltIns.Keys : options.BuiltInSpecs)
            map.Add(name, BuiltIns[name]);
        foreach (var (name, spec) in _custom) map[name] = spec;
        foreach (var spec in map.Values.ToArray())
            foreach (string alias in spec.Aliases)
                map.TryAdd(alias, spec);
        return map;
    }
    internal SpecInfo[] List(EditorOptions o) => BuiltIns.Keys.Concat(_custom.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).Select(n => new SpecInfo(n, _custom.ContainsKey(n) ? "Session" : "BuiltIn",
            o.SpecCompletion && (_custom.ContainsKey(n) || o.BuiltInSpecs.Contains("*") ||
                o.BuiltInSpecs.Contains(n,StringComparer.OrdinalIgnoreCase)))).ToArray();
    internal void Register(string json, bool force)
    {
        CliSpec spec = Parse(json);
        if (!force && (BuiltIns.ContainsKey(spec.Name) || _custom.ContainsKey(spec.Name))) throw new ArgumentException($"Spec '{spec.Name}' already exists. Use -Force to replace it in this session.");
        if (!_custom.ContainsKey(spec.Name) && _custom.Count >= 256) throw new ArgumentException("Maximum 256 session specs.");
        _custom[spec.Name] = spec;
    }
    internal void Remove(string name)
    {
        if (!_custom.Remove(name)) throw new ArgumentException($"No session spec '{name}'. Use BuiltInSpecs to select built-ins.");
    }
    private static IReadOnlyDictionary<string,CliSpec> LoadBuiltIns()
    {
        var specs = new Dictionary<string,CliSpec>(StringComparer.OrdinalIgnoreCase);
        var asm = typeof(SpecRegistry).Assembly;
        foreach (string res in asm.GetManifestResourceNames().Where(s => s.StartsWith("SuperPwsh.Specs.", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream(res)!);
            var spec = Parse(reader.ReadToEnd()); specs.Add(spec.Name, spec);
        }
        return specs;
    }
    private static CliSpec Parse(string json)
    {
        if (json.Length > 262144) throw new ArgumentException("Spec exceeds 256 Ki UTF-16 units.");
        var spec = JsonSerializer.Deserialize<CliSpec>(json, Json) ?? throw new ArgumentException("Expected a spec object.");
        if (spec.Version != 1) throw new ArgumentException("Expected spec version 1.");
        int budget = 4096;
        var comparer = spec.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static bool Word(string? s) => s is {Length: > 0 and <= 80} && char.IsAsciiLetterOrDigit(s[0]) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        static bool CommandWord(string? s) => Word(s) || (s is { Length: > 1 } && s[0] == '/' && Word(s[1..]));
        static bool Printable(string? s) => s is {Length: <= 256} && !s.Any(char.IsControl);
        static bool OptionSpelling(string? spelling)
        {
            if (spelling is not { Length: > 1 }) return false;
            string name = CliOption.Key(spelling);
            if (spelling.Length - name.Length > 1) return false;
            if (spelling[0] is not ('-' or '/')) return spelling[^1] == '=' && Word(name);
            string stem = name[(name.StartsWith("--", StringComparison.Ordinal) ? 2 : 1)..];
            return stem == "?" || (stem.Length <= 80 && stem.Split(':').All(Word));
        }
        bool ValidValue(CliValue? value)
        {
            if (value == null || !Printable(value.Description) || value.Value is not (null or "text" or "native" or "path") ||
                value.Choices == null || (value.Value != null && value.Choices.Length > 0)) return false;
            budget -= 1 + value.Choices.Length;
            return budget >= 0 && value.Choices.All(v => Printable(v) && v.Length > 0) &&
                value.Choices.Distinct(comparer).Count() == value.Choices.Length;
        }
        void Visit(CliNode? node, int depth, IReadOnlyList<CliFlag> inherited)
        {
            if (--budget < 0 || depth > 8 || node == null || !(depth == 0 ? Word(node.Name) : CommandWord(node.Name)) || !Printable(node.Description) ||
                node.Argument is not (null or "native" or "path") || node.Options == null || node.Subcommands == null ||
                node.Positionals == null || node.Aliases == null || node.Aliases.Any(alias => !(depth == 0 ? Word(alias) : CommandWord(alias))))
                throw new ArgumentException("Invalid command node, description, argument provider, or spec size.");
            budget -= node.Aliases.Length;
            if (budget < 0 || node.Aliases.Prepend(node.Name).Distinct(comparer).Count() != node.Aliases.Length + 1)
                throw new ArgumentException($"Invalid aliases for '{node.Name}'.");
            if (!node.ShowPathsOnEmpty && node.Argument != "path" && node.Positionals.FirstOrDefault()?.Value != "path")
                throw new ArgumentException($"showPathsOnEmpty:false requires a path argument on '{node.Name}'.");
            for (int index = 0; index < node.Positionals.Length; index++)
            {
                var positional = node.Positionals[index];
                if (!ValidValue(positional) || !positional.TakesValue || (positional.Repeatable && index != node.Positionals.Length - 1))
                    throw new ArgumentException($"Invalid positional argument in '{node.Name}'.");
            }
            var flags = new Dictionary<string, CliFlag>(comparer);
            var effective = new List<CliFlag>();
            foreach (var option in node.Options)
            {
                if (!ValidValue(option) || option.Aliases == null || option.Excludes == null)
                    throw new ArgumentException($"Invalid option in '{node.Name}'.");
                budget -= option.Aliases.Length + option.Excludes.Length;
                if (budget < 0 || option.Excludes.Any(excluded => !OptionSpelling(excluded)))
                    throw new ArgumentException($"Invalid option aliases or exclusions in '{node.Name}'.");
                foreach (string spelling in option.Spellings)
                {
                    if (!OptionSpelling(spelling))
                        throw new ArgumentException($"Invalid option '{spelling}' in '{node.Name}'.");
                    var flag = new CliFlag(spelling, option);
                    if ((flag.AttachedOnly && !option.TakesValue) || !flags.TryAdd(CliOption.Key(spelling), flag))
                        throw new ArgumentException($"Invalid or duplicate option '{spelling}' in '{node.Name}'.");
                    effective.Add(flag);
                }
            }
            foreach (var flag in inherited)
                if (flags.TryAdd(CliOption.Key(flag.Spelling), flag)) effective.Add(flag);
            foreach (var option in node.Options)
                if (option.Excludes.Any(excluded => !flags.TryGetValue(CliOption.Key(excluded), out var other) || other.Option == option))
                    throw new ArgumentException($"Unknown or self-excluding option in '{node.Name}'.");
            node.Flags = flags;
            node.EffectiveOptions = [.. effective];
            node.SlashOptions = effective.Any(flag => flag.Spelling[0] == '/');
            node.Children = new(comparer);
            var descendantGlobals = effective.Where(flag => flag.Option.Global).ToArray();
            foreach (var child in node.Subcommands)
            {
                Visit(child, depth + 1, descendantGlobals);
                foreach (string alias in child.Aliases.Prepend(child.Name))
                    if (!node.Children.TryAdd(alias, child))
                        throw new ArgumentException($"Duplicate subcommand: {alias}.");
            }
        }
        Visit(spec, 0, []);
        return spec;
    }
}
