using System.Globalization;
using System.Text;

namespace Cleaner.Core;

/// <summary>
/// Takes out what nobody can see: zero-width and direction marks, and the "tag" letters that hide whole sentences from a
/// person but not from a model. A file name written with them can also read on screen as another one.
/// </summary>
public static class Unseen
{
    private static bool Hidden(int c) => c is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0000 and <= 0xE0FFF) or 0x115F or 0x1160 or 0x3164 or 0xFFA0
        || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format;

    public static string Remove(string text)
    {
        StringBuilder? clean = null;
        for (var i = 0; i < text.Length;)
        {
            var wide = char.IsSurrogatePair(text, i) ? 2 : 1;
            var c = wide == 2 ? char.ConvertToUtf32(text, i) : text[i];
            if (Hidden(c)) clean ??= new StringBuilder(text, 0, i, text.Length);
            else clean?.Append(text, i, wide);
            i += wide;
        }
        return clean?.ToString() ?? text;
    }
}
