using System;
using System.Text;

namespace GameVM.Compiler.Pascal
{
    /// <summary>Normalization shared by every reader of a declared
    /// type's source text (array layout parsing, semantic element-type
    /// classification): they must agree on what the type says, or a
    /// comment could change one reader's answer without the other's.</summary>
    internal static class PascalTypeText
    {
        /// <summary>The type text preserves the source spelling, so it
        /// can carry comments the lexer skipped; readers see only what
        /// the lexer kept, or a comment's brackets and separators would
        /// be mistaken for type syntax. A comment is whitespace to the
        /// lexer, so where it alone separated two word characters
        /// ('packed{}array') a space stands in for it, and a comment
        /// opener inside a quoted literal is literal text, not a
        /// comment.</summary>
        internal static string StripComments(string text)
        {
            var kept = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (TrySkipComment(text, i, out int afterComment))
                {
                    if (NeedsSeparator(kept, text, afterComment))
                        kept.Append(' ');
                    i = afterComment;
                }
                else if (text[i] == '\'')
                {
                    i = CopyLiteral(text, i, kept);
                }
                else
                {
                    kept.Append(text[i]);
                    i++;
                }
            }
            return kept.ToString();
        }

        private static bool TrySkipComment(string text, int start, out int afterComment)
        {
            string? terminator = null;
            if (text[start] == '{')
                terminator = "}";
            else if (text[start] == '(' && start + 1 < text.Length && text[start + 1] == '*')
                terminator = "*)";
            if (terminator == null)
            {
                afterComment = start;
                return false;
            }
            int end = text.IndexOf(terminator, start, StringComparison.Ordinal);
            afterComment = end < 0 ? text.Length : end + terminator.Length;
            return true;
        }

        private static bool NeedsSeparator(StringBuilder kept, string text, int next)
        {
            return kept.Length > 0 && next < text.Length &&
                   IsWordChar(kept[kept.Length - 1]) && IsWordChar(text[next]);
        }

        private static bool IsWordChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }

        /// <summary>Copies a quoted literal verbatim, doubled quote
        /// included, so its braces never open a comment.</summary>
        private static int CopyLiteral(string text, int start, StringBuilder kept)
        {
            int i = start + 1;
            kept.Append(text[start]);
            while (i < text.Length)
            {
                kept.Append(text[i]);
                i++;
                if (text[i - 1] != '\'')
                    continue;
                if (i >= text.Length || text[i] != '\'')
                    break;
                kept.Append(text[i]);
                i++;
            }
            return i;
        }
    }
}
