using System.Text.RegularExpressions;

namespace MolaGPT.Core.Chat.LocalTools;

/// <summary>
/// Recognises image models by id. Case and separators are unified first and the whole id is
/// searched, so channel prefixes, path-style ids (fal-ai/nano-banana/edit) and version
/// suffixes all match. Same rules as the mobile client's ImageModelNames.kt; change both together.
/// </summary>
public static class ImageModelNames
{
    private static readonly Regex Separators = Rule(@"[\s_·]+");
    private static readonly Regex GptImage = Rule("gpt-?image");
    private static readonly Regex GptImage1 = Rule(@"gpt-?image-?1(?!\d)");
    // GPT chat models that draw: gpt-5-image, gpt-5.4-image-2, gpt-4o-image, sora_image.
    private static readonly Regex GptChatImage = Rule(@"gpt-?\d+(?:[.-]\d+)?o?(?:-mini|-pro)?-image|(?<![a-z0-9])4o-image|sora-?image");
    private static readonly Regex NanoBanana = Rule("nano-?banana|gemini-.*image");
    private static readonly Regex Seedream3 = Rule("seedream-?v?3");
    private static readonly Regex Seedream5Capped = Rule("seedream-?v?5(?:[.-]0)?-(?:pro|flash)");
    private static readonly Regex GrokImage = Rule("grok-(?:.+-)?imag(?:e|ine)");
    private static readonly Regex OtherImage = Rule(
        "image(?:s|n|gen)?(?![a-z])|dall-?e|flux|midjourney|sdxl|stable-diffusion|recraft|riverflow|"
        + @"seededit|cogview|kolors|ideogram|jimeng|hidream|(?<![a-z])wan(?:x|-?\d.*t2i)");
    private static readonly Regex NotImageOutput = Rule("video|[a-z]2v(?![a-z])|embed|understanding|vision|caption|ocr|to-text|moderation");
    private static readonly Regex Edit = Rule("edit|inpaint|outpaint|kontext|i2i|image-to-image|qwen-image-[23]|recraft-?v[3-9]");

    public static bool IsGptImage(string? id) => GptImage.IsMatch(Normalize(id));

    /// <summary>gpt-image-1.x, which only takes fixed sizes.</summary>
    public static bool IsGptImage1(string? id) => GptImage1.IsMatch(Normalize(id));

    public static bool IsDallE3(string? id) => Normalize(id).Contains("dall-e-3");

    public static bool IsSeedream(string? id) => Normalize(id).Contains("seedream");

    /// <summary>Seedream 5.0 Pro and Flash stop at about 2048x2048 pixels; the others reach 4K.</summary>
    public static bool IsSeedreamCapped(string? id) => Seedream5Capped.IsMatch(Normalize(id));

    public static bool IsImageModel(string? id)
    {
        var name = Normalize(id);
        if (NotImageOutput.IsMatch(name)) return false;
        return NanoBanana.IsMatch(name) || name.Contains("seedream") || GrokImage.IsMatch(name) || OtherImage.IsMatch(name);
    }

    /// <summary>Models that draw through the chat API. Relays that map Gemini onto
    /// /images/generations accept only Imagen there.</summary>
    public static bool UsesChatApi(string? id)
    {
        var name = Normalize(id);
        return NanoBanana.IsMatch(name) || GptChatImage.IsMatch(name);
    }

    public static bool SupportsEdit(string? id)
    {
        var name = Normalize(id);
        if (name.Contains("t2i") || Seedream3.IsMatch(name) || name.Contains("grok-2-image")) return false;
        return GptImage.IsMatch(name) || GptChatImage.IsMatch(name) || NanoBanana.IsMatch(name) || name.Contains("seedream")
            || GrokImage.IsMatch(name) || Edit.IsMatch(name);
    }

    private static string Normalize(string? id) => Separators.Replace((id ?? string.Empty).ToLowerInvariant(), "-");

    private static Regex Rule(string pattern) => new(pattern, RegexOptions.CultureInvariant);
}
