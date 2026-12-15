using System.Globalization;
using System.Text;

namespace ClipTyper;

static class TextUtil
{
    /// Bytter usynlige/typografiske varianter (hardt mellomrom, null-bredde-tegn,
    /// linjeskilletegn) med vanlige tegn, så de kan skrives med skannekoder.
    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            switch ((int)c)
            {
                case 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF or 0x00AD:
                    break;                                   // null-bredde / myk bindestrek
                case 0x00A0 or (>= 0x2000 and <= 0x200A) or 0x202F or 0x205F or 0x3000:
                    sb.Append(' ');                          // ulike mellomrom
                    break;
                case 0x2028 or 0x2029 or 0x0085 or 0x000B or 0x000C:
                    sb.Append('\n');                        // linje-/avsnittsskille
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// Viser usynlige tegn som U+XXXX i feilmeldinger
    public static string Describe(IEnumerable<char> chars) =>
        string.Join(" ", chars.Distinct().Select(c =>
        {
            var cat = char.GetUnicodeCategory(c);
            bool invisible = char.IsWhiteSpace(c) || cat is UnicodeCategory.Control or UnicodeCategory.Format
                             or UnicodeCategory.Surrogate;
            return invisible ? $"U+{(int)c:X4}" : c.ToString();
        }).Order());
}
