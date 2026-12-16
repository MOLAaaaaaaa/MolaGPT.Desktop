using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Parsers.Inlines;
using Markdig.Syntax.Inlines;

namespace MolaGPT.App.Rendering;

internal sealed class CjkEmphasisParser : EmphasisInlineParser
{
    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        var before = slice.PeekCharExtra(-1);
        if (!base.Match(processor, ref slice)) return false;

        // Allow both roles at a CJK/punctuation boundary, e.g. 这是**“重点”**内容.
        if (processor.Inline is EmphasisDelimiterInline { DelimiterChar: '*', DelimiterCount: 2 } delimiter)
        {
            var after = slice.CurrentChar;
            if (IsCjk(before) && (char.IsPunctuation(after) || char.IsSymbol(after)))
                delimiter.Type |= DelimiterType.Open;
            if (IsCjk(after) && (char.IsPunctuation(before) || char.IsSymbol(before)))
                delimiter.Type |= DelimiterType.Close;
        }
        return true;
    }

    private static bool IsCjk(char c) => c is >= '㐀' and <= '鿿' or >= '豈' and <= '﫿'
        or >= 'ぁ' and <= 'ヿ' or >= '가' and <= '힣';
}
