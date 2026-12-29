using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace MemoryPack.Tests;

public class StringTest
{
    [Fact]
    public void Utf16()
    {
        var text = "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほわをん";

        var bin = MemoryPackSerializer.Serialize(text, MemoryPackSerializerOptions.Utf16);
        var newText = MemoryPackSerializer.Deserialize<string>(bin);

        text.Should().Be(newText);
    }

    [Fact]
    public void Utf8()
    {
        var text = "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほわをん";

        var bin = MemoryPackSerializer.Serialize(text, MemoryPackSerializerOptions.Utf8);
        var newText = MemoryPackSerializer.Deserialize<string>(bin);

        text.Should().Be(newText);
    }

    [Fact]
    public void MalformedUtf8()
    {
        var text = "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほわをん";

        var bin = MemoryPackSerializer.Serialize(text, MemoryPackSerializerOptions.Utf8);

        ref var head = ref MemoryMarshal.GetArrayDataReference(bin);

        // (int ~utf8-byte-count, int utf16-length, utf8-bytes)
        // change utf16-length

        Unsafe.WriteUnaligned(ref Unsafe.Add(ref head, 4), 9999);

        Assert.Throws<MemoryPackSerializationException>(() => MemoryPackSerializer.Deserialize<string>(bin));
    }

    [Fact]
    public void UnpairedSurrogatesAreReplacedWhenWritten()
    {
        // Half an emoji at the start, in the middle, at the end, on its own, and beside a whole one.
        Check("\uDE00abc", "\uFFFDabc");
        Check("a\uD83Dé\uDE00b", "a\uFFFDé\uFFFDb");
        Check("abc\uD83D", "abc\uFFFD");
        Check("\uD83D", "\uFFFD");
        Check("\uD83D\uD83D\uDE00\uDE00", "\uFFFD\uD83D\uDE00\uFFFD");
        Check("\uD83D\uDE00", "\uD83D\uDE00");

        static void Check(string text, string expected)
        {
            foreach (var options in new[] { MemoryPackSerializerOptions.Utf8, MemoryPackSerializerOptions.Utf16 })
            {
                var bin = MemoryPackSerializer.Serialize(text, options);
                string.Equals(MemoryPackSerializer.Deserialize<string>(bin), expected, StringComparison.Ordinal).Should().BeTrue();
            }

            var builder = new StringBuilder(1).Append(text);
            var read = MemoryPackSerializer.Deserialize<StringBuilder>(MemoryPackSerializer.Serialize(builder));
            string.Equals(read!.ToString(), expected, StringComparison.Ordinal).Should().BeTrue();
        }
    }

    [Fact]
    public void APairAcrossTwoOfABuildersChunksStaysWhole()
    {
        var builder = new StringBuilder(4).Append("abc\uD83D").Append("\uDE00def");
        var chunks = 0;
        foreach (var _ in builder.GetChunks()) chunks++;
        chunks.Should().Be(2);

        var read = MemoryPackSerializer.Deserialize<StringBuilder>(MemoryPackSerializer.Serialize(builder));
        read!.ToString().Should().Be("abc\uD83D\uDE00def");
    }

    [Fact]
    public void UnpairedSurrogatesAreRefusedWhenRead()
    {
        // (int utf16-length, utf16-units): 'a' and the first half of a pair
        byte[] bin = [2, 0, 0, 0, 0x61, 0, 0x3D, 0xD8];

        Assert.Throws<MemoryPackSerializationException>(() => MemoryPackSerializer.Deserialize<string>(bin));
        Assert.Throws<MemoryPackSerializationException>(() => MemoryPackSerializer.Deserialize<StringBuilder>(bin));
    }

    [Fact]
    public void Intern()
    {
        var bin = MemoryPackSerializer.Serialize(Guid.NewGuid().ToString());

        var str1 = MemoryPackSerializer.Deserialize<string>(bin);
        var str2 = MemoryPackSerializer.Deserialize<string>(bin);

        str1.Should().Be(str2);
        object.ReferenceEquals(str1, str2).Should().BeFalse();

        var value = new InternStringTest { Foo = Guid.NewGuid().ToString() };

        var bin2 = MemoryPackSerializer.Serialize(value);

        var v1 = MemoryPackSerializer.Deserialize<InternStringTest>(bin2)!;
        var v2 = MemoryPackSerializer.Deserialize<InternStringTest>(bin2)!;

        v1.Foo.Should().Be(v2.Foo);
        object.ReferenceEquals(v1.Foo, v2.Foo).Should().BeTrue();

        string.IsInterned(v1.Foo!).Should().NotBeNull();
    }
}


[MemoryPackable]
public partial class InternStringTest
{
    [InternStringFormatter]
    public string? Foo { get; set; }
}
