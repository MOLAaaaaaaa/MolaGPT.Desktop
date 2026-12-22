using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.ViewModels;

namespace MolaGPT.Core.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private const string Conv = "chat_demo1";
    private const long StartMs = 1_800_000_000_000L;
    private const string QuestionsJson = """
        {"questions":[{"id":"layout","header":"布局","question":"报表用哪种布局？","options":[{"id":"cards","label":"卡片","description":"便于看关键指标","recommended":true},{"id":"table","label":"表格"}]},{"id":"formats","question":"需要哪些导出格式？","multiSelect":true,"options":[{"id":"pdf","label":"PDF","recommended":true},{"id":"csv","label":"CSV"}]},{"id":"audience","question":"报表主要给谁看？"},{"id":"title","question":"报表标题是什么？"}]}
        """;
    private const string AnswersJson = """
        {"answers":[{"id":"layout","status":"answered","selectedIds":["cards"]},{"id":"formats","status":"answered","selectedIds":["pdf","csv"],"custom":"Markdown"},{"id":"audience","status":"skipped","selectedIds":[]},{"id":"title","status":"delegated","selectedIds":[]}]}
        """;
    private const string ResultJson = """
        {"success":true,"source":"phone","answers":[{"id":"layout","status":"answered","selectedIds":["cards"],"selectedLabels":["卡片"]},{"id":"formats","status":"answered","selectedIds":["pdf","csv"],"selectedLabels":["PDF","CSV"],"custom":"Markdown"},{"id":"audience","status":"skipped","selectedIds":[],"selectedLabels":[]},{"id":"title","status":"delegated","selectedIds":[],"selectedLabels":[]}]}
        """;

    private static async Task<int> Main()
    {
        await Test("settings defaults, invalid storage and timer bounds", DefaultsAndStorage);
        await Test("tool schema, strict question parsing and pure-text defaults", ToolSchemaAndParser);
        await Test("sample A to B to C once; duplicate group refused; second client resolved", HappyPath);
        await Test("default 290s waits at 289s and times out exactly at 290s once", DefaultDeadline);
        await Test("late submit at deadline is timeout even before timer callback", LateSubmitAtDeadline);
        await Test("60s snapshot survives settings change; next group reads new policy", ConfiguredSnapshot);
        await Test("timeout skipped policy returns all skipped and timeout source", TimeoutSkipped);
        await Test("invalid answers never partially mutate a pending group", InvalidAnswers);
        await Test("conversation and request isolation plus a new group after settlement", CrossConversation);
        await Test("cancellation is not a timeout; old timer cannot touch a new group", CancellationAndStaleTimer);
        await Test("racing desktop and phone submits have one winner", RacingSubmits);
        await Test("early timer callback reschedules the same fixed deadline", EarlyTimer);
        await Test("wire snapshots, event payloads and capability negotiation", WireShapes);
        await Test("completed tool history is readable, running history is not answerable", History);
        await Test("desktop card: recommended not preselected, mixed types, explicit submit", CardSubmit);
        await Test("desktop card keeps independent local drafts across conversations", CardConversationSwitch);
        await Test("desktop card ignores delayed old resolution after a new group", CardStaleResolution);
        await Test("question-specific tool status", QuestionStatus);
        await Test("typed question history pairs by id and preserves multiline answers", QuestionReview);
        await Test("other field, undo skip and replace delegation", CardEditing);
        await Test("countdown thresholds and disabled late navigation", CardCountdown);
        await Test("phone notice expires and stays local to a request", CardPhoneNotice);
        Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Test(string name, Func<Task> body)
    {
        try { await body(); _passed++; Console.WriteLine("PASS " + name); }
        catch (Exception ex) { _failed++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected <{expected}> got <{actual}>");
    }
    private static async Task ThrowsAsync<T>(Func<Task> action, string what) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        catch (Exception ex) { throw new Exception($"{what}: got {ex.GetType().Name}, expected {typeof(T).Name}"); }
        throw new Exception($"{what}: expected {typeof(T).Name}");
    }
    private static void Eventually(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(3)) throw new Exception("Timed out waiting: " + what);
            Thread.Sleep(2);
        }
    }

    private static List<UserQuestion> Questions()
    {
        Check(UserQuestionTool.TryParseQuestions(QuestionsJson, out var questions, out var error), error ?? "questions parse");
        return questions;
    }
    private static List<UserQuestionAnswerInput> ParsedAnswers()
    {
        Check(UserQuestionAnswerParser.TryParse(JsonNode.Parse(AnswersJson)!["answers"]!.AsArray(), out var answers, out var error), error ?? "answers parse");
        return answers;
    }
    private static List<UserQuestionAnswerInput> FreshAnswers() =>
    [
        new("layout", UserQuestionAnswerStatus.Answered, ["cards"]),
        new("formats", UserQuestionAnswerStatus.Answered, ["pdf", "csv"], "Markdown"),
        new("audience", UserQuestionAnswerStatus.Skipped, []),
        new("title", UserQuestionAnswerStatus.Delegated, [])
    ];
    private static UserQuestionService NewService(FakeTimeProvider clock, Func<UserQuestionSettings>? settings = null) =>
        new(settings ?? (() => new UserQuestionSettings(290, UserQuestionTimeoutPolicy.Delegated)), clock);

    private static Task DefaultsAndStorage()
    {
        var defaults = UserQuestionDefaults.FromStorage(_ => null);
        Eq(290, defaults.TimeoutSeconds, "default seconds"); Eq(UserQuestionTimeoutPolicy.Delegated, defaults.TimeoutPolicy, "default policy");
        Eq("ask_user_question", UserQuestionDefaults.ToolName, "tool name");
        foreach (var bad in new[] { "0", "-1", "abc", "1.5", "+60", " 60", "60 ", "", "4294968", "99999999999999999999" })
            Eq(290, UserQuestionDefaults.FromStorage(k => k == UserQuestionDefaults.TimeoutSecondsKey ? bad : null).TimeoutSeconds, "bad storage " + bad);
        Eq(4_294_967, UserQuestionDefaults.FromStorage(k => k == UserQuestionDefaults.TimeoutSecondsKey ? "4294967" : null).TimeoutSeconds, "max seconds");
        Eq(UserQuestionTimeoutPolicy.Skipped, UserQuestionDefaults.FromStorage(k => k == UserQuestionDefaults.TimeoutPolicyKey ? "skipped" : null).TimeoutPolicy, "skipped");
        Eq(UserQuestionTimeoutPolicy.Delegated, UserQuestionDefaults.FromStorage(k => k == UserQuestionDefaults.TimeoutPolicyKey ? "bogus" : null).TimeoutPolicy, "bad policy");
        var normalized = UserQuestionDefaults.Normalize(new UserQuestionSettings(0, (UserQuestionTimeoutPolicy)99));
        Eq(290, normalized.TimeoutSeconds, "normalize seconds"); Eq(UserQuestionTimeoutPolicy.Delegated, normalized.TimeoutPolicy, "normalize policy");
        return Task.CompletedTask;
    }

    private static Task ToolSchemaAndParser()
    {
        var definition = System.Text.Json.JsonSerializer.SerializeToNode(UserQuestionTool.BuildOpenAiToolDefinition())!.AsObject();
        Eq("function", (string?)definition["type"], "definition type");
        var function = definition["function"]!.AsObject(); Eq("ask_user_question", (string?)function["name"], "schema name");
        var schema = function["parameters"]!.AsObject(); Eq("object", (string?)schema["type"], "schema type");
        var questions = schema["properties"]!["questions"]!.AsObject();
        Eq(1, questions["minItems"]!.GetValue<int>(), "minItems"); Eq(4, questions["maxItems"]!.GetValue<int>(), "maxItems");
        Check(schema["required"]!.AsArray().Any(n => (string?)n == "questions"), "questions required");
        var item = questions["items"]!.AsObject();
        Check(item["required"]!.AsArray().Any(n => (string?)n == "id") && item["required"]!.AsArray().Any(n => (string?)n == "question"), "id/question required");
        Check((bool)item["properties"]!["multiSelect"]!["default"]! == false, "multiSelect schema default false");
        Check((bool)item["properties"]!["options"]!["items"]!["properties"]!["recommended"]!["default"]! == false, "recommended schema default false");
        Check(item["properties"]!["options"]!["items"]!["additionalProperties"]!.GetValue<bool>() == false, "strict option schema");

        var sample = Questions(); Eq(4, sample.Count, "sample count");
        Eq("布局", sample[0].Header, "header"); Eq(false, sample[0].MultiSelect, "omitted multiSelect is single");
        Check(UserQuestionTool.TryParseQuestions(@"{""questions"":[{""id"":""q"",""question"":""Q""}]}", out var minimal, out _), "minimal text question");
        Eq(0, minimal[0].Options.Count, "omitted options pure text");
        foreach (var bad in new[]
        {
            @"not json", @"[]", @"{}", @"{""questions"":[]}", @"{""questions"":null}", @"{""questions"":[{""id"":""q"",""question"":""Q""}],""extra"":1}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""multiSelect"":true}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""options"":[],""multiSelect"":true}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""header"":null}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""options"":null}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""unknown"":1}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""multiSelect"":""true""}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""options"":[{""id"":""a"",""label"":""A"",""recommended"":""yes""}]}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""options"":[{""id"":""a"",""label"":""A"",""extra"":1}]}]}", @"{""questions"":[{""id"":""q"",""question"":""Q"",""options"":[{""id"":""a"",""label"":""A""},{""id"":""a"",""label"":""B""}]}]}", @"{""questions"":[{""id"":""q"",""question"":"" ""}]}", @"{""questions"":[{""id"":""q"",""question"":""Q""},{""id"":""q"",""question"":""R""}]}", @"{""questions"":[{""id"":""a"",""question"":""Q""},{""id"":""b"",""question"":""Q""},{""id"":""c"",""question"":""Q""},{""id"":""d"",""question"":""Q""},{""id"":""e"",""question"":""Q""}]}"
        }) Check(!UserQuestionTool.TryParseQuestions(bad, out _, out _), "accepted invalid args: " + bad);
        return Task.CompletedTask;
    }

    private static async Task HappyPath()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn-7", Questions(), CancellationToken.None);
        var pending = service.GetPending(Conv) ?? throw new Exception("pending not published");
        Eq(StartMs, pending.CreatedAtMs, "createdAtMs"); Eq(StartMs + 290_000, pending.DeadlineAtMs, "deadlineAtMs");
        Check(pending.RequestId.Length > 10, "host-generated request id"); Eq(1, service.GetPendingCount(Conv), "pending group count");
        await ThrowsAsync<UserQuestionPendingException>(() => service.AskAsync(Conv, "turn-8", Questions().Take(1).ToList(), CancellationToken.None), "second group refused");
        Eq(pending.RequestId, service.GetPending(Conv)?.RequestId, "second group did not overwrite"); Eq(1, events.Count(e => e.Pending is not null), "only one publish");
        var parsed = ParsedAnswers(); Eq(4, parsed.Count, "B answers");
        var outcome = service.Submit(Conv, pending.RequestId, parsed, UserQuestionSource.Phone);
        Eq(UserQuestionSubmitKind.Accepted, outcome.Kind, "phone accepted");
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Eq("phone", result.Source, "tool result source");
        Eq("submitted", outcome.Resolution!.Reason, "resolution reason"); Eq("phone", outcome.Resolution.Source, "resolution source");
        Check(outcome.Resolution.Result is not null && outcome.Resolution.Result.Source == "phone", "resolution carries normalized result");
        Check(JsonNode.DeepEquals(JsonNode.Parse(ResultJson), JsonNode.Parse(UserQuestionTool.SerializeSuccess(result))), "sample C result mismatch: " + UserQuestionTool.SerializeSuccess(result));
        Eventually(() => events.Count(e => e.Resolution is not null) == 1, "one resolution event");
        var resolution = events.Single(e => e.Resolution is not null).Resolution!;
        Eq("submitted", resolution.Reason, "reason"); Eq("phone", resolution.Source, "resolution source field"); Eq(0, service.GetPendingCount(Conv), "pending count zero");
        var late = service.Submit(Conv, pending.RequestId, parsed, UserQuestionSource.Desktop); Eq(UserQuestionSubmitKind.Resolved, late.Kind, "second submit resolved");
        Check(!service.CancelConversation(Conv), "nothing left to cancel"); Eq(1, events.Count(e => e.Resolution is not null), "no second completion");
    }

    private static async Task DefaultDeadline()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        clock.Advance(289_000); Check(!waiting.IsCompleted, "completed before 289s"); Check(service.GetPending(Conv) is not null, "not pending at 289s");
        clock.Advance(999); Check(!waiting.IsCompleted, "completed before 290s");
        clock.Advance(1); var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Eq("timeout", result.Source, "timeout source"); Eq(4, result.Answers.Count, "all questions answered by timeout");
        Check(result.Answers.All(a => a.Status == UserQuestionAnswerStatus.Delegated && a.SelectedIds.Count == 0 && a.SelectedLabels.Count == 0 && a.Custom is null), "entire group delegated without drafts");
        Eventually(() => events.Count(e => e.Resolution is not null) == 1, "one timeout resolution");
        var resolution = events.Single(e => e.Resolution is not null).Resolution!; Eq(2, events.Count, "single publish + single resolution");
        Eq("timeout", resolution.Reason, "reason"); Eq("timeout", resolution.Source, "source"); Eq(pending.RequestId, resolution.RequestId, "same request");
        Eq(UserQuestionSubmitKind.Resolved, service.Submit(Conv, pending.RequestId, FreshAnswers(), UserQuestionSource.Desktop).Kind, "timeout closes request");
        clock.Advance(5000); Eq(1, events.Count(e => e.Resolution is not null), "late timer has no effect");
    }

    private static async Task LateSubmitAtDeadline()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        clock.SetNow(pending.DeadlineAtMs); // no timer callback yet
        var late = service.Submit(Conv, pending.RequestId, FreshAnswers(), UserQuestionSource.Desktop);
        Eq(UserQuestionSubmitKind.Resolved, late.Kind, "deadline submit refused"); Eq("timeout", late.Resolution?.Reason, "deadline is timeout"); Eq("timeout", late.Resolution?.Source, "timeout source");
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", result.Source, "tool sees timeout");
        clock.Advance(290_000); Eq(1, events.Count(e => e.Resolution is not null), "stale timer did not resolve twice");
    }

    private static async Task ConfiguredSnapshot()
    {
        var clock = new FakeTimeProvider(StartMs); var settings = new UserQuestionSettings(60, UserQuestionTimeoutPolicy.Delegated);
        var service = NewService(clock, () => settings);
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        Eq(StartMs + 60_000, pending.DeadlineAtMs, "60s deadline");
        settings = new UserQuestionSettings(10, UserQuestionTimeoutPolicy.Skipped);
        Eq(StartMs + 60_000, service.GetPending(Conv)!.DeadlineAtMs, "published deadline unchanged"); Eq(UserQuestionTimeoutPolicy.Delegated, service.GetPending(Conv)!.TimeoutPolicy, "published policy unchanged");
        clock.Advance(59_999); Check(!waiting.IsCompleted && service.GetPending(Conv) is not null, "still waiting before 60s");
        clock.Advance(1); var first = await waiting.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", first.Source, "first timeout source");
        Check(first.Answers.All(a => a.Status == UserQuestionAnswerStatus.Delegated), "old group keeps delegated policy");
        var secondWait = service.AskAsync(Conv, "turn-2", Questions().Take(1).ToList(), CancellationToken.None); var second = service.GetPending(Conv)!;
        Eq(10_000L, second.DeadlineAtMs - second.CreatedAtMs, "next group uses new seconds"); Eq(UserQuestionTimeoutPolicy.Skipped, second.TimeoutPolicy, "next group uses new policy");
        clock.Advance(9_999); Check(!secondWait.IsCompleted, "new 10s deadline not short"); clock.Advance(1);
        var secondResult = await secondWait.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", secondResult.Source, "second timeout"); Check(secondResult.Answers.All(a => a.Status == UserQuestionAnswerStatus.Skipped), "new skipped policy");
    }

    private static async Task TimeoutSkipped()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock, () => new(290, UserQuestionTimeoutPolicy.Skipped));
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None);
        clock.Advance(290_000); var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Eq("timeout", result.Source, "source timeout"); Eq(4, result.Answers.Count, "four results");
        Check(result.Answers.All(a => a.Status == UserQuestionAnswerStatus.Skipped && a.SelectedIds.Count == 0 && a.SelectedLabels.Count == 0 && a.Custom is null), "all skipped");
        Eventually(() => events.Count(e => e.Resolution is not null) == 1, "resolution event");
        Eq("timeout", events.Single(e => e.Resolution is not null).Resolution!.Source, "resolution timeout source");
    }

    private static async Task InvalidAnswers()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        void Invalid(List<UserQuestionAnswerInput> input, string why)
        {
            var outcome = service.Submit(Conv, pending.RequestId, input, UserQuestionSource.Desktop);
            Eq(UserQuestionSubmitKind.Invalid, outcome.Kind, why); Check(!string.IsNullOrWhiteSpace(outcome.Error), why + " needs error message");
            Eq(pending.RequestId, service.GetPending(Conv)?.RequestId, why + " must not clear the group"); Check(!waiting.IsCompleted, why + " must not settle the tool");
        }
        var a = FreshAnswers(); a[0] = a[0] with { SelectedIds = ["cards", "table"] }; Invalid(a, "single with two presets");
        Invalid(FreshAnswers().Take(3).ToList(), "missing one question");
        a = FreshAnswers(); a[0] = a[0] with { SelectedIds = ["cards", "cards"] }; Invalid(a, "duplicate option");
        a = FreshAnswers(); a[0] = a[0] with { SelectedIds = ["missing"] }; Invalid(a, "unknown option");
        a = FreshAnswers(); a[0] = a[0] with { SelectedIds = ["pdf"] }; Invalid(a, "option from another question");
        a = FreshAnswers(); a[0] = a[0] with { Custom = "also text" }; Invalid(a, "single preset plus custom");
        a = FreshAnswers(); a[0] = a[0] with { SelectedIds = [] }; Invalid(a, "single answered with no selection");
        a = FreshAnswers(); a[2] = a[2] with { Status = UserQuestionAnswerStatus.Answered, Custom = "   " }; Invalid(a, "text answer only whitespace");
        a = FreshAnswers(); a[2] = a[2] with { Status = UserQuestionAnswerStatus.Skipped, Custom = "text" }; Invalid(a, "skipped with custom");
        a = FreshAnswers(); a[2] = a[2] with { Status = UserQuestionAnswerStatus.Delegated, SelectedIds = ["cards"] }; Invalid(a, "delegated with selected IDs");
        a = FreshAnswers(); a.Add(new("extra", UserQuestionAnswerStatus.Skipped, [])); Invalid(a, "extra unknown answer");
        a = FreshAnswers(); a.Add(a[0]); Invalid(a, "duplicate answer entry");
        a = FreshAnswers(); a[0] = a[0] with { Status = (UserQuestionAnswerStatus)77, SelectedIds = [] }; Invalid(a, "unknown status enum");
        a = FreshAnswers(); a[1] = a[1] with { SelectedIds = [] , Custom = "  " }; Invalid(a, "multi with neither selection nor text");
        Eq(1, events.Count, "invalid submissions did not notify a transition");
        a = FreshAnswers(); a[1] = a[1] with { SelectedIds = ["csv", "pdf"], Custom = "  Markdown  " }; a[2] = a[2] with { Custom = "   " };
        Eq(UserQuestionSubmitKind.Accepted, service.Submit(Conv, pending.RequestId, a, UserQuestionSource.Desktop).Kind, "corrected full answer accepted");
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2)); Eq("desktop", result.Source, "desktop source");
        Eq("pdf,csv", string.Join(",", result.Answers[1].SelectedIds), "options normalized to model order"); Eq("PDF,CSV", string.Join(",", result.Answers[1].SelectedLabels), "labels in option order"); Eq("Markdown", result.Answers[1].Custom, "custom trimmed");
        Eq(UserQuestionAnswerStatus.Skipped, result.Answers[2].Status, "skipped remains skipped"); Eq(null, result.Answers[2].Custom, "skipped has no custom");
        Eq("desktop", result.Answers[3].Status == UserQuestionAnswerStatus.Delegated ? result.Source : "bad", "delegated status preserved");
    }

    private static async Task CrossConversation()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var a = service.AskAsync("chat_a", "turn-a", Questions(), CancellationToken.None); var pa = service.GetPending("chat_a")!;
        var b = service.AskAsync("chat_b", "turn-b", Questions(), CancellationToken.None); var pb = service.GetPending("chat_b")!;
        Check(pa.RequestId != pb.RequestId, "request ids are per group"); Eq(2, service.Snapshot().Count, "two conversations can wait independently");
        Eq(UserQuestionSubmitKind.Resolved, service.Submit("chat_a", pb.RequestId, FreshAnswers(), UserQuestionSource.Phone).Kind, "cross-conversation request refused");
        Eq(pa.RequestId, service.GetPending("chat_a")?.RequestId, "A untouched"); Eq(pb.RequestId, service.GetPending("chat_b")?.RequestId, "B untouched");
        Eq(UserQuestionSubmitKind.Resolved, service.Submit("chat_b", pa.RequestId, FreshAnswers(), UserQuestionSource.Phone).Kind, "reverse cross request refused");
        Check(service.CancelConversation("chat_a"), "cancel A"); await ThrowsAsync<OperationCanceledException>(() => a, "A tool canceled"); Check(service.GetPending("chat_b") is not null, "B survives A cancellation");
        clock.Advance(290_000); var br = await b.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", br.Source, "B timed out independently");
        var next = service.AskAsync("chat_a", "turn-a2", Questions().Take(1).ToList(), CancellationToken.None); var old = pa.RequestId; var newPending = service.GetPending("chat_a")!; Check(newPending.RequestId != old, "new group has a fresh id");
        Eq(UserQuestionSubmitKind.Resolved, service.Submit("chat_a", old, FreshAnswers().Take(1).ToList(), UserQuestionSource.Desktop).Kind, "late old request cannot settle new group"); Eq(newPending.RequestId, service.GetPending("chat_a")?.RequestId, "new group still active");
        service.CancelConversation("chat_a"); await ThrowsAsync<OperationCanceledException>(() => next, "new group cleanup");
    }

    private static async Task CancellationAndStaleTimer()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        using var cts = new CancellationTokenSource();
        var waiting = service.AskAsync(Conv, "turn", Questions(), cts.Token); _ = service.GetPending(Conv) ?? throw new Exception("pending missing"); var oldTimer = clock.LastTimer();
        cts.Cancel(); await ThrowsAsync<OperationCanceledException>(() => waiting, "canceled wait"); Check(service.GetPending(Conv) is null, "cancel clears active reference");
        Eventually(() => events.Count(e => e.Resolution is not null) == 1, "cancel resolution event");
        var cancelled = events.Single(e => e.Resolution is not null).Resolution!; Eq("cancelled", cancelled.Reason, "cancel reason"); Eq(null, cancelled.Source, "cancel source null"); Check(cancelled.Result is null, "cancel has no success result");
        Check(!service.CancelConversation(Conv), "already canceled");
        var next = service.AskAsync(Conv, "turn2", Questions().Take(1).ToList(), CancellationToken.None); var nextPending = service.GetPending(Conv)!;
        clock.FireNow(oldTimer); // simulate stale callback after disposal
        Check(service.GetPending(Conv)?.RequestId == nextPending.RequestId, "old timer did not cancel new group"); Check(!next.IsCompleted, "new group still waiting"); Eq(1, events.Count(e => e.Resolution is not null), "stale timer no new event");
        clock.Advance(290_000); var result = await next.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", result.Source, "new group resolves normally");
        using var pre = new CancellationTokenSource(); pre.Cancel();
        var preWait = service.AskAsync("chat_pre", "turn", Questions(), pre.Token); await ThrowsAsync<OperationCanceledException>(() => preWait, "already canceled"); Check(service.GetPending("chat_pre") is null, "pre-canceled never publishes");
    }

    private static async Task RacingSubmits()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var question = new UserQuestion("q", "Race?", null, [new UserQuestionOption("a", "A"), new UserQuestionOption("b", "B")]);
        for (var i = 0; i < 24; i++)
        {
            var conv = "chat_race_" + i;
            var waiting = service.AskAsync(conv, "turn", [question], CancellationToken.None); var pending = service.GetPending(conv)!;
            using var go = new ManualResetEventSlim(false); var accepted = 0;
            Task<string> Submit(UserQuestionSource source, string id) => Task.Run(() => { go.Wait(); var outcome = service.Submit(conv, pending.RequestId, [new("q", UserQuestionAnswerStatus.Answered, [id])], source); if (outcome.Kind == UserQuestionSubmitKind.Accepted) Interlocked.Increment(ref accepted); return id; });
            var desktop = Submit(UserQuestionSource.Desktop, "a"); var phone = Submit(UserQuestionSource.Phone, "b"); go.Set(); await Task.WhenAll(desktop, phone);
            var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2)); Eq(1, accepted, "exactly one accepted in race " + i);
            Eq(result.Source == "desktop" ? "a" : "b", result.Answers[0].SelectedIds[0], "winner answers are the tool result");
            Check(result.Source is "desktop" or "phone", "client source"); Eq(0, service.GetPendingCount(conv), "race leaves no active group");
        }
    }

    private static async Task EarlyTimer()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var events = new ConcurrentQueue<UserQuestionChange>(); service.Changed += events.Enqueue;
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        clock.FireNow(clock.LastTimer()); // early wake, at createdAt
        Eq(pending.RequestId, service.GetPending(Conv)?.RequestId, "early wake does not settle"); Check(!waiting.IsCompleted, "tool still waiting after early wake");
        clock.Advance(pending.DeadlineAtMs - clock.NowMs - 1); Check(!waiting.IsCompleted, "rescheduled deadline not shortened");
        clock.Advance(1); var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2)); Eq("timeout", result.Source, "eventually timeout");
        Eq(1, events.Count(e => e.Resolution is not null), "single timeout after early wake");
    }

    private static async Task WireShapes()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None); var pending = service.GetPending(Conv)!;
        var json = UserQuestionWire.PendingJson(pending);
        Eq(Conv, (string?)json["conversationId"], "conversationId"); Eq(pending.RequestId, (string?)json["requestId"], "requestId"); Eq(StartMs, json["createdAtMs"]!.GetValue<long>(), "createdAtMs"); Eq(StartMs + 290_000, json["deadlineAtMs"]!.GetValue<long>(), "deadlineAtMs"); Eq("delegated", (string?)json["timeoutPolicy"], "policy wire value");
        var qs = json["questions"]!.AsArray(); Eq(4, qs.Count, "wire questions"); Check(qs[0]!.AsObject().ContainsKey("multiSelect") && !qs[0]!["multiSelect"]!.GetValue<bool>(), "multiSelect emitted as false"); Check(qs[1]!["multiSelect"]!.GetValue<bool>(), "multi true"); Check(qs[0]!["options"]![0]!.AsObject().ContainsKey("recommended"), "recommended explicitly emitted"); Eq(false, qs[1]!["options"]![1]!["recommended"]!.GetValue<bool>(), "recommended false emitted");
        var published = new UserQuestionChange(Conv, pending, null, StartMs + 11); var qEvent = UserQuestionWire.QuestionEventData(published);
        Eq(StartMs + 11, qEvent["serverNowMs"]!.GetValue<long>(), "event clock"); Check(JsonNode.DeepEquals(qEvent["pendingQuestion"], json), "pendingQuestion snapshot");
        var resolved = new UserQuestionResolution(pending.RequestId, "submitted", "phone"); var rEvent = UserQuestionWire.ResolutionEventData(new UserQuestionChange(Conv, null, resolved, StartMs + 12));
        Eq("submitted", (string?)rEvent["reason"], "resolution reason"); Eq("phone", (string?)rEvent["source"], "resolution source"); Eq(pending.RequestId, (string?)rEvent["requestId"], "resolution request"); Check(!rEvent.ContainsKey("answers") && !rEvent.ContainsKey("questions"), "resolution carries no body");
        var cancelEvent = UserQuestionWire.ResolutionEventData(new UserQuestionChange(Conv, null, new(pending.RequestId, "cancelled", null), StartMs + 13));
        Check(cancelEvent.ContainsKey("source") && cancelEvent["source"] is null, "cancelled source is explicit JSON null");
        var open = UserQuestionWire.OpenQuestionData(pending, StartMs + 14); Check(open["userQuestionsV1"]!.GetValue<bool>(), "desktop capability advertised"); Eq(StartMs + 14, open["serverNowMs"]!.GetValue<long>(), "open serverNowMs"); Check(JsonNode.DeepEquals(open["pendingQuestion"], json), "open pendingQuestion");
        var empty = UserQuestionWire.OpenQuestionData(null, StartMs); Check(empty.ContainsKey("pendingQuestion") && empty["pendingQuestion"] is null, "empty pendingQuestion is explicit null");
        Check(UserQuestionWire.DeclaresV1(new JsonObject { ["userQuestionsV1"] = true }), "capability true");
        Check(!UserQuestionWire.DeclaresV1(new JsonObject { ["userQuestionsV1"] = "true" }), "capability must be boolean");
        Check(!UserQuestionWire.DeclaresV1(new JsonObject { ["userQuestionsV1"] = false }), "capability false"); Check(!UserQuestionWire.DeclaresV1(new JsonObject()), "capability missing");
        Eq("null", UserQuestionWire.SourceText(null), "cancelled source wire null");
        var pj = UserQuestionWire.PendingJson(pending); pj["questions"]![0]!["question"] = "MUTATED"; Eq("报表用哪种布局？", service.GetPending(Conv)!.Questions[0].Question, "wire event is detached from snapshot");
        service.CancelConversation(Conv); await ThrowsAsync<OperationCanceledException>(() => waiting, "wire test cleanup");
    }

    private static Task History()
    {
        var questions = Questions(); var pending = new PendingUserQuestionSet(Conv, "req", StartMs, StartMs + 290_000, UserQuestionTimeoutPolicy.Delegated, questions);
        Check(UserQuestionAnswerValidator.TryNormalize(pending, ParsedAnswers(), out var normalized, out var error), error ?? "normalize");
        var success = UserQuestionTool.SerializeSuccess(new UserQuestionResult("phone", normalized));
        var options = new LocalToolOptions(false, false, UserQuestions: true);
        var done = ToolDeltaBuilder.BuildToolDelta("call1", UserQuestionDefaults.ToolName, QuestionsJson, options, "completed", success);
        Eq("向你提问", done.Label, "history label"); Eq("报表用哪种布局？ 等 4 题", done.Summary, "history summary");
        Check(done.Detail is not null && done.Detail.Contains("由手机作答") && done.Detail.Contains("卡片") && done.Detail.Contains("PDF、CSV；其他：Markdown") && done.Detail.Contains("已跳过（未决）") && done.Detail.Contains("交给 Agent 决定"), "history detail: " + done.Detail);
        var running = ToolDeltaBuilder.BuildToolDelta("call2", UserQuestionDefaults.ToolName, QuestionsJson, options, "running", null);
        Check(running.Detail is not null && running.Detail.Contains("输入框上方卡片作答"), "running read-only detail"); Check(running.Summary is not null && running.Summary.Contains("报表用哪种布局？"), "running summary describes the questions, not a result");
        var cancelled = ToolDeltaBuilder.BuildToolDelta("call3", UserQuestionDefaults.ToolName, QuestionsJson, options, "cancelled", null); Check(cancelled.Detail is not null && cancelled.Detail.Contains("已取消"), "cancelled history");
        var truncated = ToolDeltaBuilder.BuildToolDelta("call4", UserQuestionDefaults.ToolName, QuestionsJson, options, "completed", "{\"success\":true"); Check(truncated.Detail is not null && truncated.Detail.Contains("不能用于作答"), "truncated history is never answerable");
        var textOnly = UserQuestionTool.SuccessJson(new UserQuestionResult("desktop", [new UserQuestionAnswerResult("title", UserQuestionAnswerStatus.Answered, [], [], "月度报表")])); Eq("月度报表", (string?)textOnly["answers"]![0]!["custom"], "tool result custom"); Check(textOnly["answers"]![0]!.AsObject().ContainsKey("selectedLabels"), "tool success has selectedLabels");
        return Task.CompletedTask;
    }

    private static Task QuestionReview()
    {
        var tool = new ToolCallViewModel("q", UserQuestionDefaults.ToolName);
        tool.Apply(new("q", tool.Name, "running", ArgumentsJson: QuestionsJson));
        Check(!tool.HasQuestionReview, "no pending review");
        // The result delta need not contain the arguments, and answers need not be ordered.
        const string shuffled = """
            {"success":true,"source":"phone","answers":[
              {"id":"title","status":"answered","custom":"标题 → A\n第二行"},
              {"id":"audience","status":"skipped"},
              {"id":"formats","status":"answered","selectedIds":["csv","pdf"],"custom":"Markdown"},
              {"id":"layout","status":"delegated"}]}
            """;
        tool.Apply(new("q", tool.Name, "completed", ResultPreviewJson: shuffled));
        Eq("4 题 · 由手机作答", tool.HeaderArgPreview, "compact source and count");
        var items = tool.QuestionReview!.Items;
        Eq(4, items.Count, "one item per answer");
        Eq("报表用哪种布局？", items[0].Question, "original question order");
        Eq("交给 Agent 决定", items[0].Answer, "delegation");
        Eq("PDF、CSV\n其他：Markdown", items[1].DisplayAnswer, "option labels from stored ids");
        Check(!items[2].IsAnswered && items[2].Answer.Contains("跳过"), "skip not a selection");
        Eq("标题 → A\n第二行", items[3].Answer, "verbatim multiline answer, no detail splitting");
        tool.Status = "interrupted";
        Check(!tool.HasQuestionReview, "no stale card after interruption");
        tool.Apply(new("q", tool.Name, "completed", ResultPreviewJson: shuffled.Replace("audience", "title")));
        Check(!tool.HasQuestionReview && tool.StatusText != "已回答", "ambiguous duplicate ids rejected");
        tool.ResultPreviewJson = UserQuestionTool.SerializeSuccess(new("phone",
            [new("title", UserQuestionAnswerStatus.Answered, [], [], "最后一题")]));
        Check(tool.QuestionReview?.Items[3].Answer == "最后一题" && tool.QuestionReview.Items[0].Answer == "未保留回答"
            && tool.StatusText != "已回答", "partial record preserves question numbers without inventing answers");
        tool.ResultPreviewJson = ResultJson[..^5];
        Check(!tool.HasQuestionReview, "truncation never fabricates answers");
        tool.ResultPreviewJson = UserQuestionTool.SerializeSuccess(new("timeout",
            Questions().Select(q => new UserQuestionAnswerResult(q.Id, UserQuestionAnswerStatus.Skipped, [], [], null)).ToArray()));
        Check(tool.QuestionReview!.Items.All(i => !i.IsAnswered && i.Answer.Contains("已超时")), "timeout outcomes only");
        return Task.CompletedTask;
    }

    private static Task QuestionStatus()
    {
        var tool = new ToolCallViewModel("q", UserQuestionDefaults.ToolName);
        void Update(string status, string? result = null) => tool.Apply(
            ToolDeltaBuilder.BuildToolDelta("q", tool.Name, QuestionsJson, null, status, result));
        Update("preparing"); Eq("准备调用", tool.StatusText, "preparing");
        Update("running"); Eq("等待回答", tool.StatusText, "waiting");
        Update("completed", ResultJson); Eq("已回答", tool.StatusText, "answered");
        Update("completed", UserQuestionTool.SerializeSuccess(new("phone", [])));
        Eq("已处理", tool.StatusText, "incomplete result not treated as an answer");
        Update("completed", UserQuestionTool.SerializeSuccess(new("timeout",
            [new("layout", UserQuestionAnswerStatus.Delegated, [], [], null)])));
        Eq("已超时", tool.StatusText, "timeout");
        Update("cancelled"); Eq("已取消", tool.StatusText, "cancelled");
        Update("completed", "{"); Eq("已处理", tool.StatusText, "truncated result not shown as answered");
        Update("error"); Check(tool.IsError && tool.StatusText == "失败", "failed question remains an error");
        return Task.CompletedTask;
    }

    private static async Task CardEditing()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var card = new UserQuestionCardViewModel(service, a => a(), clock);
        card.ShowConversation(Conv);
        var wait = service.AskAsync(Conv, "edit", Questions(), CancellationToken.None);
        Check(card.ShowOtherButton && !card.ShowCustomInput && card.MultipleOptions is null, "collapsed other");
        card.Options[0].IsSelected = true;
        card.ExpandOtherCommand.Execute(null);
        Check(card.ShowCustomInput && card.Options[0].IsSelected, "expanding alone does not answer");
        card.CustomText = "custom";
        Check(card.Options.All(o => !o.IsSelected), "custom clears single selection");
        card.SkipModeCommand.Execute(null);
        Check(card.IsCurrentSkipped && card.CustomText.Length == 0, "skip hides previous answer");
        card.SkipModeCommand.Execute(null);
        Check(card.IsCurrentAnswered && card.CustomText == "custom", "undo skip restores answer");
        card.DelegateModeCommand.Execute(null);
        card.Options[1].IsSelected = true;
        Check(card.IsCurrentAnswered && !card.ShowCustomInput && card.CustomText.Length == 0, "choose to undo delegation");
        card.NextCommand.Execute(null);
        card.Options[0].IsSelected = true; card.CustomText = "old";
        card.SkipModeCommand.Execute(null); card.Options[1].IsSelected = true;
        Check(card.IsCurrentAnswered && card.SingleOptions is null, "new multi answer");
        card.NextCommand.Execute(null);
        Check(card.ShowCustomInput && !card.ShowOtherButton, "pure text is expanded");
        card.CustomText = "old"; card.DelegateModeCommand.Execute(null);
        card.NextCommand.Execute(null); card.CustomText = "report";
        card.SubmitCommand.Execute(null);
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Eq("table", result.Answers[0].SelectedIds.Single(), "single choice");
        Eq("csv", result.Answers[1].SelectedIds.Single(), "stale selections not revived");
        Check(result.Answers[1].Custom is null && result.Answers[2].Custom is null, "no stale custom values");
        Eq("report", result.Answers[3].Custom, "text answer");
    }

    private static async Task CardCountdown()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var card = new UserQuestionCardViewModel(service, a => a(), clock);
        card.ShowConversation(Conv);
        var wait = service.AskAsync(Conv, "timer", Questions(), CancellationToken.None);
        clock.Advance(229_000);
        Check(card.CountdownText == "01:01" && !card.IsCountdownWarning && !card.IsCountdownCritical, "normal timer");
        clock.Advance(1000);
        Check(card.CountdownText == "01:00" && card.IsCountdownWarning && !card.IsCountdownCritical, "warning at 60");
        clock.Advance(45_000);
        Check(card.CountdownText == "00:15" && !card.IsCountdownWarning && card.IsCountdownCritical, "critical at 15");
        clock.SetNow(StartMs + 290_000);
        card.ShowConversation(Conv);
        Check(!card.IsInteractionEnabled && !card.NextCommand.CanExecute(null) && card.CountdownText == "正在结算…", "clock does not submit");
        clock.Advance(0);
        Eq("timeout", (await wait.WaitAsync(TimeSpan.FromSeconds(2))).Source, "service settles");
        Check(!card.IsVisible && !card.ShowPhoneNotice, "timeout hides card");
    }

    private static async Task CardPhoneNotice()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var card = new UserQuestionCardViewModel(service, a => a(), clock);
        card.ShowConversation(Conv);
        async Task AnswerOnPhone()
        {
            var wait = service.AskAsync(Conv, "phone", Questions(), CancellationToken.None);
            Check(!card.ShowPhoneNotice, "new request clears previous notice");
            var request = service.GetPending(Conv)!;
            service.Submit(Conv, request.RequestId, FreshAnswers(), UserQuestionSource.Phone);
            await wait.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!card.IsVisible && card.ShowPhoneNotice, "notice on visible request only");
        }
        await AnswerOnPhone(); clock.Advance(3000);
        Check(!card.ShowPhoneNotice, "phone notice expires");
        await AnswerOnPhone(); await AnswerOnPhone();
        card.ShowConversation("other");
        Check(!card.ShowPhoneNotice, "no cross-conversation notice");
    }

    private static async Task CardSubmit()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock); var card = new UserQuestionCardViewModel(service, action => action());
        var stateEvents = 0; card.StateChanged += () => stateEvents++;
        card.ShowConversation(Conv); Check(!card.IsVisible, "card hidden with no pending group");
        var waiting = service.AskAsync(Conv, "turn", Questions(), CancellationToken.None);
        Check(card.IsVisible, "published group shows card"); Eq("报表用哪种布局？", card.QuestionText, "first question"); Check(card.IsCurrentSingleSelect && !card.IsCurrentMultiSelect && !card.IsCurrentTextOnly, "single select mode"); Check(card.Options.Count == 2 && card.Options.All(o => !o.IsSelected), "recommended is not preselected"); Check(card.Options[0].IsRecommended, "recommendation visible as a label");
        Check(!card.SubmitCommand.CanExecute(null), "cannot submit before all questions are explicit");
        card.Options[0].IsSelected = true; Check(card.Options[0].IsSelected, "single select records draft");
        Check(card.NextCommand.CanExecute(null), "next enabled"); card.NextCommand.Execute(null);
        Check(card.IsCurrentMultiSelect, "second question is multi select"); card.Options[0].IsSelected = true; card.Options[1].IsSelected = true; card.CustomText = " Markdown ";
        Check(card.Options[0].IsSelected && card.Options[1].IsSelected, "multi select allows multiple and custom");
        card.PreviousCommand.Execute(null); Check(card.Options[0].IsSelected && !card.Options[1].IsSelected, "returning to previous page shows its draft");
        card.NextCommand.Execute(null); Check(card.CustomText == " Markdown ", "custom draft kept while navigating");
        card.NextCommand.Execute(null); Check(card.IsCurrentTextOnly, "third question is free text"); card.SkipModeCommand.Execute(null); Check(card.IsCurrentSkipped && !card.IsCurrentAnswered, "skip mode selected");
        card.NextCommand.Execute(null); Check(card.IsLastQuestion, "last page"); Check(!card.SubmitCommand.CanExecute(null), "last question still undecided");
        card.DelegateModeCommand.Execute(null); Check(card.IsCurrentDelegated, "delegate mode selected"); Check(card.SubmitCommand.CanExecute(null), "all questions explicit so submit enabled");
        card.SubmitCommand.Execute(null); var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Eq("desktop", result.Source, "desktop source"); Eq("cards", string.Join(",", result.Answers[0].SelectedIds), "single selection result");
        Eq("pdf,csv", string.Join(",", result.Answers[1].SelectedIds), "multi selection result"); Eq("PDF,CSV", string.Join(",", result.Answers[1].SelectedLabels), "labels"); Eq("Markdown", result.Answers[1].Custom, "custom trimmed at submit");
        Eq(UserQuestionAnswerStatus.Skipped, result.Answers[2].Status, "skip result"); Eq(UserQuestionAnswerStatus.Delegated, result.Answers[3].Status, "delegate result");
        Check(!card.IsVisible, "accepted submission hides card"); Check(service.GetPending(Conv) is null, "service has no pending group"); Check(stateEvents > 0, "state change notifications reached composer");
    }

    private static async Task CardConversationSwitch()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock); var card = new UserQuestionCardViewModel(service, action => action());
        var wa = service.AskAsync("chat_a", "turn-a", Questions(), CancellationToken.None); var wb = service.AskAsync("chat_b", "turn-b", Questions(), CancellationToken.None);
        card.ShowConversation("chat_b"); Check(card.IsVisible && card.ProgressText.StartsWith("第 1 / 4 题"), "B starts at page one"); card.Options[1].IsSelected = true; var bDraft = card.Options[1].IsSelected; Check(bDraft, "B local choice");
        card.ShowConversation("chat_a"); Check(card.IsVisible && card.ProgressText.StartsWith("第 1 / 4 题"), "A starts at its own page one"); Check(card.Options.All(o => !o.IsSelected), "B choice does not leak into A");
        card.Options[1].IsSelected = true; card.NextCommand.Execute(null); card.Options[0].IsSelected = true;
        card.ShowConversation("chat_b"); Check(card.IsVisible && card.ProgressText.StartsWith("第 1 / 4 题"), "returning to B restores B page"); Check(card.Options[1].IsSelected && !card.Options[0].IsSelected, "returning to B restores B draft");
        card.ShowConversation("chat_a"); Check(card.ProgressText.StartsWith("第 2 / 4 题") && card.IsCurrentMultiSelect, "returning to A restores its page"); Check(card.Options[0].IsSelected, "returning to A restores its draft");
        card.PreviousCommand.Execute(null); Check(card.Options[1].IsSelected, "A page one draft retained");
        service.CancelConversation("chat_a"); Check(!card.IsVisible && service.GetPending("chat_a") is null, "resolved A hides currently visible A");
        card.ShowConversation("chat_b"); Check(card.IsVisible && card.Options[1].IsSelected, "B still active with its draft");
        service.CancelConversation("chat_b"); Check(!card.IsVisible, "B resolution hides card");
        await ThrowsAsync<OperationCanceledException>(() => wa, "A tool canceled"); await ThrowsAsync<OperationCanceledException>(() => wb, "B tool canceled");
    }

    private static async Task CardStaleResolution()
    {
        var clock = new FakeTimeProvider(StartMs); var service = NewService(clock);
        var queued = new List<Action>(); var card = new UserQuestionCardViewModel(service, action => queued.Add(action));
        card.ShowConversation(Conv);
        var oldWait = service.AskAsync(Conv, "old-turn", Questions(), CancellationToken.None); var oldPending = service.GetPending(Conv)!;
        queued.Single()(); queued.Clear(); Check(card.IsVisible, "old group displayed"); card.Options[0].IsSelected = true; card.NextCommand.Execute(null); Check(card.ProgressText.StartsWith("第 2 / 4 题"), "old draft advanced");
        service.CancelConversation(Conv); await ThrowsAsync<OperationCanceledException>(() => oldWait, "old canceled"); Eq(1, queued.Count, "old resolution queued for UI");
        var newWait = service.AskAsync(Conv, "new-turn", [new UserQuestion("q", "Brand new question?", null, [new UserQuestionOption("x", "X")])], CancellationToken.None); var newPending = service.GetPending(Conv)!; Check(newPending.RequestId != oldPending.RequestId, "fresh request id"); Eq(2, queued.Count, "two UI actions queued");
        // Simulate a delayed old resolution arriving after the UI processed the new publish.
        var oldResolutionAction = queued[0]; var newPublishAction = queued[1]; queued.Clear(); newPublishAction(); oldResolutionAction();
        Check(card.IsVisible, "delayed old resolution must not hide the new group"); Eq("Brand new question?", card.QuestionText, "new question shown"); Check(card.ProgressText.StartsWith("第 1 / 1 题"), "new group starts at first page"); Check(card.Options.Count == 1 && card.Options.All(o => !o.IsSelected), "old draft did not leak into new request");
        Check(card.SubmitCommand.CanExecute(null) == false, "new single question not implicitly answered");
        service.CancelConversation(Conv); Check(queued.Count == 1, "new resolution queued"); queued[0](); Check(!card.IsVisible, "new group eventually hides"); await ThrowsAsync<OperationCanceledException>(() => newWait, "new canceled");
    }
}
