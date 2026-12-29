using System.Text.Unicode;

namespace MemoryPack.Internal;

internal static class Utf16Text
{
    /// <summary>
    /// Puts U+FFFD in place of every surrogate without its other half, which no reader accepts. The length stays the same.
    /// </summary>
    internal static void ReplaceUnpaired(Span<char> text)
    {
        for (var index = Utf16.IndexOfInvalidSubsequence(text); index >= 0; index = Utf16.IndexOfInvalidSubsequence(text))
        {
            text[index] = '\uFFFD';
            text = text.Slice(index + 1);
        }
    }
}
