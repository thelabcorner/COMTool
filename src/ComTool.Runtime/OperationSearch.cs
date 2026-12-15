using System.Text.Json;
using System.Text.RegularExpressions;
using ComTool.Protocol;
using ComTool.Runtime.Examples;

namespace ComTool.Runtime;

/// <summary>Bounded, deterministic catalog discovery. Never dispatches an operation.</summary>
public static partial class OperationSearch
{
    public const string OperationName = "core.operations.search";
    public const string TargetOperationName = "core.target.operations.search";
    public const int MaxLimit = 32;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<Entry[]> Index = new(BuildIndex);

    public static OperationResult Execute(OperationRequest request,
        TargetRef? target = null, IReadOnlyList<CapabilityDescriptor>? capabilities = null)
    {
        try
        {
            var query = Parse(request.Input);
            if ((target is null) != (capabilities is null) ||
                (request.Operation == TargetOperationName) != (target is not null))
                throw new ArgumentException("Target search requires an exact target and capability snapshot.");
            // Intersection, never a union: unsupported or incompatible advertisements
            // cannot expand the runtime's authoritative operation catalog.
            var advertised = capabilities?.Where(c => c.Supported &&
                    (c.Host is null || string.Equals(c.Host, target!.Host, StringComparison.Ordinal)))
                .Select(c => (c.Name, c.Version, c.MutationClass)).ToHashSet();
            var terms = Tokenize(query.Query);
            var matches = Index.Value
                .Where(e => advertised is null || (e.Definition.Scope == OperationExecutionScope.Host &&
                    (e.Definition.Host is null || e.Definition.Host == target!.Host) &&
                    advertised.Contains((e.Definition.Name, e.Definition.Version, e.Definition.MutationClass))))
                .Where(e => query.Host is null || string.Equals(e.Definition.Host, query.Host, StringComparison.OrdinalIgnoreCase))
                .Where(e => query.Scope is null || e.Scope == query.Scope)
                .Where(e => query.RequiresLease is null || e.Definition.RequiresLease == query.RequiresLease)
                .Where(e => query.ReadOnly is null || (e.Definition.MutationClass == MutationClass.ReadOnly &&
                    e.Definition.MutationResolution == MutationResolutionMode.Fixed) == query.ReadOnly)
                .Select(e => (Entry: e, Score: Score(e, query.Query, terms)))
                .Where(x => x.Score >= 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Entry.Definition.Name, StringComparer.Ordinal)
                .ToArray();

            var page = matches.Skip(query.Offset).Take(query.Limit).Select(x => new
            {
                name = x.Entry.Definition.Name,
                version = x.Entry.Definition.Version,
                mutationClass = x.Entry.Definition.MutationClass,
                requiresTarget = x.Entry.Definition.RequiresTarget,
                requiresLease = x.Entry.Definition.RequiresLease,
                executionScope = x.Entry.Scope,
                host = x.Entry.Definition.Host,
                mutationResolution = x.Entry.Definition.MutationResolution == MutationResolutionMode.Fixed
                    ? "fixed" : "declared_or_unknown",
                summary = x.Entry.Summary,
                exampleCount = x.Entry.ExampleCount
            }).ToArray();
            var payload = JsonSerializer.SerializeToElement(new
            {
                total = matches.Length,
                count = page.Length,
                offset = query.Offset,
                limit = query.Limit,
                nextOffset = query.Offset + page.Length < matches.Length
                    ? (int?)(query.Offset + page.Length) : null,
                catalogOnly = target is null,
                target,
                operations = page
            }, Json);
            return new OperationResult
            {
                ProtocolVersion = ProtocolVersion.Current, Id = request.Id, Operation = request.Operation,
                Ok = true, Status = OperationStatus.Completed, TargetState = TargetState.Known,
                Result = ProtocolValue.From(payload)
            };
        }
        catch (ArgumentException ex)
        {
            return new OperationResult
            {
                ProtocolVersion = ProtocolVersion.Current, Id = request.Id, Operation = request.Operation,
                Ok = false, Status = OperationStatus.InvalidRequest, TargetState = TargetState.Known,
                Error = new ProtocolError
                {
                    Kind = "invalid_operation_search", Message = ex.Message, Retryable = false,
                    Execution = ExecutionState.NotStarted, SuggestedActions = ["core.operation.examples"]
                }
            };
        }
    }

    private static Entry[] BuildIndex()
    {
        var examples = OperationExamplesRegistry.All.ToLookup(e => e.Operation, StringComparer.Ordinal);
        return BuiltInOperations.Catalog.Definitions.Select(d =>
        {
            var samples = examples[d.Name].ToArray();
            var scope = d.Scope == OperationExecutionScope.Runtime ? "runtime" : "host";
            return new Entry(d, scope, samples.FirstOrDefault()?.Summary, samples.Length,
                Tokenize(d.Name), Tokenize(string.Join(" ", samples.SelectMany(e =>
                    new[] { e.Title, e.Summary }.Concat(e.Tags)))));
        }).ToArray();
    }

    private static int Score(Entry entry, string query, string[] terms)
    {
        if (query.Length == 0) return 0;
        if (string.Equals(entry.Definition.Name, query, StringComparison.OrdinalIgnoreCase)) return 10000;
        var score = entry.Definition.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 500 : 0;
        foreach (var term in terms)
        {
            if (entry.NameTerms.Contains(term, StringComparer.Ordinal)) score += 100;
            else if (entry.NameTerms.Any(t => t.StartsWith(term, StringComparison.Ordinal))) score += 40;
            else if (entry.ExampleTerms.Contains(term, StringComparer.Ordinal)) score += 20;
            else if (entry.ExampleTerms.Any(t => t.StartsWith(term, StringComparison.Ordinal))) score += 5;
            else return -1;
        }
        return score;
    }

    private static string[] Tokenize(string text) =>
        Tokens().Matches(CamelBoundary().Replace(text, "$1 $2"))
            .Select(m => m.Value.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();

    [GeneratedRegex("([a-z0-9])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundary();
    [GeneratedRegex("[A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    private static SearchQuery Parse(JsonElement input)
    {
        if (input.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new("", null, null, null, null, 8, 0);
        if (input.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Search input must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string query = "";
        string? host = null, scope = null;
        bool? lease = null, readOnly = null;
        int limit = 8, offset = 0;
        foreach (var p in input.EnumerateObject())
        {
            if (!seen.Add(p.Name)) throw new ArgumentException($"Duplicate search field '{p.Name}'.");
            switch (p.Name)
            {
                case "query":
                    query = ReadText(p, 256);
                    if (query.Length > 0 && Tokenize(query).Length == 0)
                        throw new ArgumentException("query must contain searchable letters or digits.");
                    break;
                case "host":
                    host = ReadText(p, 64);
                    if (host.Length == 0) throw new ArgumentException("host must be non-empty.");
                    break;
                case "scope":
                    scope = ReadText(p, 16);
                    if (scope is not ("runtime" or "host")) throw new ArgumentException("scope must be runtime or host.");
                    break;
                case "requiresLease": lease = ReadBool(p); break;
                case "readOnly": readOnly = ReadBool(p); break;
                case "limit": limit = ReadInt(p, 1, MaxLimit); break;
                case "offset": offset = ReadInt(p, 0, 10000); break;
                default: throw new ArgumentException($"Unknown search field '{p.Name}'.");
            }
        }
        return new(query, host, scope, lease, readOnly, limit, offset);
    }

    private static string ReadText(JsonProperty p, int max)
    {
        if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { } s || s.Length > max)
            throw new ArgumentException($"{p.Name} must be a string of at most {max} characters.");
        return s.Trim();
    }

    private static bool ReadBool(JsonProperty p) =>
        p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.Value.GetBoolean()
            : throw new ArgumentException($"{p.Name} must be a boolean.");

    private static int ReadInt(JsonProperty p, int min, int max) =>
        p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n) && n >= min && n <= max
            ? n : throw new ArgumentException($"{p.Name} must be an integer from {min} to {max}.");

    private sealed record SearchQuery(string Query, string? Host, string? Scope, bool? RequiresLease,
        bool? ReadOnly, int Limit, int Offset);
    private sealed record Entry(OperationDefinition Definition, string Scope, string? Summary, int ExampleCount,
        string[] NameTerms, string[] ExampleTerms);
}
