using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.App;
using MolaGPT.App.Rendering;
using MolaGPT.App.Views;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.ViewModels;

// Real composer and theme, but no desktop lifetime, account, model calls or user database.
AppBuilder.Configure<App>().UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var service = new UserQuestionService(() => new(290, UserQuestionTimeoutPolicy.Delegated));
var chat = new ChatViewModel(new ProviderRegistry())
{
    ConversationId = "layout-test",
    ActiveModel = new("test", "Test", SupportsToolCalling: true)
};
var vm = new ComposerViewModel(chat, null, null, null, null, userQuestions: service, uiDispatch: action => Dispatcher.UIThread.Post(action));
var view = new ComposerView { DataContext = vm, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom };
var window = new Window { Width = 960, Height = 829, Content = view, RequestedThemeVariant = ThemeVariant.Light };
window.Show();
void Layout()
{
    Dispatcher.UIThread.RunJobs();
    window.UpdateLayout();
}
void Check(bool valid, string description)
{
    if (!valid) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
void Snapshot(string name, Control? target = null)
{
    if (args.Length != 1) return;
    target ??= view;
    using var image = new RenderTargetBitmap(PixelSize.FromSize(target.Bounds.Size, 1));
    image.Render(target);
    image.Save(Path.Combine(args[0], name + ".png"), PngBitmapEncoderOptions.Default);
}
T Part<T>(string name) where T : Control => view.FindControl<T>(name) ?? throw new Exception(name);
var hint = Part<TextBlock>("PART_Hint");
var approval = Part<Button>("PART_ApprovalMode");
var stop = Part<Button>("PART_Stop");
var card = view.GetVisualDescendants().OfType<UserQuestionCard>().Single();
Layout();
Check(hint.Text == "Enter 发送 · Shift+Enter 换行" && !card.IsVisible, "normal hint without question");
vm.IsSending = true;
var pending = service.AskAsync("layout-test", "turn",
[
    new("certs", "你要管理哪些类型的证书？可多选。", "证书类型",
    [
        new("ssl", "SSL/TLS 证书", "网站、域名、网关等使用的 HTTPS 证书"),
        new("internal", "企业内部数字证书", "内部 CA、员工或设备身份、双向认证等"),
        new("person", "人员证书", "职业资格、培训结业、获奖证书等"),
        new("business", "企业资质与证照", "营业执照、行业许可、体系认证等")
    ], MultiSelect: true),
    new("owner", "谁负责管理？", "负责人", [new("a", "管理员", Recommended: true), new("b", "其他人员")]),
    new("note", "补充要求？", null, []),
    new("long", new string('长', 160), new string('题', 70),
        [new("last", new string('字', 120), new string('文', 200), true)])
], CancellationToken.None);
Layout();
void CheckFooter()
{
    Check(approval.IsEffectivelyVisible && stop.IsEffectivelyVisible && hint.IsEffectivelyVisible, "approval + hint + stop");
    Check(hint.Text == "请先完成上方问答" && !view.GetVisualDescendants().OfType<TextBlock>()
        .Any(t => t.IsEffectivelyVisible && t.Text?.Contains("Enter") == true), "no shortcut behind waiting hint");
    var left = approval.TranslatePoint(new Point(approval.Bounds.Width, 0), view)!.Value.X;
    var right = stop.TranslatePoint(default, view)!.Value.X;
    var x = hint.TranslatePoint(default, view)!.Value.X;
    Check(left <= x && x + hint.Bounds.Width <= right, "hint stays between approval and stop");
}
CheckFooter();
var choices = card.GetVisualDescendants().OfType<CheckBox>().ToList();
Check(choices.Count == 4 && choices.All(c => c.Bounds.Width > 850 && c.IsChecked == false), "whole row checkboxes");
Snapshot("questions-wide");
void Click(Control control, double horizontalFraction)
{
    var point = control.TranslatePoint(new Point(control.Bounds.Width * horizontalFraction, control.Bounds.Height / 2), window)!.Value;
    window.MouseMove(point);
    window.MouseDown(point, Avalonia.Input.MouseButton.Left);
    window.MouseUp(point, Avalonia.Input.MouseButton.Left);
    Layout();
}
Click(choices[0], 0.9);
Click(choices[2], 0.75);
window.MouseMove(new Point(0, 0));
Layout();
Check(vm.UserQuestions.Options.Count(o => o.IsSelected) == 2, "two independent checkbox selections");
Snapshot("questions-selected");
Click(card.FindControl<Button>("PART_Other")!, 0.5);
var custom = card.FindControl<TextBox>("PART_Custom")!;
Check(custom.IsEffectivelyVisible && custom.IsFocused, "other expands and takes focus");
custom.Text = "其他证书";
Layout();
Check(vm.UserQuestions.Options.Count(o => o.IsSelected) == 2 && vm.UserQuestions.CustomText == custom.Text,
    "custom answer can accompany multi-select");
Snapshot("questions-other");
window.Width = 380;
window.Height = 560;
window.RequestedThemeVariant = ThemeVariant.Dark;
Layout();
CheckFooter();
vm.UserQuestions.NextCommand.Execute(null);
Layout();
Check(card.GetVisualDescendants().OfType<RadioButton>().Count(c => c.IsChecked == false) == 2, "recommendation does not preselect");
Snapshot("questions-narrow");
vm.UserQuestions.NextCommand.Execute(null);
Layout();
Check(card.FindControl<TextBox>("PART_Custom")!.IsEffectivelyVisible, "pure text answer immediately visible");
vm.UserQuestions.NextCommand.Execute(null);
Layout();
var body = card.FindControl<ScrollViewer>("PART_Body")!;
var footer = card.FindControl<Grid>("PART_Footer")!;
Check(card.FindControl<TextBlock>("PART_Header")!.Bounds.Height < 24, "long header stays on one line");
Check(body.Extent.Height > body.Viewport.Height && body.Extent.Width <= body.Viewport.Width + 1, "long body scrolls only vertically");
Check(footer.TranslatePoint(new Point(0, footer.Bounds.Height), view)!.Value.Y <= view.Bounds.Height
    && view.Bounds.Height <= window.Bounds.Height, "footer remains accessible in compact layout");
Snapshot("questions-long");
body.ScrollToEnd();
Layout();
Check(body.Offset.Y > 0, "long question scrolls");
vm.UserQuestions.PreviousCommand.Execute(null);
Layout();
Check(body.Offset.Y == 0, "page changes reset scroll offset");
service.CancelConversation("layout-test");
Layout();
Check(!card.IsVisible && hint.Text == "Enter 发送 · Shift+Enter 换行" && pending.IsCanceled, "restore footer on cancellation");
var race = service.AskAsync("layout-test", "race", [new("q", "如何处理？", null, [])], CancellationToken.None);
Layout();
vm.UserQuestions.CustomText = "desktop";
var request = service.GetPending("layout-test")!;
service.Submit(request.ConversationId, request.RequestId,
    [new("q", UserQuestionAnswerStatus.Answered, [], "phone")], UserQuestionSource.Phone);
// The resolution notification is still queued when the desktop submits.
vm.UserQuestions.SubmitCommand.Execute(null);
Layout();
Check(race.IsCompletedSuccessfully && race.Result.Source == "phone" && !card.IsVisible
    && hint.Text == "已在手机端回答", "phone notice survives simultaneous desktop submit");
Snapshot("questions-phone");

// Attach the real transcript and feed the same deltas used by live and restored messages.
const string historyArgs = """
    {"questions":[
      {"id":"certs","question":"要管理哪些类型的证书？","multiSelect":true,"options":[{"id":"tls","label":"SSL/TLS 证书"},{"id":"staff","label":"人员证书"}]},
      {"id":"notice","question":"到期前多久提醒，由谁接收提醒？"},
      {"id":"ca","question":"是否需要在系统内签发证书？"},
      {"id":"deploy","question":"证书的部署方式如何选择？"}]}
    """;
var historyResult = UserQuestionTool.SerializeSuccess(new("desktop",
[
    new("certs", UserQuestionAnswerStatus.Answered, ["tls", "staff"], ["SSL/TLS 证书", "人员证书"], "企业资质证照"),
    new("notice", UserQuestionAnswerStatus.Answered, [], [], "到期前 30 天、7 天提醒。\n通知证书负责人，并抄送运维组。"),
    new("ca", UserQuestionAnswerStatus.Skipped, [], [], null),
    new("deploy", UserQuestionAnswerStatus.Delegated, [], [], null)
]));
ToolCallDelta AskDelta(string status, string? result = null) =>
    ToolDeltaBuilder.BuildToolDelta("ask", UserQuestionDefaults.ToolName, historyArgs, null, status, result);
using var message = new MessageViewModel("assistant", "先确认几个证书管理需求。", DateTimeOffset.Now);
chat.Messages.Add(message);
message.ApplyToolDelta(AskDelta("running"));
using (var rows = new TranscriptSource(chat))
{
    var live = rows.OfType<ToolRunRow>().Single().Entries.Single();
    Check(!live.IsExpanded && !live.Tool.HasQuestionReview, "pending question is not repeated in history");
    message.ApplyToolDelta(AskDelta("completed", historyResult));
    Layout();
    Check(live.IsExpanded && !live.ShowStandardBody && live.Tool.QuestionReview?.Items.Count == 4,
        "completion opens four answers instead of raw tool output");
    live.IsExpanded = false;
    message.ApplyToolDelta(AskDelta("completed", historyResult));
    message.ApplyToolDelta(new("nearby", "read_file", "completed"));
    Layout();
    Check(!live.IsExpanded && rows.OfType<ToolRunRow>().Count() == 2 && !live.IsArchived,
        "manual collapse survives later deltas, questions stay separate from other tools");
}
chat.Messages.Clear();
using var restored = new MessageViewModel("assistant", "先确认几个证书管理需求。", DateTimeOffset.Now);
restored.ApplyToolDelta(AskDelta("completed", historyResult));
chat.Messages.Add(restored);
var transcript = new TranscriptView { DataContext = chat };
transcript.SetBottomReserve(0); // The test host has no floating composer.
transcript.Bind(TranscriptView.BackgroundProperty, transcript.GetResourceObservable("Brush.Bg.Primary"));
window.Content = transcript;
window.RequestedThemeVariant = ThemeVariant.Light;
window.Width = 640;
window.Height = 580;
Layout();
void CheckReviewLayout(string screenshot)
{
    var text = transcript.GetVisualDescendants().OfType<SelectableTextBlock>()
        .Where(t => t.IsEffectivelyVisible && t.DataContext is UserQuestionReviewItem).ToList();
    Check(text.Count == 8 && text.Select(t => t.DataContext).Distinct().Count() == 4,
        "restored transcript has four visible question/answer pairs");
    double bottom = 0;
    foreach (var t in text)
    {
        var point = t.TranslatePoint(default, transcript)!.Value;
        if (point.Y + 0.5 < bottom || point.X < 0 || point.X + t.Bounds.Width > transcript.Bounds.Width + 1
            || t.Bounds.Height <= 0)
            throw new InvalidOperationException($"{t.Text} bounds: {point} {t.Bounds}, previous bottom: {bottom}");
        bottom = point.Y + t.Bounds.Height;
    }
    Check(bottom <= transcript.Bounds.Height && !transcript.GetVisualDescendants().OfType<RawPayloadView>()
        .Any(c => c.IsEffectivelyVisible), "history fits without overlapping rows or raw JSON");
    Snapshot(screenshot, transcript);
}
CheckReviewLayout("questions-history");
window.Width = 390;
window.Height = 620;
window.RequestedThemeVariant = ThemeVariant.Dark;
Layout();
CheckReviewLayout("questions-history-narrow");
transcript.DataContext = null;
window.Close();
