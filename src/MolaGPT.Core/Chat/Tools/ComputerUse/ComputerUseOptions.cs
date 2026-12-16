using System.Text;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>
/// Per-turn configuration for the managed Cua Driver Computer Use subsystem.
/// Available to tool-capable Work and BYOK models when installed and enabled.
/// </summary>
public sealed record ComputerUseOptions(
    bool Enabled = false,
    string? DriverExecutablePath = null,
    string? IsolatedHomeDirectory = null,
    int MaxImageDimension = ComputerUseOptions.DefaultMaxImageDimension,
    int MaxImageBytes = ComputerUseOptions.DefaultMaxImageBytes,
    int CallTimeoutSeconds = ComputerUseOptions.DefaultCallTimeoutSeconds)
{
    public const string ToolPrefix = "computer_";
    public const string GrantPrefix = "computer:";
    public const string ObservationDirName = ".cua-obs";

    public const int DefaultMaxImageDimension = 1280;
    public const int DefaultMaxImageBytes = 400_000;
    public const int DefaultCallTimeoutSeconds = 45;

    /// <summary>
    /// Exact v1 window-scoped tool allowlist enforced both at the Cua Driver
    /// YAML policy layer (CUA_DRIVER_POLICY_FILE) and in MolaGPT's host guard.
    /// Excludes codemode, run_steps, run_script, get_desktop_state, browser_*,
    /// recording, kill_app, set_config, and clipboard tools.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedDriverTools =
    [
        "list_apps",
        "list_windows",
        "launch_app",
        "get_window_state",
        "verify_state",
        "zoom",
        "click",
        "double_click",
        "right_click",
        "type_text",
        "set_value",
        "press_key",
        "hotkey",
        "scroll",
        "drag",
        "invoke_menu",
        "set_window_frame",
        "bring_to_front",
    ];

    public static readonly IReadOnlySet<string> AllowedDriverToolSet =
        new HashSet<string>(AllowedDriverTools, StringComparer.Ordinal);

    public static string BuildToolName(string driverTool) => ToolPrefix + driverTool;

    public static bool TryStripPrefix(string toolName, out string driverTool)
    {
        if (!string.IsNullOrEmpty(toolName)
            && toolName.StartsWith(ToolPrefix, StringComparison.Ordinal)
            && toolName.Length > ToolPrefix.Length)
        {
            driverTool = toolName[ToolPrefix.Length..];
            return true;
        }
        driverTool = string.Empty;
        return false;
    }

    /// <summary>
    /// Deterministic YAML policy file passed to Cua Driver via
    /// <c>CUA_DRIVER_POLICY_FILE</c>. Trims tools/list and hard-rejects every
    /// non-allowlisted tool inside the driver itself.
    /// </summary>
    public static string BuildYamlPolicy()
    {
        var sb = new StringBuilder();
        sb.AppendLine("allow:");
        sb.AppendLine("  rules:");
        foreach (var tool in AllowedDriverTools)
        {
            sb.Append("    - tool: ").AppendLine(tool);
            sb.AppendLine("      constraints:");
            sb.AppendLine("        screenshot_out_file: { optional: true, allowed: [] }");
            sb.AppendLine("        scope: { optional: true, allowed: [window] }");
            sb.AppendLine("        foreground_fallback: { optional: true, allowed: [false] }");
            if (tool == "launch_app")
            {
                sb.AppendLine("        additional_arguments: { optional: true, items: { max_length: 4096 } }");
                sb.AppendLine("        urls: { optional: true, items: { pattern: '^https?://', max_length: 4096 } }");
            }
        }
        return sb.ToString();
    }

    public static string BuildSessionId(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return "mola-session";
        var sb = new StringBuilder("mola-", Math.Min(48, conversationId.Length + 5));
        foreach (var ch in conversationId.Trim())
        {
            if (sb.Length >= 48) break;
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length > 5 ? sb.ToString() : "mola-session";
    }
}
