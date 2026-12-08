using System.Text;

namespace Minghuo.Desktop.Core;

internal static class ReadingFeatures
{
    public static HashSet<string> Extract(string text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        var word = new StringBuilder();
        string? previousWord = null;
        Rune? previousHan = null;

        foreach (var value in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            var number = value.Value;
            if (number is >= 'A' and <= 'Z')
                number += 'a' - 'A';
            if (number is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                word.Append((char)number);
                previousHan = null;
                continue;
            }

            FlushWord();
            if (number is (>= 0x3400 and <= 0x4dbf) or (>= 0x4e00 and <= 0x9fff)
                or (>= 0x20000 and <= 0x323af))
            {
                if (previousHan is Rune previous)
                    terms.Add(previous.ToString() + value.ToString());
                previousHan = value;
                previousWord = null;
            }
            else
            {
                previousHan = null;
            }
        }
        FlushWord();
        return terms;

        void FlushWord()
        {
            if (word.Length == 0)
                return;
            var current = word.ToString();
            terms.Add(current);
            if (previousWord is not null)
                terms.Add(previousWord + " " + current);
            previousWord = current;
            word.Clear();
        }
    }
}
