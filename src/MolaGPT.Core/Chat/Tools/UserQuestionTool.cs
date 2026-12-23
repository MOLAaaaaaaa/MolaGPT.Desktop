using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Tools;

/// <summary>Model-facing schema, strict argument reading and the single success
/// wire shape of ask_user_question. Client-only skip/delegate/other choices are
/// never in the schema and can never become model-provided options.</summary>
public static class UserQuestionTool
{
    public static readonly string SystemHint = "<交互式问答>\n" + string.Join("\n", new[]
        {
            "当目标有歧义、关键条件缺失，或用户的偏好会改变做法时，主动调用 ask_user_question 澄清，无需等用户要求提问。先利用上下文和可用工具查明事实。已有答案或合理默认值足以完成任务时直接继续。用户希望访谈、引导选择或逐步梳理需求时也用此工具。",
            "例如用户要做产品演示，听众会影响内容取舍且上下文没有说明时，主动问「这次主要讲给谁听？」并给出「客户」「技术团队」「管理层」。若已说明听众，直接沿用。独立问题可合并，每次 1–4 题；下一题取决于上一题时先问一题。",
            "每题提供唯一 id 和简洁的 question。选择题的 options 各有唯一 id 和简短 label，只有可以同时选择多项时设 multiSelect 为 true。需要用户用自己的话回答时省略 options。不要添加「其他」「跳过」「交给 MolaGPT 决定」选项。recommended 只标记推荐项，不预选。",
            "单独调用工具并等待结果，不在正文重复列题或模拟回答。按每题 status 继续原任务。answered 采用所选内容及补充回答，skipped 保持未决且不催问，delegated 自行取舍并简述理由。问答不能代替权限审批。界面已显示问答记录，无需复述。source 仅表示回答来源，超时也以各题 status 为准。",
            "</交互式问答>"
        });

    public static string WithoutSystemHint(string prompt) =>
        prompt.EndsWith(SystemHint, StringComparison.Ordinal)
            ? prompt[..^SystemHint.Length].TrimEnd() : prompt;

    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static object BuildOpenAiToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = UserQuestionDefaults.ToolName,
            description = "需要澄清目标、补充关键条件、了解偏好或开展访谈时主动提问，单独提出 1–4 个问题并等待用户回答。不要用于普通进度通知、可自行查明的信息或常规确认；不要与同一轮里的其他工具调用并发等待。每个问题明确选择 multiSelect（缺省 false）；纯文本题不要设置 multiSelect=true。options 为空表示自由文字。recommended 只做推荐标记，不代表已选中。用户可跳过、交给 MolaGPT 决定并说明理由，这些都不能授予工具权限。",
            parameters = InputSchema()
        }
    };

    private static JsonNode InputSchema() => JsonNode.Parse("""
    {
      "type":"object",
      "properties":{
        "questions":{
          "type":"array","minItems":1,"maxItems":4,
          "items":{
            "type":"object",
            "properties":{
              "id":{"type":"string","description":"组内唯一的题目标识（如 layout），用于把回答对应回本题。"},
              "question":{"type":"string","description":"要用户回答的问题，清晰且可操作。"},
              "header":{"type":"string","description":"可选的短标题，如「布局」。"},
              "multiSelect":{"type":"boolean","default":false,"description":"本题是否可多选；缺省 false。只有带 options 的题可设为 true。"},
              "options":{
                "type":"array",
                "description":"预设选项；缺省或空数组表示纯文本题。客户端另外提供「其他」「跳过」「交给 MolaGPT 决定」，不要自己添加这三项。",
                "items":{
                  "type":"object",
                  "properties":{
                    "id":{"type":"string","description":"题内唯一的选项标识（如 cards）。"},
                    "label":{"type":"string","description":"显示给用户的选项文案。"},
                    "description":{"type":"string","description":"可选的选项说明。"},
                    "recommended":{"type":"boolean","default":false,"description":"是否推荐该选项；只显示标记，绝不预选。"}
                  },
                  "required":["id","label"],
                  "additionalProperties":false
                }
              }
            },
            "required":["id","question"],
            "additionalProperties":false
          }

        }
      },
      "required":["questions"],
      "additionalProperties":false
    }
    """)!;

    public static bool TryParseQuestions(string argumentsJson, out List<UserQuestion> questions, out string? error)
    {
        questions = [];
        error = null;
        JsonNode? root;
        try { root = JsonNode.Parse(argumentsJson, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { error = "参数不是有效的 JSON。"; return false; }
        if (root is not JsonObject obj) { error = "参数必须是对象。"; return false; }
        if (obj.Any(property => property.Key != "questions")) { error = "参数包含未知字段；只能使用 questions。"; return false; }
        if (obj["questions"] is not JsonArray array) { error = "questions 必须是数组；参数名与结构请按工具定义填写。"; return false; }
        if (array.Count is < 1 or > 4) { error = "questions 必须包含 1–4 题。"; return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JsonObject q) { error = $"第 {index + 1} 题必须是对象。"; return false; }
            if (HasUnknownField(q, QuestionFields)) { error = $"第 {index + 1} 题包含未知字段。"; return false; }
            var id = ReadRequiredString(q, "id");
            if (id is null) { error = $"第 {index + 1} 题缺少非空的 id。"; return false; }
            if (!seen.Add(id)) { error = $"题目标识 {id} 重复。"; return false; }
            var text = ReadRequiredString(q, "question");
            if (text is null) { error = $"第 {index + 1} 题缺少非空的 question。"; return false; }
            string? header = null;
            if (q.TryGetPropertyValue("header", out var headerNode))
            {
                if (headerNode is not JsonValue headerValue || !headerValue.TryGetValue<string>(out var rawHeader))
                { error = $"第 {index + 1} 题的 header 必须是字符串。"; return false; }
                header = string.IsNullOrWhiteSpace(rawHeader) ? null : rawHeader.Trim();
            }
            var multiSelect = false;
            if (q.TryGetPropertyValue("multiSelect", out var multiNode))
            {
                if (multiNode is not JsonValue multiValue || !multiValue.TryGetValue<bool>(out multiSelect))
                { error = $"第 {index + 1} 题的 multiSelect 必须是布尔值。"; return false; }
            }
            var options = new List<UserQuestionOption>();
            if (q.TryGetPropertyValue("options", out var optionsNode))
            {
                if (optionsNode is not JsonArray optionArray)
                { error = $"第 {index + 1} 题的 options 必须是数组。"; return false; }
                var optionIds = new HashSet<string>(StringComparer.Ordinal);
                for (var optionIndex = 0; optionIndex < optionArray.Count; optionIndex++)
                {
                    if (optionArray[optionIndex] is not JsonObject o)
                    { error = $"第 {index + 1} 题的第 {optionIndex + 1} 个选项必须是对象。"; return false; }
                    if (HasUnknownField(o, OptionFields)) { error = $"第 {index + 1} 题的第 {optionIndex + 1} 个选项包含未知字段。"; return false; }
                    var optionId = ReadRequiredString(o, "id");
                    if (optionId is null)
                    { error = $"第 {index + 1} 题的第 {optionIndex + 1} 个选项缺少非空的 id。"; return false; }
                    if (!optionIds.Add(optionId))
                    { error = $"第 {index + 1} 题的选项标识 {optionId} 重复。"; return false; }
                    var label = ReadRequiredString(o, "label");
                    if (label is null)
                    { error = $"第 {index + 1} 题的选项 {optionId} 缺少非空的 label。"; return false; }
                    string? description = null;
                    if (o.TryGetPropertyValue("description", out var descriptionNode))
                    {
                        if (descriptionNode is not JsonValue descriptionValue || !descriptionValue.TryGetValue<string>(out var rawDescription))
                        { error = $"第 {index + 1} 题的选项 {optionId} 的 description 必须是字符串。"; return false; }
                        description = string.IsNullOrWhiteSpace(rawDescription) ? null : rawDescription.Trim();
                    }
                    var recommended = false;
                    if (o.TryGetPropertyValue("recommended", out var recommendedNode))
                    {
                        if (recommendedNode is not JsonValue recommendedValue || !recommendedValue.TryGetValue<bool>(out recommended))
                        { error = $"第 {index + 1} 题的选项 {optionId} 的 recommended 必须是布尔值。"; return false; }
                    }
                    options.Add(new(optionId, label, description, recommended));
                }
            }
            if (options.Count == 0 && multiSelect)
            { error = $"第 {index + 1} 题没有预设选项，不能设置 multiSelect=true；纯文本题应使用单选/文本输入。"; return false; }
            questions.Add(new(id, text, header, options, multiSelect));
        }
        return true;
    }

    private static readonly HashSet<string> QuestionFields = new(StringComparer.Ordinal)
        { "id", "question", "header", "multiSelect", "options" };
    private static readonly HashSet<string> OptionFields = new(StringComparer.Ordinal)
        { "id", "label", "description", "recommended" };

    private static bool HasUnknownField(JsonObject obj, HashSet<string> allowed) =>
        obj.Any(property => !allowed.Contains(property.Key));

    private static string? ReadRequiredString(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim() : null;

    public static JsonObject SuccessJson(UserQuestionResult result)
    {
        var answers = new JsonArray();
        foreach (var answer in result.Answers)
        {
            var item = new JsonObject
            {
                ["id"] = answer.Id,
                ["status"] = UserQuestionWire.StatusText(answer.Status),
                ["selectedIds"] = new JsonArray(answer.SelectedIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
                ["selectedLabels"] = new JsonArray(answer.SelectedLabels.Select(label => (JsonNode?)JsonValue.Create(label)).ToArray())
            };
            if (answer.Custom is not null) item["custom"] = answer.Custom;
            answers.Add(item);
        }
        return new JsonObject { ["success"] = true, ["source"] = result.Source, ["answers"] = answers };
    }

    public static string SerializeSuccess(UserQuestionResult result) => SuccessJson(result).ToJsonString(WireJson);

    public static string SerializeError(string message) => new JsonObject { ["success"] = false, ["error"] = message }
        .ToJsonString(WireJson);
}
