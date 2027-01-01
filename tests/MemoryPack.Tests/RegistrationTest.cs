using System;
using System.Collections.Generic;
using System.IO.Compression;

namespace MemoryPack.Tests;

// Formatters register without reflecting over the type: a type's static constructor registers them, and
// the provider runs it when the type is first asked for. Where types register at module load
// (MemoryPack.RegisterAtModuleLoad, or no JIT) the module initializer has run every nameable one already.
public class RegistrationTest
{
    static byte[] Patch(byte[] bytes, int offset, byte value)
    {
        var copy = (byte[])bytes.Clone();
        copy[offset] = value;
        return copy;
    }

    [Fact]
    public void UntouchedTypeRegistersWhenFirstAskedFor()
    {
        // Nothing else names RegistrationProbe, so before this only the module initializer could have registered it.
        MemoryPackFormatterProvider.IsRegistered<RegistrationProbe>().Should().Be(!MemoryPackFormatterProvider.RegistersOnDemand);

        var bin = MemoryPackSerializer.Serialize(new RegistrationProbe { Value = 7 });
        MemoryPackSerializer.Deserialize<RegistrationProbe>(bin)!.Value.Should().Be(7);
        MemoryPackFormatterProvider.IsRegistered<RegistrationProbe>().Should().BeTrue();
        MemoryPackFormatterProvider.IsRegistered<RegistrationProbe[]>().Should().BeTrue();
    }

    [Fact]
    public void LoadedModulesRegisterTheTypesNothingHasAskedFor()
    {
        // A second copy of both assemblies has statics of its own, so registering everything there leaves the
        // types the other tests need untouched alone.
        var context = new System.Runtime.Loader.AssemblyLoadContext(nameof(LoadedModulesRegisterTheTypesNothingHasAskedFor), isCollectible: true);
        try
        {
            var core = context.LoadFromAssemblyPath(typeof(MemoryPackSerializer).Assembly.Location);
            var tests = context.LoadFromAssemblyPath(typeof(RegistrationTest).Assembly.Location);
            var provider = core.GetType(typeof(MemoryPackFormatterProvider).FullName!)!;
            provider.Should().NotBeSameAs(typeof(MemoryPackFormatterProvider));

            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(tests.ManifestModule.ModuleHandle);
            var isRegistered = provider.GetMethod(nameof(MemoryPackFormatterProvider.IsRegistered))!
                .MakeGenericMethod(tests.GetType(typeof(RegistrationProbe).FullName!)!);
            isRegistered.Invoke(null, null).Should().Be(!MemoryPackFormatterProvider.RegistersOnDemand);

            provider.GetMethod(nameof(MemoryPackFormatterProvider.RegisterLoadedModules))!.Invoke(null, null);
            isRegistered.Invoke(null, null).Should().Be(true);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void CheckIsFoundBeforeTheTypeRegisteringItHasRun()
    {
        // Only OnDemandLevelHolder registers the check, and nothing has touched it.
        var act = () => MemoryPackSerializer.Deserialize<OnDemandLevel>(BitConverter.GetBytes(9));
        act.Should().Throw<MemoryPackSerializationException>();
        MemoryPackSerializer.Deserialize<OnDemandLevel>(BitConverter.GetBytes(2)).Should().Be(OnDemandLevel.High);
    }

    [Fact]
    public void CheckIsFoundForARawArray()
    {
        var bytes = MemoryPackSerializer.Serialize(new[] { OnDemandArrayLevel.Low, OnDemandArrayLevel.High });
        var act = () => MemoryPackSerializer.Deserialize<OnDemandArrayLevel[]>(Patch(bytes, bytes.Length - 4, 9));
        act.Should().Throw<MemoryPackSerializationException>();
        MemoryPackSerializer.Deserialize<OnDemandArrayLevel[]>(bytes).Should().Equal(OnDemandArrayLevel.Low, OnDemandArrayLevel.High);
    }

    [Fact]
    public void OwnCheckOfAnUnmanagedTypeIsFoundBeforeItHasRun()
    {
        // The value is copied raw, so nothing but the lookup runs OnDemandSelfChecked's static constructor.
        var bytes = MemoryPackSerializer.Serialize(new OnDemandSelfChecked { Level = OnDemandSelfLevel.Low });
        var act = () => MemoryPackSerializer.Deserialize<OnDemandSelfChecked>(Patch(bytes, 0, 9));
        act.Should().Throw<MemoryPackSerializationException>();
    }

    [Fact]
    public void CheckCoveringMoreFieldsIsKeptWhenAnotherTypeRunsFirst()
    {
        // OnDemandGuarded.Inside sorts first and reaches the private field; OnDemandGuardedOutside can't.
        var outside = MemoryPackSerializer.Serialize(new OnDemandGuardedOutside { Value = new OnDemandGuarded(OnDemandGuardedLevel.High) });
        MemoryPackSerializer.Deserialize<OnDemandGuardedOutside>(outside)!.Value.Level.Should().Be(OnDemandGuardedLevel.High);

        var raw = MemoryPackSerializer.Serialize(new OnDemandGuarded(OnDemandGuardedLevel.Low));
        var act = () => MemoryPackSerializer.Deserialize<OnDemandGuarded>(Patch(raw, 0, 9));
        act.Should().Throw<MemoryPackSerializationException>();
    }

    [Fact]
    public void RawCopiedMemberTypeGetsTheFormatterItsOwnerRegisters()
    {
        // The pair is copied raw. Its formatter checks the enum inside; a plain copy, the provider's own choice, would not.
        var map = new Dictionary<string, KeyValuePair<OnDemandPairLevel, bool>> { ["a"] = new(OnDemandPairLevel.High, true) };
        var bytes = MemoryPackSerializer.Serialize(map);
        MemoryPackSerializer.Deserialize<Dictionary<string, KeyValuePair<OnDemandPairLevel, bool>>>(bytes)!["a"].Key.Should().Be(OnDemandPairLevel.High);

        var act = () => MemoryPackSerializer.Deserialize<Dictionary<string, KeyValuePair<OnDemandPairLevel, bool>>>(Patch(bytes, bytes.Length - 8, 9));
        act.Should().Throw<MemoryPackSerializationException>();
    }

    [Fact]
    public void NamedTupleMemberRegisters()
    {
        var value = new OnDemandTupleHolder { Items = new() { ["a"] = (OnDemandTupleLevel.High, true) } };
        var read = MemoryPackSerializer.Deserialize<OnDemandTupleHolder>(MemoryPackSerializer.Serialize(value))!;
        read.Items!["a"].Should().Be((OnDemandTupleLevel.High, true));
    }

    [Fact]
    public void ClosedGenericRegistersThroughItsStaticConstructor()
    {
        var value = new GenericRegistrationProbe<long> { Value = 42 };
        var bin = MemoryPackSerializer.Serialize(value);
        MemoryPackSerializer.Deserialize<GenericRegistrationProbe<long>>(bin)!.Value.Should().Be(42);
    }

    [Fact]
    public void NonGenericLookupRegistersThroughStaticConstructor()
    {
        var bin = MemoryPackSerializer.Serialize(typeof(NonGenericRegistrationProbe), new NonGenericRegistrationProbe { Text = "x" });
        var read = (NonGenericRegistrationProbe)MemoryPackSerializer.Deserialize(typeof(NonGenericRegistrationProbe), bin)!;
        read.Text.Should().Be("x");
    }

    [Fact]
    public void UnregisteredUnmanagedStructGetsFormatter()
    {
        var value = new UnregisteredStruct { A = 3, B = 4.5 };
        var bin = MemoryPackSerializer.Serialize(new UnregisteredStructHolder { Items = new() { value } });
        MemoryPackSerializer.Deserialize<UnregisteredStructHolder>(bin)!.Items![0].Should().Be(value);
    }

    [Fact]
    public void CallSiteTypesRegisterAtModuleLoad()
    {
        // The registrations happen before this method runs; the calls below only make them call sites.
        MemoryPackFormatterProvider.IsRegistered<Dictionary<int, CallSiteOnly>>().Should().BeTrue();
        MemoryPackFormatterProvider.IsRegistered<List<List<CallSiteOnly>>>().Should().BeTrue();
        MemoryPackFormatterProvider.IsRegistered<List<CallSiteOnly>>().Should().BeTrue();
        MemoryPackFormatterProvider.IsRegistered<UnregisteredStruct[]>().Should().BeTrue();

        var map = new Dictionary<int, CallSiteOnly> { [1] = new() { Name = "a" } };
        MemoryPackSerializer.Deserialize<Dictionary<int, CallSiteOnly>>(MemoryPackSerializer.Serialize(map))![1].Name.Should().Be("a");

        var nested = new List<List<CallSiteOnly>> { new() { new() { Name = "b" } } };
        MemoryPackSerializer.Deserialize<List<List<CallSiteOnly>>>(MemoryPackSerializer.Serialize(nested))![0][0].Name.Should().Be("b");

        var structs = new[] { new UnregisteredStruct { A = 1, B = 2 } };
        MemoryPackSerializer.Deserialize<UnregisteredStruct[]>(MemoryPackSerializer.Serialize(structs)).Should().Equal(structs);
    }

    [Fact]
    public void CustomFormatterTakesAttributeArguments()
    {
        // The attribute caps decompression at 16 bytes, so a 100-byte payload must be rejected on read.
        var bin = MemoryPackSerializer.Serialize(new CappedBrotli { Payload = new byte[100] });
        var act = () => MemoryPackSerializer.Deserialize<CappedBrotli>(bin);
        act.Should().Throw<MemoryPackSerializationException>();

        var small = MemoryPackSerializer.Serialize(new CappedBrotli { Payload = new byte[8] });
        MemoryPackSerializer.Deserialize<CappedBrotli>(small)!.Payload.Should().HaveCount(8);
    }
}

[MemoryPackable]
public partial class RegistrationProbe
{
    public int Value { get; set; }
}

[MemoryPackable]
public partial class GenericRegistrationProbe<T>
{
    public T? Value { get; set; }
}

[MemoryPackable]
public partial class NonGenericRegistrationProbe
{
    public string? Text { get; set; }
}

public struct UnregisteredStruct
{
    public int A;
    public double B;
}

[MemoryPackable]
public partial class UnregisteredStructHolder
{
    public List<UnregisteredStruct>? Items { get; set; }
}

[MemoryPackable]
public partial class CallSiteOnly
{
    public string? Name { get; set; }
}

public enum OnDemandLevel
{
    Low = 1,
    High = 2,
}

[MemoryPackable]
public partial class OnDemandLevelHolder
{
    public OnDemandLevel Value;
}

public enum OnDemandArrayLevel
{
    Low = 1,
    High = 2,
}

[MemoryPackable]
public partial class OnDemandArrayLevelHolder
{
    public OnDemandArrayLevel Value;
}

public enum OnDemandSelfLevel
{
    Low = 1,
    High = 2,
}

[MemoryPackable]
public partial struct OnDemandSelfChecked
{
    public OnDemandSelfLevel Level;
}

public enum OnDemandGuardedLevel
{
    Low = 1,
    High = 2,
}

public partial struct OnDemandGuarded
{
    OnDemandGuardedLevel level;
    public bool On;

    public OnDemandGuarded(OnDemandGuardedLevel level)
    {
        this.level = level;
        On = true;
    }

    public OnDemandGuardedLevel Level => level;

    [MemoryPackable]
    public partial class Inside
    {
        public OnDemandGuarded Value;
    }
}

[MemoryPackable]
public partial class OnDemandGuardedOutside
{
    public OnDemandGuarded Value;
}

public enum OnDemandPairLevel
{
    Low = 1,
    High = 2,
}

[MemoryPackable]
public partial class OnDemandPairsHolder
{
    public Dictionary<string, KeyValuePair<OnDemandPairLevel, bool>>? Items { get; set; }
}

public enum OnDemandTupleLevel
{
    Low = 1,
    High = 2,
}

[MemoryPackable]
public partial class OnDemandTupleHolder
{
    public Dictionary<string, (OnDemandTupleLevel Level, bool On)>? Items { get; set; }
}

[MemoryPackable]
public partial class CappedBrotli
{
    [BrotliFormatter(CompressionLevel.Fastest, decompressionSizeLimit: 16)]
    public byte[]? Payload { get; set; }
}
