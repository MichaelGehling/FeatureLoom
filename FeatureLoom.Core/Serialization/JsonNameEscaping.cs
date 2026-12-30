using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>
/// Escapes names for JSON the same way the serializer escapes string values (minimal escaping:
/// quote, backslash, control characters and lone surrogates; all other characters stay unescaped UTF-8).
/// The deserializer compares field names by their raw, still escaped bytes, so writer and reader
/// must prepare member names with this same escaping to match each other.
/// Only used when type handlers are created, not on the read/write path.
/// </summary>
internal static class JsonNameEscaping
{
    /// <summary>
    /// Returns the escaped form of the name without surrounding quotes, or the name itself if nothing needs escaping.
    /// </summary>
    public static string Escape(string name)
    {
        if (!NeedsEscaping(name)) return name;

        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
                {
                    sb.Append(c).Append(name[++i]);
                }
                else
                {
                    // A lone surrogate cannot be encoded as UTF-8 (it would become U+FFFD), so it is escaped like the writer does.
                    sb.Append("\\u").Append(((int)c).ToString("X4"));
                }
                continue;
            }
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Returns the UTF-8 bytes of the escaped name without surrounding quotes.
    /// </summary>
    public static byte[] EscapedUtf8(string name) => Encoding.UTF8.GetBytes(Escape(name));

    private static bool NeedsEscaping(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c < 0x20 || c == '"' || c == '\\') return true;
            if (char.IsSurrogate(c))
            {
                if (!char.IsHighSurrogate(c) || i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1])) return true;
                i++;
            }
        }
        return false;
    }
}
