using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>Page navigation, speaker notes and slideshow under the page's right edge, as in the web editor.</summary>
internal sealed partial class SlidesEditorWindow
{
    private Panel _pageToolsRow = null!;
    private StackPanel _pageTools = null!;
    private Button _prevPage = null!, _nextPage = null!, _notesButton = null!;
    private readonly TextBlock _pageIndex = new() { Classes = { "se-pageindex" } };
    private readonly TextBox _notesField = new() { Classes = { "se-input" }, AcceptsReturn = true, MinHeight = 96, MaxHeight = 260, PlaceholderText = "添加当前页的演讲者备注" };
    private readonly Border _notesCard = new() { Classes = { "se-pop", "notes" } };
    private Flyout _notesFlyout = null!;

    private Control BuildPageTools()
    {
        _prevPage = PageButton("", "上一页", -1);
        _nextPage = PageButton("", "下一页", 1);
        _notesButton = TextButton("备注", () => { ToggleNotes(); return Task.CompletedTask; });
        var play = new Button
        {
            Classes = { "se-btn", "play" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new Avalonia.Controls.Shapes.Path { Data = Avalonia.Media.Geometry.Parse("M0,0 L6,4 L0,8 Z"), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "放映", VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        play.Click += async (_, _) => await Guard(ShowAsync);
        _pageTools = new StackPanel
        {
            Classes = { "se-pagetools" }, Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { _prevPage, _pageIndex, _nextPage } }, _notesButton, play },
        };
        _pageToolsRow = new Panel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14), Children = { _pageTools } };
        BuildNotes();
        return _pageToolsRow;
    }

    private Button PageButton(string glyph, string tip, int delta)
    {
        var button = new Button { Classes = { "se-pagebtn" }, Content = glyph };
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => SelectPage(_index + delta);
        return button;
    }

    private void BuildNotes()
    {
        var close = new Button { Classes = { "se-icon", "small" }, Content = "" };
        ToolTip.SetTip(close, "关闭备注");
        AutomationProperties.SetName(close, "关闭备注");
        close.Click += (_, _) => CloseNotes();
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(new TextBlock { Text = "演讲者备注", Classes = { "se-noteshead" } });
        Grid.SetColumn(close, 1); head.Children.Add(close);
        _notesCard.Child = new StackPanel { Children = { head, _notesField } };
        // The presenter's transparent padding holds the shadow; the offsets put the card 8 px above the tools, flush right.
        _notesFlyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedRight, Content = _notesCard, HorizontalOffset = 16, VerticalOffset = 8 };
        _notesFlyout.FlyoutPresenterClasses.Add("se-flyout");
        _notesFlyout.Opened += (_, _) => { _notesButton.Classes.Add("open"); _notesField.Focus(); };
        _notesFlyout.Closed += (_, _) => { _notesButton.Classes.Remove("open"); _mergeKey = null; };
        _notesField.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || _building || !Editable) return;
            var value = _notesField.Text ?? "";
            if (value == ((string?)Page["notes"] ?? "")) return;
            Change(() => { if (value.Length > 0) Page["notes"] = value; else Page.Remove("notes"); }, "notes:" + LocalSlideDraft.Id(Page), refresh: false);
        };
        _notesField.LostFocus += (_, _) => _mergeKey = null;
        _notesField.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            CloseNotes();
        };
    }

    private void ToggleNotes()
    {
        if (_notesFlyout.IsOpen) { _notesFlyout.Hide(); return; }
        CommitTextEdit();
        SyncPageTools();
        _notesCard.Width = Math.Min(320, _pageToolsRow.Bounds.Width);
        _notesFlyout.ShowAt(_pageTools);
    }

    private void CloseNotes()
    {
        _notesFlyout.Hide();
        _notesButton.Focus();
    }

    /// <summary>The tools span the page's width, so they end at its right edge.</summary>
    private void FitPageTools()
    {
        var size = _stageHost.Bounds.Size;
        if (size.Width <= 0) return;
        var scale = Math.Max(0.1, Math.Min((size.Width - 64) / _paper.Width, (size.Height - 64) / _paper.Height));
        _pageToolsRow.Width = Math.Max(0, Math.Min(size.Width - 32, Math.Max(224, _paper.Width * scale)));
    }

    private void SyncPageTools()
    {
        var total = _doc.Loaded ? Pages.Count : 0;
        var page = _index < total ? Page : null;
        _pageIndex.Text = page != null ? $"{_index + 1} / {total}" : "";
        _prevPage.IsEnabled = page != null && _index > 0;
        _nextPage.IsEnabled = page != null && _index < total - 1;
        _notesButton.IsVisible = !_doc.Loaded || _doc.CanEdit;
        _notesButton.IsEnabled = Editable;
        if (!Editable) _notesFlyout.Hide();
        var notes = (string?)page?["notes"] ?? "";
        if ((_notesField.Text ?? "") != notes) _notesField.Text = notes;
    }
}
