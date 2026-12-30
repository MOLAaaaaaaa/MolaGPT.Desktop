using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

/// <summary>Only drafts offer engine selection. Saved conversations show the engine as a label.</summary>
public sealed class WorkEnginePicker : WrapPanel
{
    private static Bitmap Load(string path)
    {
        using var stream = AssetLoader.Open(new Uri("avares://MolaGPT.Desktop/Assets/" + path));
        return Bitmap.DecodeToWidth(stream, 48);
    }

    private static readonly Bitmap Mola = Load("app-logo.png");
    private static readonly Bitmap Codex = Load("Agents/codex.png");
    private static readonly Bitmap Claude = Load("Agents/claude.png");

    private static readonly Bitmap DeepSeek = Load("Agents/deepseek.png");
    private static readonly Bitmap Antigravity = Load("Agents/antigravity.png");

    internal static Bitmap Icon(string? id) => id switch
    {
        ExternalAgents.CodexProviderId => Codex,
        ExternalAgents.ClaudeCodeProviderId => Claude,
        ExternalAgents.DeepSeekProviderId => DeepSeek,
        ExternalAgents.AntigravityProviderId => Antigravity,
        _ => Mola
    };

    public static readonly FuncValueConverter<string?, Bitmap> IconConverter = new(Icon);

    private static Image Logo(string? id) => new()
    {
        Width = 15, Height = 15, Source = Icon(id), VerticalAlignment = VerticalAlignment.Center
    };

    private static readonly string?[] Engines = [null, .. ExternalAgents.All.Select(a => a.Id)];

    public event Action<string?>? EngineRequested;

    public void Refresh(ChatViewModel chat, ProviderRegistry providers)
    {
        Children.Clear();
        if (!chat.IsWork) return;
        var current = chat.IsExternalAgent ? chat.ActiveProvider?.Id : null;
        if (chat.ConversationId is not null)
        {
            Children.Add(new StackPanel
            {
                Classes = { "inlinerow" }, Spacing = 6, Margin = new Avalonia.Thickness(6, 0),
                Children = { Logo(current), new TextBlock { Text = ExternalAgents.NameOfProvider(current) ?? "MolaGPT", FontSize = 12 } }
            });
            return;
        }

        foreach (var id in Engines)
        {
            var agent = id is null ? null : providers.GetById(id) as ExternalAgentProvider;
            if (id != null && (agent is null || agent.Status.Availability == ExternalAgentAvailability.NotInstalled
                || agent.Status.Availability == ExternalAgentAvailability.Unknown
                    && agent.Models.All(m => m.Id == ExternalAgents.DefaultModelId))) continue;
            var name = ExternalAgents.NameOfProvider(id) ?? "MolaGPT";
            var selected = id == current;
            var status = agent is not null && agent.Status.Availability != ExternalAgentAvailability.Ready
                ? ExternalAgentItemViewModel.Describe(agent.Status) : null;

            var content = new StackPanel
            {
                Classes = { "inlinerow" }, Spacing = 6,
                Children = { Logo(id), new TextBlock { Text = name } }
            };
            var button = new Button
            {
                Classes = { "toolchip", "engine" }, Content = content,
                Opacity = status is null ? 1 : 0.58
            };
            if (selected) button.Classes.Add(agent == null ? "mola" : ExternalAgents.Info(agent.Agent).Key);
            AutomationProperties.SetName(button, selected ? name + "，已选择" : name);
            ToolTip.SetTip(button, status is null ? name : $"{name} · {status}");
            button.Click += (_, _) => EngineRequested?.Invoke(id);
            Children.Add(button);
        }
    }
}
