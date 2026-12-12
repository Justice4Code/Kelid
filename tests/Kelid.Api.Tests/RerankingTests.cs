using System.Text.Json.Nodes;
using Kelid.Api.Gateway;
using Xunit;

namespace Kelid.Api.Tests;

public class RerankingTests
{
    private static readonly GatewayModel Model = new("local", new() { ModelId = "provider/id" },
        [], 0, 0, 0, 0, 0.01m);

    private static JsonObject Body() =>
        JsonNode.Parse("""{"model":"local","query":"q","documents":["a","b"]}""")!.AsObject();

    [Fact]
    public void DefaultsToAllDocumentsAndRoutesToProvider()
    {
        var request = Assert.IsType<GatewayRequest>(Reranking.Read(Body(), Model).Request);
        Assert.Equal(GatewayOperation.Rerank, request.Operation);
        Assert.Equal("provider/id", request.Body["model"]!.GetValue<string>());
        Assert.Equal(2, request.Body["top_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("top_n", "0")]
    [InlineData("top_n", "3")]
    [InlineData("top_n", "1.5")]
    [InlineData("query", "\" \"")]
    [InlineData("documents", "[]")]
    [InlineData("documents", "[null]")]
    [InlineData("stream", "true")]
    public void RejectsInvalidParameters(string field, string json)
    {
        var body = Body();
        body[field] = JsonNode.Parse(json);
        var result = Reranking.Read(body, Model);
        Assert.Null(result.Request);
        Assert.Equal(field, result.Error?.Param);
        Assert.Equal(400, result.Error?.Status);
    }

    [Theory]
    [InlineData(2048, 13952, null)]
    [InlineData(2049, 1, "query")]
    [InlineData(2048, 13953, "documents")]
    public void ChecksTextLimits(int query, int document, string? error)
    {
        var body = Body();
        body["query"] = new string('q', query);
        body["documents"] = new JsonArray(new string('a', document));
        Assert.Equal(error, Reranking.Read(body, Model).Error?.Param);
    }

    [Theory]
    [InlineData(2, 0, "0.5", true)]
    [InlineData(1, 0, "0.5", false)]
    [InlineData(2, 1, "0.5", false)]
    [InlineData(2, -1, "0.5", false)]
    [InlineData(2, 2, "0.5", false)]
    [InlineData(2, 0, "1e999", false)]
    [InlineData(2, 0, "null", false)]
    [InlineData(2, 0, "\"0.5\"", false)]
    public void ChecksResultCountIndicesAndScores(int top, int index, string score, bool valid)
    {
        var body = Body();
        body["top_n"] = top;
        var request = Reranking.Read(body, Model).Request!;
        var payload = JsonNode.Parse($$$"""
            {"results":[{"index":1,"relevance_score":0.9},{"index":{{{index}}},"relevance_score":{{{score}}}}]}
            """)!.AsObject();
        Assert.Equal(valid, Reranking.HasResults(payload, request));
    }
}
