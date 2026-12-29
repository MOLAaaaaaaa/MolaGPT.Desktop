using Avalonia.Input;
using Avalonia.Interactivity;
using MolaGPT.App.Rendering;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class AgentAccessWindow : MolaContentWindow
{
    private const string Terms = "https://chatgpt.wljay.cn/v2/terms/";
    internal const string Disclosure = Terms + "#remote-agents";

    public AgentAccessWindow()
    {
        InitializeComponent();
        Title = "新功能";
        Cancel.Click += (_, _) => Close(false);
        Confirm.Click += (_, _) => Close(!Consent.IsVisible || Agree.IsChecked == true);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
    }

    public AgentAccessWindow(ExternalAgentItemViewModel item) : this()
    {
        Title = "远程控制授权";
        Intro.IsVisible = false;
        Consent.IsVisible = true;
        Heading.Text = $"允许远程控制 {item.Name}？";
        AgentLogo.Source = WorkEnginePicker.Icon(item.Agent.Id);
        Cancel.Content = "取消";
        Confirm.Content = "同意并开启";
        Confirm.IsEnabled = false;
        Agree.IsCheckedChanged += (_, _) => Confirm.IsEnabled = Agree.IsChecked == true;
    }

    private void OpenTerms(object? sender, RoutedEventArgs e) => LinkLauncher.Open(Terms);
    private void OpenDisclosure(object? sender, RoutedEventArgs e) => LinkLauncher.Open(Disclosure);
    private void OpenPrivacy(object? sender, RoutedEventArgs e) => LinkLauncher.Open("https://blog.wljay.cn/%E9%9A%90%E7%A7%81%E6%94%BF%E7%AD%96");
}
