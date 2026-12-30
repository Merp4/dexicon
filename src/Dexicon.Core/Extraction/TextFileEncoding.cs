using System.Text;

namespace Dexicon.Core.Extraction;

/// <summary>
/// How a file with no document extractor becomes text, for a folder's files and uploads alike: UTF-16 where a byte
/// order mark says so, otherwise UTF-8, otherwise Latin-1.
/// </summary>
internal static class TextFileEncoding
{
    /// <summary>
    /// The encoding a UTF-16 byte order mark at the start names, or null without one. FF FE 00 00 is the UTF-32 mark,
    /// which is not read as UTF-16.
    /// </summary>
    public static Encoding? Utf16Bom(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xFF, 0xFE, 0x00, 0x00, ..] => null,
        [0xFF, 0xFE, ..] => Encoding.Unicode,
        [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode,
        _ => null,
    };

    /// <summary>Never throws on a file with unusual bytes.</summary>
    public static string Decode(byte[] bytes)
    {
        if (Utf16Bom(bytes) is { } utf16) return utf16.GetString(bytes.AsSpan(2));
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(
                bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }
}
