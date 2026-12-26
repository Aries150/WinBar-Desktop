using System;
using System.Text;

namespace WinBar
{
    /// <summary>
    /// Pinyin initials for search: "微信" → "wx", "网易有道翻译" → "wyydfy". Uses the GB2312 code order,
    /// which sorts the 3755 common (level-1) characters by pinyin; rarer characters are left out.
    /// </summary>
    internal static class Pinyin
    {
        private static readonly Encoding? Gb2312;

        // First GB2312 code of each initial; the letters with no hanzi (i, u, v) are skipped.
        private static readonly int[] Starts =
        {
            0xB0A1, 0xB0C5, 0xB2C1, 0xB4EE, 0xB6EA, 0xB7A2, 0xB8C1, 0xB9FE, 0xBBF7, 0xBFA6, 0xC0AC, 0xC2E8,
            0xC4C3, 0xC5B6, 0xC5BE, 0xC6DA, 0xC8BB, 0xC8F6, 0xCBFA, 0xCDDA, 0xCEF4, 0xD1B9, 0xD4D1, 0xD7FA,
        };
        private const string Letters = "abcdefghjklmnopqrstwxyz";

        static Pinyin()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Gb2312 = Encoding.GetEncoding("GB2312");
            }
            catch (Exception ex) { Config.Log("Pinyin: " + ex.Message); }
        }

        /// <summary>Initial of every hanzi plus every letter and digit, lower case: "QQ音乐" → "qqyy".</summary>
        public static string Initials(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c < 0x80) { if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c)); }
                else if (Initial(c) is char i) sb.Append(i);
            }
            return sb.ToString();
        }

        private static char? Initial(char c)
        {
            if (Gb2312 == null || c < 0x4E00 || c > 0x9FA5) return null;
            byte[] b = Gb2312.GetBytes(c.ToString());
            if (b.Length != 2) return null;
            int code = b[0] << 8 | b[1];
            if (code < Starts[0] || code >= Starts[^1]) return null;
            int k = 0;
            while (code >= Starts[k + 1]) k++;
            return Letters[k];
        }

        /// <summary>True when an ASCII query reads as the pinyin initials of the name, e.g. "wx" for "微信".</summary>
        public static bool Matches(string name, string query, out bool atStart)
        {
            atStart = false;
            if (query.Length == 0 || !IsLetters(query)) return false;
            int at = Initials(name).IndexOf(query.ToLowerInvariant(), StringComparison.Ordinal);
            atStart = at == 0;
            return at >= 0;
        }

        private static bool IsLetters(string s)
        {
            foreach (char c in s) if (c >= 0x80 || !char.IsLetterOrDigit(c)) return false;
            return true;
        }
    }
}
