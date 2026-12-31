using System.Collections.Generic;

namespace FeatureLoom.Serialization;

/// <summary>
/// Checks strictly if a text is exactly one JSON value. Nesting is tracked without recursion, so deep nesting can't overflow the stack.
/// </summary>
internal struct JsonSyntaxChecker
{
    readonly string text;
    int pos;

    public JsonSyntaxChecker(string text)
    {
        this.text = text;
        pos = 0;
    }

    public bool IsValid()
    {
        // The open objects (true) and arrays (false)
        Stack<bool> open = null;

        while (true)
        {
            // A value is expected
            SkipWhiteSpace();
            if (pos >= text.Length) return false;
            char c = text[pos];
            bool valueCompleted = true;
            if (c == '{' || c == '[')
            {
                pos++;
                bool isObject = c == '{';
                SkipWhiteSpace();
                if (!TryConsume(isObject ? '}' : ']'))
                {
                    if (isObject && !TryConsumeFieldName()) return false;
                    open = open ?? new Stack<bool>();
                    open.Push(isObject);
                    valueCompleted = false;
                }
            }
            else if (c == '"')
            {
                if (!TryConsumeString()) return false;
            }
            else if (c == '-' || IsDigit(c))
            {
                if (!TryConsumeNumber()) return false;
            }
            else if (!TryConsume("true") && !TryConsume("false") && !TryConsume("null")) return false;

            // After a value, objects and arrays end or continue with the next value
            while (valueCompleted)
            {
                SkipWhiteSpace();
                if (open == null || open.Count == 0) return pos == text.Length;

                bool isObject = open.Peek();
                if (TryConsume(','))
                {
                    if (isObject)
                    {
                        SkipWhiteSpace();
                        if (!TryConsumeFieldName()) return false;
                    }
                    break;
                }
                if (!TryConsume(isObject ? '}' : ']')) return false;
                open.Pop();
            }
        }
    }

    private void SkipWhiteSpace()
    {
        while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t' || text[pos] == '\n' || text[pos] == '\r')) pos++;
    }

    private bool TryConsume(char c)
    {
        if (pos >= text.Length || text[pos] != c) return false;
        pos++;
        return true;
    }

    private bool TryConsume(string word)
    {
        if (string.CompareOrdinal(text, pos, word, 0, word.Length) != 0) return false;
        pos += word.Length;
        return true;
    }

    /// <summary>Consumes the name and the colon.</summary>
    private bool TryConsumeFieldName()
    {
        if (!TryConsumeString()) return false;
        SkipWhiteSpace();
        return TryConsume(':');
    }

    private bool TryConsumeString()
    {
        if (!TryConsume('"')) return false;
        while (pos < text.Length)
        {
            char c = text[pos++];
            if (c == '"') return true;
            if (c < ' ') return false;
            if (c != '\\') continue;

            if (pos >= text.Length) return false;
            char escaped = text[pos++];
            if (escaped == 'u')
            {
                for (int i = 0; i < 4; i++)
                {
                    if (pos >= text.Length || !IsHexDigit(text[pos++])) return false;
                }
            }
            else if ("\"\\/bfnrt".IndexOf(escaped) < 0) return false;
        }
        return false;
    }

    private bool TryConsumeNumber()
    {
        TryConsume('-');
        // No further digit may follow a leading zero
        if (!TryConsume('0') && !TryConsumeDigits()) return false;
        if (TryConsume('.') && !TryConsumeDigits()) return false;
        if (TryConsume('e') || TryConsume('E'))
        {
            if (!TryConsume('+')) TryConsume('-');
            if (!TryConsumeDigits()) return false;
        }
        return true;
    }

    private bool TryConsumeDigits()
    {
        int start = pos;
        while (pos < text.Length && IsDigit(text[pos])) pos++;
        return pos > start;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private static bool IsHexDigit(char c) => IsDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
