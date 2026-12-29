using MemoryPack.Internal;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace MemoryPack.Formatters;

[Preserve]
public sealed class StringBuilderFormatter : MemoryPackFormatter<StringBuilder>
{
    [Preserve]
    public override void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref StringBuilder? value)
    {
        if (value == null)
        {
            writer.WriteNullCollectionHeader();
            return;
        }

        // Always UTF-16, whatever the options' string encoding.
        var length = value.Length;
        writer.WriteCollectionHeader(length);
        if (length == 0) return;

        // Written whole, as a surrogate pair may lie across two of the builder's chunks.
        var size = checked(length * 2);
        ref var p = ref writer.GetSpanReference(size);
        var dest = MemoryMarshal.CreateSpan(ref Unsafe.As<byte, char>(ref p), length);
        value.CopyTo(0, dest, length);
        Utf16Text.ReplaceUnpaired(dest);

        writer.Advance(size);
    }

    [Preserve]
    public override void Deserialize(ref MemoryPackReader reader, scoped ref StringBuilder? value)
    {
        if (!reader.TryReadCollectionHeader(out var length))
        {
            value = null;
            return;
        }

        // Two bytes a char, checked before the builder is sized by length.
        if ((long)length * 2 > reader.Remaining)
        {
            MemoryPackSerializationException.ThrowInsufficientBufferUnless(length);
        }

        if (value == null)
        {
            value = new StringBuilder(length);
        }
        else
        {
            value.Clear();
            value.EnsureCapacity(length);
        }

        // note: require to check is Utf8
        // note: to improvement append as chunk(per 64K?)
        var size = length * 2;
        ref var p = ref reader.GetSpanReference(size);
        var src = MemoryMarshal.CreateSpan(ref Unsafe.As<byte, char>(ref p), length);
        if (!Utf16.IsValid(src))
        {
            MemoryPackSerializationException.ThrowInvalidUtf16();
        }

        value.Append(src);

        reader.Advance(size);
    }
}
