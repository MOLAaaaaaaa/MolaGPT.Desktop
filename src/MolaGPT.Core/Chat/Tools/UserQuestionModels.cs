using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Tools;

/// <summary>A preset choice offered by the model. The desktop adds its own
/// answer/skip/delegate choices; they are not model options.</summary>
public sealed record UserQuestionOption(string Id, string Label, string? Description = null, bool Recommended = false);

public sealed record UserQuestion(
    string Id,
    string Question,
    string? Header,
    IReadOnlyList<UserQuestionOption> Options,
    bool MultiSelect = false);

/// <summary>An immutable snapshot of one pending group. Publishing fixes its
/// id, deadline and timeout policy; nothing about the live wait is in here.</summary>
public sealed record PendingUserQuestionSet(
    string ConversationId,
    string RequestId,
    long CreatedAtMs,
    long DeadlineAtMs,
    UserQuestionTimeoutPolicy TimeoutPolicy,
    IReadOnlyList<UserQuestion> Questions);

public enum UserQuestionAnswerStatus { Answered, Skipped, Delegated }
public enum UserQuestionTimeoutPolicy { Delegated, Skipped }
public enum UserQuestionSource { Desktop, Phone, Timeout }

public sealed record UserQuestionAnswerInput(
    string Id,
    UserQuestionAnswerStatus Status,
    IReadOnlyList<string> SelectedIds,
    string? Custom = null);

public sealed record UserQuestionAnswerResult(
    string Id,
    UserQuestionAnswerStatus Status,
    IReadOnlyList<string> SelectedIds,
    IReadOnlyList<string> SelectedLabels,
    string? Custom = null);

public sealed record UserQuestionResult(string Source, IReadOnlyList<UserQuestionAnswerResult> Answers);

/// <summary>Resolved request. On success Result carries the normalized answers;
/// a cancellation never has a success result.</summary>
public sealed record UserQuestionResolution(
    string RequestId,
    string Reason,
    string? Source,
    UserQuestionResult? Result = null);

/// <summary>One state transition, raised after the service lock has been released.
/// Published carries Pending; Resolved carries Resolution.</summary>
public sealed record UserQuestionChange(
    string ConversationId,
    PendingUserQuestionSet? Pending,
    UserQuestionResolution? Resolution,
    long ServerNowMs);

public sealed record UserQuestionSettings(int TimeoutSeconds, UserQuestionTimeoutPolicy TimeoutPolicy);

public static class UserQuestionDefaults
{
    public const string ToolName = "ask_user_question";
    public const int TimeoutSeconds = 290;
    /// <summary>Largest whole-second delay representable by the system timer
    /// (uint.MaxValue - 1 milliseconds, rounded down).</summary>
    public const int MaxTimeoutSeconds = 4_294_967;
    public const string TimeoutSecondsKey = "user_question_timeout_seconds";
    public const string TimeoutPolicyKey = "user_question_timeout_policy";
    public static UserQuestionSettings Default => new(TimeoutSeconds, UserQuestionTimeoutPolicy.Delegated);

    /// <summary>Only a positive integer is a timeout. Missing, zero, negative
    /// and malformed values fall back to the default, never to a shorter wait.
    /// The policy is read at publish time and frozen on the request.</summary>
    public static UserQuestionSettings FromStorage(Func<string, string?> get)
    {
        var seconds = int.TryParse(get(TimeoutSecondsKey), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is > 0 and <= MaxTimeoutSeconds ? value : TimeoutSeconds;
        var policy = UserQuestionWire.TryParseTimeoutPolicy(get(TimeoutPolicyKey), out var stored)
            ? stored : UserQuestionTimeoutPolicy.Delegated;
        return new(seconds, policy);
    }

    /// <summary>Defensive normalization for injected settings as well as stored ones.
    /// A bad duration never reaches a timer or shortens an already published wait.</summary>
    public static UserQuestionSettings Normalize(UserQuestionSettings? settings)
    {
        var seconds = settings is { TimeoutSeconds: > 0 and <= MaxTimeoutSeconds }
            ? settings.TimeoutSeconds : TimeoutSeconds;
        var policy = settings?.TimeoutPolicy == UserQuestionTimeoutPolicy.Skipped
            ? UserQuestionTimeoutPolicy.Skipped : UserQuestionTimeoutPolicy.Delegated;
        return new(seconds, policy);
    }
}

public static class UserQuestionWire
{
    public static string StatusText(UserQuestionAnswerStatus status) => status switch
    {
        UserQuestionAnswerStatus.Answered => "answered",
        UserQuestionAnswerStatus.Skipped => "skipped",
        _ => "delegated"
    };

    public static bool TryParseStatus(string? text, out UserQuestionAnswerStatus status)
    {
        status = text switch
        {
            "answered" => UserQuestionAnswerStatus.Answered,
            "skipped" => UserQuestionAnswerStatus.Skipped,
            "delegated" => UserQuestionAnswerStatus.Delegated,
            _ => default
        };
        return text is "answered" or "skipped" or "delegated";
    }

    public static string TimeoutPolicyText(UserQuestionTimeoutPolicy policy) =>
        policy == UserQuestionTimeoutPolicy.Skipped ? "skipped" : "delegated";

    public static bool TryParseTimeoutPolicy(string? text, out UserQuestionTimeoutPolicy policy)
    {
        policy = text switch
        {
            "skipped" => UserQuestionTimeoutPolicy.Skipped,
            _ => default
        };
        return text is "delegated" or "skipped";
    }

    public static string SourceText(UserQuestionSource source) => source switch
    {
        UserQuestionSource.Desktop => "desktop",
        UserQuestionSource.Phone => "phone",
        _ => "timeout"
    };

    public static string SourceText(UserQuestionSource? source) => source is { } value ? SourceText(value) : "null";

    public static bool TryParseSource(string? text, out UserQuestionSource source)
    {
        source = text switch
        {
            "phone" => UserQuestionSource.Phone,
            "timeout" => UserQuestionSource.Timeout,
            _ => default
        };
        return text is "desktop" or "phone" or "timeout";
    }

    public static JsonObject OptionJson(UserQuestionOption option)
    {
        var json = new JsonObject { ["id"] = option.Id, ["label"] = option.Label };
        if (!string.IsNullOrWhiteSpace(option.Description)) json["description"] = option.Description;
        json["recommended"] = option.Recommended;
        return json;
    }

    public static JsonObject QuestionJson(UserQuestion question)
    {
        var options = new JsonArray();
        foreach (var option in question.Options) options.Add(OptionJson(option));
        var json = new JsonObject { ["id"] = question.Id, ["question"] = question.Question };
        if (!string.IsNullOrWhiteSpace(question.Header)) json["header"] = question.Header;
        json["multiSelect"] = question.MultiSelect;
        json["options"] = options;
        return json;
    }

    /// <summary>Wire snapshot used by open.data and question events. The shape is
    /// deliberately independent from UI view models and contains no draft data.</summary>
    public static JsonObject QuestionEventData(UserQuestionChange change)
    {
        if (change.Pending is null) throw new ArgumentException("事件缺少待答快照", nameof(change));
        return new JsonObject
        {
            ["serverNowMs"] = change.ServerNowMs,
            ["pendingQuestion"] = PendingJson(change.Pending)
        };
    }

    public static JsonObject ResolutionEventData(UserQuestionChange change)
    {
        if (change.Resolution is not { } resolution)
            throw new ArgumentException("事件缺少结算信息", nameof(change));
        return new JsonObject
        {
            ["serverNowMs"] = change.ServerNowMs,
            ["requestId"] = resolution.RequestId,
            ["reason"] = resolution.Reason,
            ["source"] = resolution.Source
        };
    }

    public static bool DeclaresV1(JsonObject? args) =>
        args?["userQuestionsV1"] is JsonValue value && value.TryGetValue<bool>(out var declared) && declared;

    public static JsonObject OpenQuestionData(PendingUserQuestionSet? pending, long serverNowMs) => new()
    {
        ["userQuestionsV1"] = true,
        ["serverNowMs"] = serverNowMs,
        ["pendingQuestion"] = pending is null ? null : PendingJson(pending)
    };

    public static JsonObject PendingJson(PendingUserQuestionSet pending)
    {
        var questions = new JsonArray();
        foreach (var question in pending.Questions) questions.Add(QuestionJson(question));
        return new JsonObject
        {
            ["conversationId"] = pending.ConversationId,
            ["requestId"] = pending.RequestId,
            ["createdAtMs"] = pending.CreatedAtMs,
            ["deadlineAtMs"] = pending.DeadlineAtMs,
            ["timeoutPolicy"] = TimeoutPolicyText(pending.TimeoutPolicy),
            ["questions"] = questions
        };
    }
}

public static class UserQuestionAnswerParser
{
    /// <summary>Parse the raw answer array without accepting implicit or mistyped
    /// fields. selection validation against the published question happens in
    /// <see cref="UserQuestionAnswerValidator"/> so an invalid draft never mutates state.</summary>
    public static bool TryParse(JsonArray? raw, out List<UserQuestionAnswerInput> answers, out string? error)
    {
        answers = [];
        error = null;
        if (raw is null) { error = "answers 必须是数组"; return false; }
        foreach (var node in raw)
        {
            if (node is not JsonObject obj) { error = "每条答案必须是对象"; return false; }
            if (obj.Any(property => property.Key is not ("id" or "status" or "selectedIds" or "custom")))
            { error = "每条答案只能包含 id、status、selectedIds 和可选 custom"; return false; }
            var id = ReadNonEmptyString(obj, "id");
            if (id is null) { error = "每条答案必须有非空的 id"; return false; }
            if (obj["status"] is not JsonValue statusValue || !statusValue.TryGetValue<string>(out var statusText)
                || !UserQuestionWire.TryParseStatus(statusText, out var status))
            { error = $"题目 {id} 的 status 无效"; return false; }
            if (obj["selectedIds"] is not JsonArray selectedArray)
            { error = $"题目 {id} 的 selectedIds 必须是数组"; return false; }
            var selected = new List<string>();
            foreach (var selectedNode in selectedArray)
            {
                if (selectedNode is not JsonValue selectedValue || !selectedValue.TryGetValue<string>(out var selectedId)
                    || string.IsNullOrWhiteSpace(selectedId))
                { error = $"题目 {id} 的 selectedIds 只能包含非空字符串"; return false; }
                selected.Add(selectedId);
            }
            string? custom = null;
            if (obj.TryGetPropertyValue("custom", out var customNode))
            {
                if (customNode is not JsonValue customValue || !customValue.TryGetValue<string>(out var customText))
                { error = $"题目 {id} 的 custom 必须是字符串"; return false; }
                custom = customText;
            }
            answers.Add(new(id, status, selected, custom));
        }
        return true;
    }

    private static string? ReadNonEmptyString(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text : null;
}

public static class UserQuestionAnswerValidator
{
    /// <summary>Validate every answer first, then normalize. Returned ids follow
    /// question order, selected ids and labels follow option order. A failure leaves
    /// all state untouched; callers must not apply partial answers.</summary>
    public static bool TryNormalize(
        PendingUserQuestionSet pending,
        IReadOnlyList<UserQuestionAnswerInput> input,
        out List<UserQuestionAnswerResult> results,
        out string? error)
    {
        results = [];
        error = null;
        var byId = new Dictionary<string, UserQuestionAnswerInput>(StringComparer.Ordinal);
        foreach (var answer in input)
        {
            if (answer is null || string.IsNullOrWhiteSpace(answer.Id)) { error = "答案缺少题目 id"; return false; }
            if (!Enum.IsDefined(answer.Status)) { error = $"题目 {answer.Id} 的 status 无效"; return false; }
            if (!byId.TryAdd(answer.Id, answer)) { error = $"题目 {answer.Id} 重复作答"; return false; }
        }
        if (byId.Count != pending.Questions.Count || pending.Questions.Any(q => !byId.ContainsKey(q.Id)))
        { error = "请回答本组的全部题目，不要遗漏或提交未知题目"; return false; }

        foreach (var (question, index) in pending.Questions.Select((q, i) => (q, i)))
        {
            var answer = byId[question.Id];
            var selected = answer.SelectedIds ?? [];
            var custom = answer.Custom?.Trim();
            if (custom is { Length: 0 }) custom = null;
            var selectedSet = new HashSet<string>(StringComparer.Ordinal);
            var customMessage = $"第 {index + 1} 题：";
            foreach (var selectedId in selected)
            {
                if (!selectedSet.Add(selectedId)) { error = customMessage + "不能重复选择同一选项"; return false; }
                if (!question.Options.Any(option => option.Id == selectedId))
                { error = customMessage + "选择了不存在的选项"; return false; }
            }
            if (answer.Status != UserQuestionAnswerStatus.Answered)
            {
                if (selected.Count > 0 || custom is not null)
                { error = customMessage + "选择跳过或交给 MolaGPT 决定时不能同时作答"; return false; }
            }
            else if (question.Options.Count == 0)
            {
                if (selected.Count > 0 || custom is null)
                { error = customMessage + "请填写文字回答"; return false; }
            }
            else if (question.MultiSelect)
            {
                if (selected.Count == 0 && custom is null)
                { error = customMessage + "请至少选择一项或填写其他回答"; return false; }
            }
            else
            {
                var hasPreset = selected.Count == 1;
                if (hasPreset == (custom is not null))
                { error = customMessage + (custom is not null ? "单选只能选择一个预设选项或填写其他回答" : "请选择一个选项或填写其他回答"); return false; }
                if (selected.Count > 1) { error = customMessage + "这是单选题，不能选择多项"; return false; }
            }

            var orderedIds = new List<string>();
            var labels = new List<string>();
            foreach (var option in question.Options)
            {
                if (!selectedSet.Contains(option.Id)) continue;
                orderedIds.Add(option.Id);
                labels.Add(option.Label);
            }
            results.Add(new(
                question.Id,
                answer.Status,
                orderedIds,
                labels,
                answer.Status == UserQuestionAnswerStatus.Answered ? custom : null));
        }
        return true;
    }
}
