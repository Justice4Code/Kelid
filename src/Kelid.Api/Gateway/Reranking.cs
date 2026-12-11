using System.Text.Json.Nodes;

namespace Kelid.Api.Gateway;

internal static class Reranking
{
    public static GatewayRequestResult Read(JsonObject body, GatewayModel model)
    {
        foreach (var field in body)
        {
            if (field.Key is not ("model" or "query" or "documents" or "top_n"))
                return Invalid("This parameter is unsupported.", field.Key);
        }

        if (Text(body["query"]) is not { Length: <= 2048 } query)
            return Invalid("Provide a query of up to 2,048 characters.", "query");
        if (body["documents"] is not JsonArray { Count: >= 1 and <= 32 } documents)
            return Invalid("Provide between 1 and 32 text documents.", "documents");
        var length = query.Length;
        foreach (var document in documents)
        {
            if (Text(document) is not { } text)
                return Invalid("Every document must be nonempty text.", "documents");
            length += text.Length;
            if (length > 16_000)
                return Invalid("The query and documents together must fit within 16,000 characters.", "documents");
        }

        var top = documents.Count;
        if (body.TryGetPropertyValue("top_n", out var requested) &&
            (requested is not JsonValue value || !value.TryGetValue(out top) || top < 1 || top > documents.Count))
            return Invalid("Select between one and the number of submitted documents.", "top_n");

        body["model"] = model.Upstream.ModelId;
        body["top_n"] = top;
        return new(new GatewayRequest(model, GatewayOperation.Rerank, body, false, false, 0, 0));
    }

    public static bool HasResults(JsonObject payload, GatewayRequest request)
    {
        if (payload["results"] is not JsonArray { Count: > 0 } results ||
            results.Count > request.Body["top_n"]!.GetValue<int>())
            return false;
        var documentCount = request.Body["documents"]!.AsArray().Count;
        var seen = new HashSet<int>();
        return results.All(result => result is JsonObject entry &&
            entry["index"] is JsonValue index && index.TryGetValue<int>(out var i) && i >= 0 && i < documentCount && seen.Add(i) &&
            entry["relevance_score"] is JsonValue score && score.TryGetValue<double>(out var relevance) && double.IsFinite(relevance));
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static GatewayRequestResult Invalid(string message, string field) =>
        new(Error: new(400, message, "invalid_parameter", field));
}
