using System.Text.Json;

namespace MolaGPT.Core.Chat.Tools;

public sealed record UserQuestionReviewItem(int Number, string Question, string Answer, bool IsAnswered, string? Other = null)
{
    public bool HasSeparator => Number > 1;
    public string DisplayAnswer => Other is null ? Answer : $"{Answer}\n其他：{Other}";
}

public sealed record UserQuestionReview(string Caption, IReadOnlyList<UserQuestionReviewItem> Items, string? Source = null)
{
    public string Detail => Items.Count == 0 ? Caption : Caption + "\n" + string.Join("\n",
        Items.Select(item => $"{item.Number}. {item.Question} → {item.Answer}"
            + (item.Other is null ? "" : $"；其他：{item.Other}")));
}

/// <summary>Readable read-only presentation for persisted ask_user_question calls.
/// It reads only the saved arguments/result of this call. A missing or truncated
/// result is never treated as an answerable pending group.</summary>
public static class UserQuestionHistory
{
    public static string? Summary(string argsJson)
    {
        if (!UserQuestionTool.TryParseQuestions(argsJson, out var questions, out _)) return null;
        if (questions.Count == 0) return null;
        var first = questions[0].Question.ReplaceLineEndings(" ");
        return questions.Count == 1 ? first : $"{first} 等 {questions.Count} 题";
    }

    public static string Detail(string argsJson, string status, string? resultJson) =>
        Read(argsJson, status, resultJson).Detail;

    public static UserQuestionReview Read(string argsJson, string status, string? resultJson)
    {
        if (status == "preparing") return new("正在准备问题。", []);
        if (status == "running") return new("请在输入框上方卡片作答。", []);
        if (status == "cancelled") return new("已取消，未采用任何答案。", []);
        if (status == "interrupted") return new("已中断，未采用任何答案。", []);
        if (string.IsNullOrWhiteSpace(resultJson))
            return new(status is "failed" or "error" ? "问题调用未能完成。" : "没有保留这份工具结果。", []);
        try
        {
            using var doc = JsonDocument.Parse(resultJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success))
                return new("已处理。", []);
            if (success.ValueKind == JsonValueKind.False)
            {
                var error = ReadString(root, "error");
                return new(string.IsNullOrWhiteSpace(error) ? "问题调用未能完成。" : "问题调用未能完成：" + error, []);
            }
            if (success.ValueKind != JsonValueKind.True || status is "failed" or "error"
                || !root.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Array
                || answers.GetArrayLength() is < 1 or > 4)
                return new("已处理。", []);

            var source = ReadString(root, "source");
            var caption = source switch
            {
                "desktop" => "由电脑作答",
                "phone" => "由手机作答",
                "timeout" => "等待超时，未采用草稿",
                _ => "已处理"
            };
            // Never pair by position: saved results may be in a different order.
            var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var answer in answers.EnumerateArray())
            {
                var id = ReadString(answer, "id");
                if (string.IsNullOrWhiteSpace(id) || !byId.TryAdd(id, answer))
                    return new("问答记录不完整。", []);
            }
            if (!UserQuestionTool.TryParseQuestions(argsJson, out var questions, out _))
                questions = byId.Keys.Select(id => new UserQuestion(id, id, null, [])).ToList();

            var items = new List<UserQuestionReviewItem>();
            foreach (var question in questions)
            {
                if (!byId.Remove(question.Id, out var answer))
                {
                    items.Add(new(items.Count + 1, question.Question, "未保留回答", false));
                    continue;
                }
                var state = ReadString(answer, "status");
                string? other = null;
                var outcome = state switch
                {
                    "skipped" => source == "timeout" ? "已超时 · 跳过（未决）" : "已跳过（未决）",
                    "delegated" => source == "timeout" ? "已超时 · 交给 Agent 决定" : "交给 Agent 决定",
                    "answered" when source != "timeout" => AnswerText(question, answer, out other),
                    _ => null
                };
                if (outcome is null) return new("问答记录不完整。", []);
                items.Add(new(items.Count + 1, question.Question, outcome, state == "answered", other));
            }
            if (byId.Count != 0) return new("问答记录不完整。", []);
            if (items.Count != answers.GetArrayLength() && source != "timeout")
                return new("部分回答缺失", items);
            return new(caption, items, source);
        }
        catch (JsonException)
        {
            return new("工具结果不完整，不能用于作答。", []);
        }
    }

    private static string? AnswerText(UserQuestion question, JsonElement answer, out string? other)
    {
        static IEnumerable<string> Strings(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString()!).Where(s => !string.IsNullOrWhiteSpace(s))
                : [];

        var labels = Strings(answer, "selectedLabels").ToList();
        if (labels.Count == 0)
        {
            var ids = Strings(answer, "selectedIds").ToHashSet(StringComparer.Ordinal);
            labels.AddRange(question.Options.Where(o => ids.Contains(o.Id)).Select(o => o.Label));
        }
        var custom = ReadString(answer, "custom");
        other = labels.Count == 0 || string.IsNullOrWhiteSpace(custom) ? null : custom;
        if (labels.Count == 0) return string.IsNullOrWhiteSpace(custom) ? null : custom;
        return string.Join("、", labels);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
