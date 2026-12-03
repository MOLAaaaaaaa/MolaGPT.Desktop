using System.Text.Json;
using MolaGPT.Core.Models;

namespace MolaGPT.Desktop.Services;

internal sealed class ModelsDevCapabilities(string key, IReadOnlyDictionary<string, JsonElement> models)
{
    public static readonly ModelsDevCapabilities Empty = new("", new Dictionary<string, JsonElement>());
    public int Count => models.Count;

    public static string? ProviderKey(ProviderEntry provider)
    {
        if (ProviderPurpose.IsImage(provider.Purpose)
            || !Uri.TryCreate(provider.BaseUrl?.TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || !Uri.TryCreate(root, provider.ApiPath?.Trim() ?? "", out var endpoint)
            || endpoint.Host != root.Host || endpoint.Scheme != "https" || !endpoint.IsDefaultPort
            || endpoint.UserInfo.Length > 0) return null;

        var path = endpoint.AbsolutePath.TrimEnd('/');
        var completions = provider.Type == "openai-compat"
            && (string.IsNullOrWhiteSpace(provider.ApiPath) || path.EndsWith("/chat/completions", StringComparison.Ordinal));
        var responses = provider.Type == "openai-response"
            && (string.IsNullOrWhiteSpace(provider.ApiPath) || path.EndsWith("/responses", StringComparison.Ordinal));
        return endpoint.Host switch
        {
            "api.openai.com" when completions || responses => "openai",
            "api.deepseek.com" when completions || responses => "deepseek",
            "openrouter.ai" when completions => "openrouter",
            "api.mistral.ai" when completions => "mistral",
            "api.anthropic.com" when provider.Type == "anthropic"
                && (string.IsNullOrWhiteSpace(provider.ApiPath) || path.EndsWith("/messages", StringComparison.Ordinal)) => "anthropic",
            "generativelanguage.googleapis.com" when provider.Type == "gemini"
                && (string.IsNullOrWhiteSpace(provider.ApiPath) || path.EndsWith(":streamGenerateContent", StringComparison.Ordinal)) => "google",
            "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" when completions || responses => "alibaba",
            "api.moonshot.cn" when completions => "moonshotai-cn",
            "api.moonshot.ai" when completions => "moonshotai",
            _ => null
        };
    }

    internal static ModelsDevCapabilities Parse(string raw, string key)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var models = Read(Read(document.RootElement, key), "models");
            return models.ValueKind == JsonValueKind.Object
                ? new ModelsDevCapabilities(key, models.EnumerateObject()
                    .Where(m => m.Value.ValueKind == JsonValueKind.Object)
                    .ToDictionary(m => m.Name, m => m.Value.Clone(), StringComparer.OrdinalIgnoreCase))
                : Empty;
        }
        catch (JsonException) { return Empty; }
        catch (ArgumentException) { return Empty; }
    }

    public bool? IsChat(string id) => models.TryGetValue(id, out var found)
        ? HasText(Read(found, "modalities"), "input") is { } input
            && HasText(Read(found, "modalities"), "output") is { } output ? input && output : null
        : null;

    public ProviderModelEntry Apply(ProviderModelEntry model, JsonElement endpoint, string? baseUrl)
    {
        if (!models.TryGetValue(model.Id, out var found)) return model;

        var architecture = Read(endpoint, "architecture");
        var switches = Read(endpoint, "capabilities");
        var parameters = Read(endpoint, "supported_parameters");
        var nativeReasoning = Read(endpoint, "reasoning");
        var nativeLevels = StringList(Read(nativeReasoning, "supported_efforts"));
        var nativeEffort = Read(endpoint, "effort");
        if (nativeLevels.Count == 0) nativeLevels = StringList(Read(nativeEffort, "supported_levels"));
        var options = Read(found, "reasoning_options");
        var optionItems = options.ValueKind == JsonValueKind.Array ? options.EnumerateArray().ToArray() : [];
        var catalogLevels = StringList(Read(optionItems.FirstOrDefault(item => String(Read(item, "type")) == "effort"), "values"));
        var budget = optionItems.FirstOrDefault(item => String(Read(item, "type")) == "budget_tokens");
        var toggle = optionItems.Any(item => String(Read(item, "type")) == "toggle");
        var levels = ThinkingEffortLevels.Normalize(nativeLevels.Count > 0 ? nativeLevels : catalogLevels);
        var enabled = (key == "google" ? Bool(Read(endpoint, "thinking")) : Bool(nativeReasoning))
            ?? Bool(Read(switches, "reasoning"));
        enabled ??= nativeReasoning.ValueKind == JsonValueKind.Object || nativeLevels.Count > 0
            ? true : parameters.ValueKind == JsonValueKind.Array ? model.Thinking : Bool(Read(found, "reasoning"));
        var kind = model.ThinkingParamKind;
        if (enabled == true)
        {
            var inferred = ThinkingParamKindInference.DefaultConfigFor(model.Id, baseUrl)?.Kind;
            kind = key == "mistral" && levels.Length > 0 ? nameof(ThinkingParamKind.OpenAiReasoningEffort)
                : kind is null or nameof(ThinkingParamKind.None)
                    ? (inferred ?? ThinkingParamKind.OpenAiReasoningEffort).ToString() : kind;
        }
        var fallbackMandatory = key is "openai" or "openrouter" or "mistral" && levels.Length > 0
            ? !toggle && !levels.Contains("none") : model.ReasoningMandatory;
        var preferred = String(Read(nativeReasoning, "default_effort")) ?? String(Read(nativeEffort, "default_level")) ?? model.DefaultEffort;
        if (levels.Length > 0 && !levels.Contains(preferred))
            preferred = ThinkingEffortLevels.MinimumEnabled(levels);

        var hasVision = Read(architecture, "input_modalities").ValueKind == JsonValueKind.Array;
        var modelBudgetMin = model.ThinkingBudgetMin ?? Integer(Read(budget, "min"));
        var modelBudgetMax = model.ThinkingBudgetMax ?? Integer(Read(budget, "max"));
        var reasoning = enabled ?? (model.Thinking || model.ReasoningEffort);
        return model with
        {
            CapabilitySource = ModelPricing.SourceModelsDev,
            Vision = hasVision ? model.Vision : Bool(Read(switches, "vision"))
                ?? HasImage(Read(Read(found, "modalities"), "input")) ?? model.Vision,
            Tools = parameters.ValueKind == JsonValueKind.Array ? model.Tools
                : Bool(Read(switches, "function_calling")) ?? Bool(Read(found, "tool_call")) ?? model.Tools,
            ContextWindow = model.ContextWindow ?? Integer(Read(endpoint, "context_window"))
                ?? Integer(Read(endpoint, "max_context_length")) ?? Integer(Read(endpoint, "inputTokenLimit"))
                ?? Integer(Read(endpoint, "max_input_tokens")) ?? Integer(Read(endpoint, "max_model_len"))
                ?? Integer(Read(Read(found, "limit"), "context")),
            Thinking = reasoning,
            ReasoningEffort = reasoning && (levels.Length > 0 || model.ReasoningEffort),
            ThinkingParamKind = reasoning ? kind : nameof(ThinkingParamKind.None),
            EffortLevels = reasoning ? levels.Length > 0 ? levels.ToList() : model.EffortLevels : null,
            DefaultEffort = reasoning ? preferred : null,
            ReasoningMandatory = reasoning && (Bool(Read(nativeReasoning, "mandatory")) ?? fallbackMandatory),
            ThinkingBudgetMin = reasoning ? modelBudgetMin : null,
            ThinkingBudgetMax = reasoning && !(modelBudgetMax < modelBudgetMin) ? modelBudgetMax : null,
            ThinkingBudgetDefault = reasoning ? model.ThinkingBudgetDefault : null,
            SupportsTemperature = parameters.ValueKind == JsonValueKind.Array
                ? StringList(parameters).Contains("temperature", StringComparer.OrdinalIgnoreCase)
                : Bool(Read(found, "temperature")) ?? model.SupportsTemperature,
            SupportsTopP = parameters.ValueKind == JsonValueKind.Array ? model.SupportsTopP
                : Bool(Read(found, "top_p")) ?? model.SupportsTopP
        };
    }

    private static JsonElement Read(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) ? value : default;
    private static string? String(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? Bool(JsonElement v) => v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    private static int? Integer(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : null;
    private static IReadOnlyList<string> StringList(JsonElement v) => v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Select(String).OfType<string>().ToArray() : [];
    private static bool? HasText(JsonElement v, string field) => Read(v, field) is { ValueKind: JsonValueKind.Array } list
        ? StringList(list).Contains("text") : null;
    private static bool? HasImage(JsonElement v) => v.ValueKind == JsonValueKind.Array
        ? StringList(v).Any(modality => modality == "image" || modality.StartsWith("image/", StringComparison.Ordinal)) : null;
}
