using Microsoft.Extensions.Options;

namespace Kelid.Api.Catalog;

internal sealed class CatalogOptions
{
    public const string SectionName = "Catalog";

    public decimal TaxRate { get; set; } = 0.10m;
    public CatalogModel[] Models { get; set; } = [];
}

internal sealed class CatalogModel
{
    public string Id { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameFa { get; set; } = "";
    public bool Published { get; set; }
    public ModelCapability[] Capabilities { get; set; } = [];
    public decimal DiscountRate { get; set; }
    public ModelRate[] Rates { get; set; } = [];
    public OpenRouterModelOptions? OpenRouter { get; set; }
}

internal sealed class OpenRouterModelOptions
{
    public string ModelId { get; set; } = "";
    public int MaxInputTokens { get; set; }
    public int MaxOutputTokens { get; set; }
    public ImageGenerationOptions? ImageGeneration { get; set; }
    public SpeechOptions? Speech { get; set; }
}

internal sealed class ImageGenerationOptions
{
    public int MaxImages { get; set; } = 1;
    public string? Size { get; set; }
    public string? Quality { get; set; }
}

internal sealed class SpeechOptions
{
    public int MaxInputCharacters { get; set; } = 4096;
    public string[] Voices { get; set; } = [];
    public string[] Formats { get; set; } = [];
}

internal sealed class ModelRate
{
    public BillingUnit? Unit { get; set; }
    public decimal? ListPriceUsd { get; set; }
}

internal enum ModelCapability
{
    Text,
    Streaming,
    Image,
    Audio,
    Speech,
    Transcription,
    Video,
    Embeddings,
    Reranking
}

internal enum BillingUnit
{
    MillionInputTokens,
    MillionOutputTokens,
    Image,
    AudioSecond,
    VideoSecond,
    Request,
    MillionInputCharacters
}

internal sealed class CatalogOptionsValidator : IValidateOptions<CatalogOptions>
{
    private const decimal MaximumListPriceUsd = 9_999_999_999.99999999m;

    public ValidateOptionsResult Validate(string? name, CatalogOptions options)
    {
        var failures = new List<string>();
        var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.TaxRate is < 0 or > 1)
            failures.Add("Catalog:TaxRate must be a fraction between 0 and 1.");

        foreach (var model in options.Models)
        {
            if (string.IsNullOrWhiteSpace(model.Id) || !modelIds.Add(model.Id))
                failures.Add("Each catalog model must have a unique ID.");

            if (model.DiscountRate is < 0 or > 1)
                failures.Add($"Model '{model.Id}' must have a discount rate between 0 and 1.");

            if (model.Published && (string.IsNullOrWhiteSpace(model.NameEn) ||
                string.IsNullOrWhiteSpace(model.NameFa) || model.Capabilities.Length == 0 ||
                model.Rates.Length == 0))
            {
                failures.Add($"Published model '{model.Id}' must have both names, capabilities, and rates.");
            }

            if (model.Capabilities.Any(capability => !Enum.IsDefined(capability)) ||
                model.Capabilities.Distinct().Count() != model.Capabilities.Length)
            {
                failures.Add($"Model '{model.Id}' must use distinct, supported capabilities.");
            }

            var billingUnits = new HashSet<BillingUnit>();
            foreach (var rate in model.Rates)
            {
                if (rate.Unit is not { } unit || !Enum.IsDefined(unit) || !billingUnits.Add(unit))
                    failures.Add($"Model '{model.Id}' must use distinct, supported billing units.");

                if (rate.ListPriceUsd is not { } amount || amount < 0 ||
                    amount > MaximumListPriceUsd)
                {
                    failures.Add($"Model '{model.Id}' must have a list price between 0 and {MaximumListPriceUsd} for each rate.");
                }
            }

            if (model.OpenRouter is { } upstream &&
                (!ValidGatewayModel(model, upstream, billingUnits)))
            {
                failures.Add($"Model '{model.Id}' requires a single OpenRouter model ID, usage limits, and rates matching its gateway capabilities.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool ValidGatewayModel(CatalogModel model, OpenRouterModelOptions upstream, HashSet<BillingUnit> billingUnits)
    {
        var chat = model.Capabilities.Contains(ModelCapability.Text);
        var embeddings = model.Capabilities.Contains(ModelCapability.Embeddings);
        var rerank = model.Capabilities.Contains(ModelCapability.Reranking);
        var image = upstream.ImageGeneration;
        var speech = upstream.Speech;
        var validImage = image is null || (model.Capabilities.Contains(ModelCapability.Image) &&
            billingUnits.Contains(BillingUnit.Image) && image.MaxImages is >= 1 and <= 10 &&
            (image.Size is null || ValidImageSize(image.Size)) &&
            image.Quality is null or "auto" or "low" or "medium" or "high" or "xhigh" or "max" or "standard" or "hd");
        var validSpeech = speech is null || (model.Capabilities.Contains(ModelCapability.Speech) &&
            billingUnits.Contains(BillingUnit.MillionInputCharacters) && speech.MaxInputCharacters is >= 1 and <= 4096 &&
            speech.Voices.Length > 0 && speech.Voices.All(voice => voice.Length is > 0 and <= 128 &&
                voice.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':')) &&
            speech.Voices.Distinct(StringComparer.Ordinal).Count() == speech.Voices.Length &&
            speech.Formats.All(format => format is "mp3" or "wav" or "pcm") &&
            speech.Formats.Distinct(StringComparer.Ordinal).Count() == speech.Formats.Length);
        return upstream.ModelId.Split('/') is [var provider, var modelId] &&
            provider.Length > 0 && modelId.Length > 0 &&
            upstream.ModelId.All(character => char.IsAsciiLetterOrDigit(character) || character is '/' or '-' or '_' or '.' or ':') &&
            !upstream.ModelId.Equals("openrouter/auto", StringComparison.OrdinalIgnoreCase) &&
            (chat || embeddings || rerank || image is not null || speech is not null) && validImage && validSpeech &&
            (!rerank || billingUnits.Contains(BillingUnit.Request)) &&
            (!(chat || embeddings) || upstream.MaxInputTokens > 0 && billingUnits.Contains(BillingUnit.MillionInputTokens)) &&
            (!chat || upstream.MaxOutputTokens > 0 && billingUnits.Contains(BillingUnit.MillionOutputTokens));
    }

    private static bool ValidImageSize(string size) =>
        size == "auto" || size.Split('x') is [var width, var height] &&
        width.All(char.IsAsciiDigit) && height.All(char.IsAsciiDigit) &&
        int.TryParse(width, out var w) && int.TryParse(height, out var h) && w > 0 && h > 0;
}
