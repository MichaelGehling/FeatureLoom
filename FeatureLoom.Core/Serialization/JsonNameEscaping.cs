using System.Text;

namespace FeatureLoom.Serialization;

/// <summary>
/// Escapes names for JSON the same way the serializer escapes string values (minimal escaping:
/// quote, backslash and control characters; all other characters stay unescaped UTF-8).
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
        foreach (char c in name)
        {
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
        foreach (char c in name)
        {
            if (c < 0x20 || c == '"' || c == '\\') return true;
        }
        return false;
    }
}
