using System.Globalization;
using System.IO;
using System.Text;

namespace Minghuo.App;

internal static class WindowDocumentIdentity
{
    public static bool Matches(string documentName, string format, string processName, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            return false;
        var title = Normalize(windowTitle);
        var name = Normalize(documentName);
        if (name.Length == 0)
            return false;

        if (format == "pdf" && processName.Equals("msedge", StringComparison.OrdinalIgnoreCase))
            return EqualsName(title, name) || title.StartsWith(name + " - ", StringComparison.OrdinalIgnoreCase)
                && title.EndsWith("Microsoft Edge", StringComparison.OrdinalIgnoreCase);
        if (format == "pdf" && (processName.Equals("Acrobat", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("AcroRd32", StringComparison.OrdinalIgnoreCase)))
            return EqualsName(title, name) || title.StartsWith(name + " - Adobe Acrobat", StringComparison.OrdinalIgnoreCase);
        if (format == "docx" && processName.Equals("WINWORD", StringComparison.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            return title.EndsWith(" - Word", StringComparison.OrdinalIgnoreCase) &&
                (EqualsName(title[..^7], name) || (stem.Length > 0 && EqualsName(title[..^7], stem)));
        }
        return false;
    }

    public static bool SameName(string left, string right) => EqualsName(Normalize(left), Normalize(right));

    private static bool EqualsName(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string value)
    {
        var normalized = new StringBuilder();
        foreach (var part in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(part) != UnicodeCategory.Format)
                normalized.Append(part.ToString());
        return normalized.ToString().Normalize(NormalizationForm.FormKC).Trim();
    }
}
