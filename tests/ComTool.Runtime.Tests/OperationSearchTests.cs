using System.Text.Json;
using ComTool.Protocol;
using ComTool.Runtime;

namespace ComTool.Runtime.Tests;

public sealed class OperationSearchTests
{
    [Fact]
    public void ExactNameRanksFirstAndUsesCatalogSafety()
    {
        var page = Search("""{"query":"illustrator.document.save","limit":4}""");
        var first = page.GetProperty("operations")[0];
        Assert.Equal("illustrator.document.save", first.GetProperty("name").GetString());
        Assert.True(first.GetProperty("requiresLease").GetBoolean());
        Assert.Equal("document_lifecycle", first.GetProperty("mutationClass").GetString());
        Assert.True(page.GetProperty("catalogOnly").GetBoolean());
        Assert.False(first.TryGetProperty("policyLimits", out _));
    }

    [Fact]
    public void MultiTermSearchAndFiltersAreDeterministic()
    {
        const string input = """{"query":"document save","host":"illustrator","scope":"host","requiresLease":true}""";
        var page = Search(input);
        Assert.Equal(page.GetRawText(), Search(input).GetRawText());
        var names = page.GetProperty("operations").EnumerateArray()
            .Select(x => x.GetProperty("name").GetString()).ToArray();
        Assert.Contains("illustrator.document.save", names);
        Assert.Contains("illustrator.document.saveAs", names);
        Assert.All(page.GetProperty("operations").EnumerateArray(), item =>
        {
            Assert.Equal("illustrator", item.GetProperty("host").GetString());
            Assert.Equal("host", item.GetProperty("executionScope").GetString());
            Assert.True(item.GetProperty("requiresLease").GetBoolean());
        });
    }

    [Fact]
    public void FixedReadOnlyFilterExcludesCallerDeclaredMutations()
    {
        var page = Search("""{"query":"script","readOnly":true,"limit":32}""");
        Assert.NotEmpty(page.GetProperty("operations").EnumerateArray());
        Assert.All(page.GetProperty("operations").EnumerateArray(), item =>
        {
            Assert.Equal("read_only", item.GetProperty("mutationClass").GetString());
            Assert.Equal("fixed", item.GetProperty("mutationResolution").GetString());
            Assert.NotEqual("script.eval", item.GetProperty("name").GetString());
        });
    }

    [Fact]
    public void PagesCoverEntireCatalogWithoutDuplicateOrMissingNames()
    {
        var names = new List<string>();
        var offset = 0;
        while (true)
        {
            var page = Search(JsonSerializer.Serialize(new { limit = 7, offset }));
            Assert.Equal(BuiltInOperations.Catalog.Count, page.GetProperty("total").GetInt32());
            names.AddRange(page.GetProperty("operations").EnumerateArray()
                .Select(x => x.GetProperty("name").GetString()!));
            var next = page.GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            Assert.True(next.GetInt32() > offset);
            offset = next.GetInt32();
        }
        Assert.Equal(BuiltInOperations.Catalog.Definitions.Select(x => x.Name).Order(StringComparer.Ordinal), names);
        Assert.Equal(0, Search("""{"offset":10000}""").GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData("""{"limit":0}""")]
    [InlineData("""{"limit":33}""")]
    [InlineData("""{"offset":-1}""")]
    [InlineData("""{"query":"!!!"}""")]
    [InlineData("""{"requiresLease":"true"}""")]
    [InlineData("""{"scope":"unknown"}""")]
    [InlineData("""{"host":""}""")]
    [InlineData("""{"query":"x","query":"y"}""")]
    [InlineData("""{"execute":true}""")]
    [InlineData("[]")]
    public void InvalidSearchIsCertifiedNotStarted(string input)
    {
        var result = OperationSearch.Execute(Request(input));
        Assert.False(result.Ok);
        Assert.Equal("invalid_operation_search", result.Error?.Kind);
        Assert.Equal(ExecutionState.NotStarted, result.Error?.Execution);
    }

    [Fact]
    public void UnknownQueryReturnsEmptyPage()
    {
        var page = Search("""{"query":"zzzznonexistent"}""");
        Assert.Equal(0, page.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public void TargetSearchIntersectsSupportedCompatibleHostCapabilitiesBeforePaging()
    {
        var target = new TargetRef("illustrator", "illustrator:fixture", 0);
        CapabilityDescriptor Cap(string name, bool supported = true, string version = "1",
            MutationClass? mutation = null, string host = "illustrator") => new()
        {
            Name = name, Supported = supported, Version = version, Host = host,
            MutationClass = mutation ?? (BuiltInOperations.Catalog.TryGet(name, out var d)
                ? d.MutationClass : MutationClass.ReadOnly)
        };
        var caps = new[]
        {
            Cap("illustrator.document.save"),
            Cap("illustrator.document.save"), // duplicate advertisement
            Cap("illustrator.document.saveAs", supported: false),
            Cap("illustrator.document.open", version: "999"),
            Cap("illustrator.document.close", mutation: MutationClass.ReadOnly),
            Cap("illustrator.document.create", host: "photoshop"),
            Cap("core.runtime.health"), // runtime operation, not host capability
            Cap("plugin.future.unknown")
        };
        var request = Request("""{"limit":1}""") with
        {
            Operation = OperationSearch.TargetOperationName,
            Target = target
        };
        var result = OperationSearch.Execute(request, target, caps);
        Assert.True(result.Ok, result.Error?.Message);
        var page = result.Result!.Value!.Value;
        Assert.False(page.GetProperty("catalogOnly").GetBoolean());
        Assert.Equal(target.Id, page.GetProperty("target").GetProperty("id").GetString());
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal("illustrator.document.save", page.GetProperty("operations")[0].GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextOffset").ValueKind);
        Assert.False(OperationSearch.Execute(request).Ok);
    }

    private static JsonElement Search(string input)
    {
        var result = OperationSearch.Execute(Request(input));
        Assert.True(result.Ok, result.Error?.Message);
        return result.Result!.Value!.Value;
    }

    private static OperationRequest Request(string input)
    {
        using var doc = JsonDocument.Parse(input);
        return new OperationRequest
        {
            ProtocolVersion = ProtocolVersion.Current, Id = "search-test",
            Operation = OperationSearch.OperationName, Input = doc.RootElement.Clone()
        };
    }
}
