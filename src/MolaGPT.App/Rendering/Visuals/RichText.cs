using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MolaGPT.App.Rendering;

/// <summary>
/// The little markup mola-ui 2.0 text allows: **bold**, `code` and $formula$.
/// Not Markdown — there are no blocks here, and labels are too short to need any.
/// </summary>
internal static partial class RichText
{
    [GeneratedRegex(@"(\*\*(?:(?!\*\*)[^\n])+\*\*|`[^`\n]+`|\$[^$\n]+\$)")]
    private static partial Regex Marks();

    /// <summary>Dollar signs also come in pairs in "$3 到 $5": only what looks
    /// like mathematics is typeset.</summary>
    [GeneratedRegex(@"[\\^_=]|^\$[^\s\u4e00-\u9fff]*[A-Za-z][^\s\u4e00-\u9fff]*\$$")]
    private static partial Regex LooksLikeFormula();

    public static void Set(TextBlock target, string? text, object? icon = null)
    {
        var inlines = new InlineCollection();
        if (icon is not null)
        {
            var glyph = new MolaVector { Width = 16, Height = 16, Margin = new Thickness(0, 0, 5, 0) };
            if (glyph.Load(icon))
            {
                glyph.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, target.GetObservable(TextBlock.ForegroundProperty));
                inlines.Add(new InlineUIContainer(glyph) { BaselineAlignment = BaselineAlignment.Center });
            }
        }
        foreach (var part in Marks().Split(text ?? string.Empty))
        {
            if (part.Length == 0) continue;
            if (part.Length > 4 && part.StartsWith("**", StringComparison.Ordinal) && part.EndsWith("**", StringComparison.Ordinal))
            {
                inlines.Add(new Run(part[2..^2]) { FontWeight = FontWeight.SemiBold });
            }
            else if (part.Length > 2 && part[0] == '`' && part[^1] == '`')
            {
                var code = new Run(part[1..^1]);
                code.Bind(TextElement.FontFamilyProperty, target.GetResourceObservable("Font.Mono", v => v as FontFamily ?? FontFamily.Default));
                inlines.Add(code);
            }
            else if (part.Length > 2 && part[0] == '$' && part[^1] == '$' && LooksLikeFormula().IsMatch(part))
            {
                // Computer Modern looks a size smaller than the text around it.
                var formula = new MathView { Latex = part[1..^1], FormulaSize = target.FontSize * 1.1 };
                // MathView draws with the brush it is given rather than an inherited one.
                formula.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, target.GetObservable(TextBlock.ForegroundProperty));
                // The formula's box has spare room below, so centring it would lift it off the line.
                inlines.Add(new InlineUIContainer(formula) { BaselineAlignment = BaselineAlignment.TextBottom });
            }
            else
            {
                inlines.Add(new Run(part));
            }
        }

        target.Inlines = inlines;
    }
}
