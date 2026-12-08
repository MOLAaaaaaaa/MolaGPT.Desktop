using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>Context menus and wheel paging, matching the web editor's slides-editor-interactions.js.</summary>
internal sealed partial class SlidesEditorWindow
{
    private sealed record MenuEntry(string Label, Action Action, bool Enabled = true, bool Danger = false);

    /// <summary>Wheel notches turn one page each; one trackpad gesture turns a single page.</summary>
    private sealed class WheelPaging
    {
        private int _direction;
        private double _distance;
        private bool _turned;
        private ulong _last;

        public int? Turn(PointerWheelEventArgs e)
        {
            if (e.KeyModifiers != KeyModifiers.None || Math.Abs(e.Delta.Y) <= Math.Abs(e.Delta.X)) return null;
            e.Handled = true;
            var direction = e.Delta.Y < 0 ? 1 : -1;
            if (direction != _direction || e.Timestamp - _last > 160)
            {
                _direction = direction;
                _distance = 0;
                _turned = false;
            }
            _last = e.Timestamp;
            var magnitude = Math.Abs(e.Delta.Y);
            if (magnitude >= 1 && Math.Abs(magnitude - Math.Round(magnitude)) < 0.01)
            {
                _turned = true;
                return direction;
            }
            // Precision touchpads report fractions of a notch; 0.48 notch matches the web editor's 48 px.
            _distance += magnitude;
            if (_turned || _distance < 0.48) return null;
            _turned = true;
            return direction;
        }
    }

    private readonly WheelPaging _wheel = new();

    private void AttachMenus()
    {
        _stageHost.PointerWheelChanged += (_, e) =>
        {
            if (!_doc.Loaded || _textEdit != null || e.Source is Visual source && source.FindAncestorOfType<TextBox>(true) != null) return;
            if (_wheel.Turn(e) is { } direction) SelectPage(_index + direction);
        };
        _stageHost.ContextRequested += async (_, e) =>
        {
            e.Handled = true;
            var at = e.TryGetPosition(_paper, out var point) ? point : (Point?)null;
            await Guard(() => OpenCanvasMenuAsync(at));
        };
    }

    private async Task OpenCanvasMenuAsync(Point? at)
    {
        if (!_doc.Loaded) return;
        var canPaste = false;
        if (Editable)
        {
            await CommitTextEditAsync();
            using var data = _copied.Count == 0 && Clipboard is { } clipboard ? await clipboard.TryGetDataAsync() : null;
            canPaste = _copied.Count > 0 || data?.Contains(DataFormat.Bitmap) == true || data?.Contains(DataFormat.File) == true;
            if (_closed) return;
            if (at is { } p)
            {
                var hit = HitTest(p);
                if (hit == null) _selection.Clear();
                else if (!_selection.Contains(LocalSlideDraft.Id(hit))) { _selection.Clear(); _selection.Add(LocalSlideDraft.Id(hit)); }
                SelectionChanged();
            }
        }
        var selected = Editable ? SelectedElements : [];
        var single = selected.Count == 1 ? selected[0] : null;
        var text = single != null && ((string?)single["type"] == "text" || (string?)single["type"] == "shape" && single["text"] is JsonObject);
        MenuEntry[][] groups;
        if (selected.Count > 0)
        {
            var first = new List<MenuEntry>();
            if (text) first.Add(new("编辑文字", () => _ = Guard(() => BeginTextEditAsync(single!))));
            if (!_doc.ConversationDeleted && !string.IsNullOrWhiteSpace(_doc.Conversation))
                first.Add(new("让 MolaGPT 修改", () => _ = Guard(OpenAiDialogAsync)));
            first.Add(new("剪切", () => { CopySelection(); DeleteSelection(); }));
            first.Add(new("复制", CopySelection));
            first.Add(new("粘贴", () => _ = Guard(PasteAsync), canPaste));
            first.Add(new("复制对象", DuplicateSelection));
            groups =
            [
                first.ToArray(),
                [new("置于顶层", () => Arrange("front")), new("置于底层", () => Arrange("back")), new("删除对象", DeleteSelection, Danger: true)],
            ];
        }
        else
        {
            groups =
            [
                Editable
                    ? [new("粘贴", () => _ = Guard(PasteAsync), canPaste), new("插入文本框", () => _ = Guard(() => InsertElementAsync("text"))), new("插入图片", () => _ = Guard(() => PickImageAsync(null)))]
                    : [],
                [
                    new("上一页", () => SelectPage(_index - 1), _index > 0),
                    new("下一页", () => SelectPage(_index + 1), _index < Pages.Count - 1),
                    new("从当前页放映", () => _ = Guard(ShowAsync)),
                ],
            ];
        }
        ShowMenu(_stageHost, groups, at != null);
    }

    private void OpenPageMenu(Control row, string pageId)
    {
        var index = Pages.Select(LocalSlideDraft.Id).ToList().IndexOf(pageId);
        if (index < 0) return;
        SelectPage(index);
        ShowMenu(row,
        [
            Editable
                ? [new("新建页面", () => _ = Guard(() => PageActionAsync("new", pageId))), new("复制页面", () => _ = Guard(() => PageActionAsync("copy", pageId))),
                    new("删除页面", () => _ = Guard(() => PageActionAsync("delete", pageId)), Pages.Count > 1, true)]
                : [],
            [new("从当前页放映", () => _ = Guard(ShowAsync))],
        ], true);
    }

    /// <summary>A menu in the web editor's style, at the pointer or below the anchor.</summary>
    private static Flyout ShowMenu(Control anchor, IEnumerable<MenuEntry[]> groups, bool atPointer)
    {
        var list = new StackPanel { Spacing = 2 };
        var flyout = new Flyout
        {
            Placement = atPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft,
            Content = new Border { Classes = { "se-pop", "menu" }, Child = list },
        };
        flyout.FlyoutPresenterClasses.Add("se-flyout");
        foreach (var group in groups.Where(g => g.Length > 0))
        {
            if (list.Children.Count > 0) list.Children.Add(new Border { Classes = { "se-divider" } });
            foreach (var entry in group)
            {
                var item = new Button { Classes = { "se-menuitem" }, Content = entry.Label, IsEnabled = entry.Enabled };
                if (entry.Danger) item.Classes.Add("danger");
                item.Click += (_, _) => { flyout.Hide(); entry.Action(); };
                list.Children.Add(item);
            }
        }
        flyout.ShowAt(anchor, atPointer);
        return flyout;
    }
}
