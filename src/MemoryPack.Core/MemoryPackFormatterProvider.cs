using MemoryPack.Formatters;
using MemoryPack.Internal;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;

namespace MemoryPack;

// This service provider is not extension point, for wellknown types
// and fallback if can't resolve in compile time(like generics).
// Therefore, unlike MessagePack for C#, it is static and not extensible.

public static partial class MemoryPackFormatterProvider
{
    // for nongenerics methods
    static readonly ConcurrentDictionary<Type, IMemoryPackFormatter> formatters = new ConcurrentDictionary<Type, IMemoryPackFormatter>(Environment.ProcessorCount, 150);

    // custom generic formatters
    static readonly ConcurrentDictionary<Type, Type> genericFormatterFactory = new ConcurrentDictionary<Type, Type>();

    // custom generic collection formatters
    static readonly ConcurrentDictionary<Type, Type> genericCollectionFormatterFactory = new ConcurrentDictionary<Type, Type>();

    // generics known types
    static readonly Dictionary<Type, Type> KnownGenericTypeFormatters = new Dictionary<Type, Type>(3)
    {
        { typeof(KeyValuePair<,>), typeof(KeyValuePairFormatter<,>) },
        { typeof(Lazy<>), typeof(LazyFormatter<>) },
        { typeof(Nullable<>), typeof(NullableFormatter<>) },
    };

    // What a generated type registers for a type other than itself, by the type whose static constructor does it.
    static readonly ConcurrentDictionary<Type, Type> formatterRegistrants = new ConcurrentDictionary<Type, Type>();
    static readonly ConcurrentDictionary<Type, (Type Registrant, bool OwnerSpecific)> validatorRegistrants = new ConcurrentDictionary<Type, (Type, bool)>();

    // Every loaded module's registrations, where types register on demand.
    static readonly ConcurrentQueue<Action> moduleRegistrations = new ConcurrentQueue<Action>();

    /// <summary>
    /// Whether a generated type registers its formatters and checks the first time one is asked for, where
    /// compiling every type's registration at module load costs each process about a second. Always false under
    /// NativeAOT, where registering at module load is what keeps each type's static constructor. With a JIT the
    /// MemoryPack.RegisterAtModuleLoad switch decides; without the switch, whether dynamic code is supported does.
    /// A project that publishes for NativeAOT turns dynamic code off in its JIT builds too, so those need the
    /// switch set to false to register on demand.
    /// </summary>
    [FeatureGuard(typeof(RequiresDynamicCodeAttribute))]
    [UnconditionalSuppressMessage("AOT", "IL4000", Justification = "The AOT compiler replaces the value with false.")]
    public static bool RegistersOnDemand { get; } =
        AppContext.TryGetSwitch("MemoryPack.RegisterAtModuleLoad", out var atModuleLoad)
            ? !atModuleLoad
            : RuntimeFeature.IsDynamicCodeSupported;

    static partial void RegisterInitialFormatters();

    static MemoryPackFormatterProvider()
    {
        // Initialize on startup
        RegisterWellKnownTypesFormatters();
        // Extension for Unity or others
        RegisterInitialFormatters();
    }

    public static bool IsRegistered<T>() => Volatile.Read(ref Check<T>.registered);

    public static void Register<T>(MemoryPackFormatter<T> formatter)
    {
        formatters[typeof(T)] = formatter;
        Volatile.Write(ref Check<T>.registered, true); // avoid to call Cache() constructor called.
        Cache<T>.formatter = formatter;
    }

    public static void Register<T>()
        where T : IMemoryPackFormatterRegister
    {
        T.RegisterFormatter();
    }

    /// <summary>
    /// Registers the formatters for <see cref="Type"/>, <see cref="System.Globalization.CultureInfo"/> and
    /// <see cref="TimeZoneInfo"/>. Each reads a name from the data and looks it up, and a Type loads whatever type
    /// and assembly the data names, so they aren't registered by default. Register them only for trusted data.
    /// </summary>
    [RequiresUnreferencedCode("The data names the types to load, which trimming may have removed.")]
    public static void RegisterPayloadNamedTypeFormatters()
    {
        Register(new TypeFormatter());
        Register(new ArrayFormatter<Type>());
        Register(new CultureInfoFormatter());
        Register(new ArrayFormatter<System.Globalization.CultureInfo>());
        Register(new TimeZoneInfoFormatter());
        Register(new ArrayFormatter<TimeZoneInfo>());
    }

    /// <summary>
    /// For generated code: <paramref name="registrant" />'s static constructor registers the formatter a member
    /// of type <paramref name="type" /> is read with. The first registrant named for a type is kept.
    /// </summary>
    public static void AddFormatterRegistrant(Type type, Type registrant)
    {
        formatterRegistrants.TryAdd(type, registrant);
    }

    /// <summary>
    /// For generated code: <paramref name="registrant" />'s static constructor registers the check for raw copies of
    /// <paramref name="type" />. <paramref name="ownerSpecific" /> when the check covers only the fields the
    /// registrant can reach, so the first registrant named must be the one whose check is used.
    /// </summary>
    public static void AddValidatorRegistrant(Type type, Type registrant, bool ownerSpecific)
    {
        validatorRegistrants.TryAdd(type, (registrant, ownerSpecific));
    }

    /// <summary>For generated code: <paramref name="registerAll" /> runs every registration of one module.</summary>
    public static void AddModuleRegistration(Action registerAll)
    {
        moduleRegistrations.Enqueue(registerAll);
    }

    /// <summary>
    /// Registers every generated type of the modules loaded so far that has not been asked for yet. An app that
    /// registers on demand can call it from a background thread as it starts, so later first uses find their type
    /// compiled. Does nothing where types register at module load.
    /// </summary>
    public static void RegisterLoadedModules()
    {
        while (moduleRegistrations.TryDequeue(out var registerAll))
        {
            registerAll();
        }
    }

    public static void RegisterGenericType(Type genericType, Type genericFormatterType)
    {
        if (genericType.IsGenericType && genericFormatterType.IsGenericType)
        {
            genericFormatterFactory[genericType] = genericFormatterType;
        }
        else
        {
            MemoryPackSerializationException.ThrowMessage($"Registered type is not generic type. genericType:{genericType.FullName}, formatterType:{genericFormatterType.FullName}");
        }
    }

    public static void RegisterCollection<TCollection, TElement>()
        where TCollection : ICollection<TElement?>, new()
    {
        Register(new GenericCollectionFormatter<TCollection, TElement>());
    }

    public static void RegisterCollection(Type genericCollectionType)
    {
        if (genericCollectionType.IsGenericType && genericCollectionType.GetGenericArguments().Length == 1)
        {
            genericCollectionFormatterFactory[genericCollectionType] = typeof(GenericCollectionFormatter<,>);
        }
        else
        {
            MemoryPackSerializationException.ThrowMessage($"Registered generic collection is not filled generic formatter constraint. type: {genericCollectionType.FullName}");
        }
    }

    public static void RegisterSet<TSet, TElement>()
        where TSet : ISet<TElement?>, new()
    {
        Register(new GenericSetFormatter<TSet, TElement>());
    }

    public static void RegisterSet(Type genericSetType)
    {
        if (genericSetType.IsGenericType && genericSetType.GetGenericArguments().Length == 1)
        {
            genericCollectionFormatterFactory[genericSetType] = typeof(GenericSetFormatter<,>);
        }
        else
        {
            MemoryPackSerializationException.ThrowMessage($"Registered generic set is not filled generic formatter constraint. type: {genericSetType.FullName}");
        }
    }

    public static void RegisterDictionary<TDictionary, TKey, TValue>()
            where TKey : notnull
            where TDictionary : IDictionary<TKey, TValue?>, new()
    {
        Register(new GenericDictionaryFormatter<TDictionary, TKey, TValue>());
    }

    public static void RegisterDictionary(Type genericDictionaryType)
    {
        if (genericDictionaryType.IsGenericType && genericDictionaryType.GetGenericArguments().Length == 2)
        {
            genericCollectionFormatterFactory[genericDictionaryType] = typeof(GenericDictionaryFormatter<,,>);
        }
        else
        {
            MemoryPackSerializationException.ThrowMessage($"Registered generic collection is not filled generic formatter constraint. type: {genericDictionaryType.FullName}");
        }
    }

    // almostly get from Writer/Reader
    // in future, will change static provider to instance provider.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static MemoryPackFormatter<T> GetFormatter<T>()
    {
        var formatter = Cache<T>.formatter;
        if (formatter != null) return formatter;

        if (Volatile.Read(ref Check<T>.registered) && formatters.TryGetValue(typeof(T), out var registeredFormatter))
        {
            return (MemoryPackFormatter<T>)registeredFormatter;
        }

        return formatter!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IMemoryPackFormatter GetFormatter(Type type)
    {
        if (formatters.TryGetValue(type, out var formatter))
        {
            return formatter;
        }

        if (TryRunFormatterRegistrant(type) | TryRunRegisteringConstructor(type))
        {
            // try again
            if (formatters.TryGetValue(type, out formatter))
            {
                return formatter;
            }
        }

        if (TypeHelpers.IsAnonymous(type))
        {
            formatter = new ErrorMemoryPackFormatter(type, "Serialize anonymous type is not supported, use record or tuple instead.");
            goto END;
        }

        // non registered, try to create generic formatter
        // can not detect IsReferenceOrContainsReference but it only uses array type select so safe).
        var formatter2 = CreateGenericFormatter(type, typeIsReferenceOrContainsReferences: true) as IMemoryPackFormatter;
        if (formatter2 == null)
        {
            formatter2 = new ErrorMemoryPackFormatter(type);
        }
        formatter = formatter2;

    END:
        formatters[type] = formatter;
        return formatter;
    }

    // A type implementing IMemoryPackFormatterRegister registers its formatters from its static
    // constructor (generated types always do), so running that constructor registers them. Nothing
    // reflects over the type's members, so NativeAOT needs no metadata for it. The generated module
    // initializer names each type directly, which keeps its constructor; one that is gone registers
    // nothing and the error formatter says so.
    [UnconditionalSuppressMessage("Trimming", "IL2059", Justification = "Generated module initializers root these constructors.")]
    static bool TryRunRegisteringConstructor(Type type)
    {
        if (!typeof(IMemoryPackFormatterRegister).IsAssignableFrom(type)) return false;

        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        return true;
    }

    // The formatter for a type one generated type reads as a member, registered by that type's static constructor.
    [UnconditionalSuppressMessage("Trimming", "IL2059", Justification = "Registrants are named only where types register on demand, which needs a JIT.")]
    static bool TryRunFormatterRegistrant(Type type)
    {
        if (!formatterRegistrants.TryGetValue(type, out var registrant)) return false;

        RuntimeHelpers.RunClassConstructor(registrant.TypeHandle);
        return true;
    }

    // Everything that registers a check for raw copies of the type: the type itself, then the type named for it.
    [UnconditionalSuppressMessage("Trimming", "IL2059", Justification = "Registrants are named only where types register on demand, which needs a JIT.")]
    internal static void RunValidatorRegistrants(Type type)
    {
        TryRunRegisteringConstructor(type);
        if (validatorRegistrants.TryGetValue(type, out var entry)) RuntimeHelpers.RunClassConstructor(entry.Registrant.TypeHandle);
    }

    // Before another type registers its own check for the type: the type named for it, when checks differ by owner.
    [UnconditionalSuppressMessage("Trimming", "IL2059", Justification = "Registrants are named only where types register on demand, which needs a JIT.")]
    internal static void RunOwnerSpecificValidatorRegistrant(Type type)
    {
        if (validatorRegistrants.TryGetValue(type, out var entry) && entry.OwnerSpecific) RuntimeHelpers.RunClassConstructor(entry.Registrant.TypeHandle);
    }

    static class Check<T>
    {
        public static bool registered;
    }

    static class Cache<T>
    {
        public static MemoryPackFormatter<T> formatter = default!;

        static Cache()
        {
            if (Volatile.Read(ref Check<T>.registered)) return;

            try
            {
                var type = typeof(T);
                if (TryRunFormatterRegistrant(type) && Volatile.Read(ref Check<T>.registered)) return;

                if (TryRunRegisteringConstructor(type))
                {
                    if (Volatile.Read(ref Check<T>.registered)) return;

                    formatter = new ErrorMemoryPackFormatter<T>($"{type.FullName} implements IMemoryPackFormatterRegister, but its static constructor registered no formatter.");
                    goto END;
                }

                if (TypeHelpers.IsAnonymous(type))
                {
                    formatter = new ErrorMemoryPackFormatter<T>("Serialize anonymous type is not supported, use record or tuple instead.");
                    goto END;
                }

                // Enums and structs without references are copied as they are. Built here, where T is
                // known, so the formatter needs no runtime generic instantiation.
                if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                {
                    formatter = new DangerousUnmanagedFormatter<T>();
                    goto END;
                }

                var f = CreateGenericFormatter(type, typeIsReferenceOrContainsReferences: true) as MemoryPackFormatter<T>;

                formatter = f ?? new ErrorMemoryPackFormatter<T>();
            }
            catch (Exception ex)
            {
                formatter = new ErrorMemoryPackFormatter<T>(ex);
            }

        END:
            formatters[typeof(T)] = formatter;
            Volatile.Write(ref Check<T>.registered, true);
        }
    }

    // The fallback for arrays and generic types nothing registered. Under NativeAOT the instantiation
    // may not exist; then the exception reaches Cache<T>, whose error formatter names the type when
    // it is used. Register such formatters explicitly to make them AOT-safe.
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Failure is reported through ErrorMemoryPackFormatter.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Failure is reported through ErrorMemoryPackFormatter.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Formatters keep their parameterless constructors through [Preserve].")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Formatters keep their parameterless constructors through [Preserve].")]
    [UnconditionalSuppressMessage("Trimming", "IL2077", Justification = "Formatters keep their parameterless constructors through [Preserve].")]
    internal static object? CreateGenericFormatter(Type type, bool typeIsReferenceOrContainsReferences)
    {
        Type? formatterType = null;

        if (type.IsArray)
        {
            if (type.IsSZArray)
            {
                if (!typeIsReferenceOrContainsReferences)
                {
                    formatterType = typeof(DangerousUnmanagedArrayFormatter<>).MakeGenericType(type.GetElementType()!);
                    goto CREATE;
                }
                else
                {
                    formatterType = typeof(ArrayFormatter<>).MakeGenericType(type.GetElementType()!);
                    goto CREATE;
                }
            }
            else
            {
                var rank = type.GetArrayRank();
                switch (rank)
                {
                    case 2:
                        formatterType = typeof(TwoDimensionalArrayFormatter<>).MakeGenericType(type.GetElementType()!);
                        goto CREATE;
                    case 3:
                        formatterType = typeof(ThreeDimensionalArrayFormatter<>).MakeGenericType(type.GetElementType()!);
                        goto CREATE;
                    case 4:
                        formatterType = typeof(FourDimensionalArrayFormatter<>).MakeGenericType(type.GetElementType()!);
                        goto CREATE;
                    default:
                        return null; // not supported
                }
            }
        }

        if (type.IsEnum || !typeIsReferenceOrContainsReferences)
        {
            formatterType = typeof(DangerousUnmanagedFormatter<>).MakeGenericType(type);
            goto CREATE;
        }

        formatterType = TryCreateGenericFormatterType(type, TupleFormatterTypes.TupleFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, KnownGenericTypeFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, ArrayLikeFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, CollectionFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, ImmutableCollectionFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, FrozenCollectionFormatters);
        if (formatterType != null) goto CREATE;

        formatterType = TryCreateGenericFormatterType(type, InterfaceCollectionFormatters);
        if (formatterType != null) goto CREATE;

        // finally custom generated
        formatterType = TryCreateGenericFormatterType(type, genericFormatterFactory);
        if (formatterType != null) goto CREATE;

        // genericCollectionFormatterFactory
        formatterType = TryCreateGenericCollectionFormatterType(type);
        if (formatterType != null) goto CREATE;

        // Can't resolve formatter, return null(will create ErrorMemoryPackFormatter<T>).
        return null;

    CREATE:
        return Activator.CreateInstance(formatterType);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "See CreateGenericFormatter.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "See CreateGenericFormatter.")]
    static Type? TryCreateGenericFormatterType(Type type, IDictionary<Type, Type> knownTypes)
    {
        if (type.IsGenericType)
        {
            var genericDefinition = type.GetGenericTypeDefinition();

            if (knownTypes.TryGetValue(genericDefinition, out var formatterType))
            {
                return formatterType.MakeGenericType(type.GetGenericArguments());
            }
        }

        return null;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "See CreateGenericFormatter.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "See CreateGenericFormatter.")]
    static Type? TryCreateGenericCollectionFormatterType(Type type)
    {
        if (type.IsGenericType && genericCollectionFormatterFactory.TryGetValue(type.GetGenericTypeDefinition(), out var formatterType))
        {
            var elementTypes = type.GetGenericArguments();

            // formatterType is <TCollection, TArgs> so concat type at first
            return formatterType.MakeGenericType(elementTypes.Prepend(type).ToArray());
        }

        return null;
    }
}

internal sealed class ErrorMemoryPackFormatter : IMemoryPackFormatter
{
    readonly Type type;
    readonly string? message;

    public ErrorMemoryPackFormatter(Type type)
    {
        this.type = type;
        this.message = null;
    }

    public ErrorMemoryPackFormatter(Type type, string message)
    {
        this.type = type;
        this.message = message;
    }

    public void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref object? value)
        where TBufferWriter : IBufferWriter<byte>
    {
        Throw();
    }

    public void Deserialize(ref MemoryPackReader reader, scoped ref object? value)
    {
        Throw();
    }

    [DoesNotReturn]
    void Throw()
    {
        if (message != null)
        {
            MemoryPackSerializationException.ThrowMessage(message);
        }
        else
        {
            MemoryPackSerializationException.ThrowNotRegisteredInProvider(type);
        }
    }
}

internal sealed class ErrorMemoryPackFormatter<T> : MemoryPackFormatter<T>
{
    readonly Exception? exception;
    readonly string? message;

    public ErrorMemoryPackFormatter()
    {
        this.exception = null;
        this.message = null;
    }

    public ErrorMemoryPackFormatter(Exception exception)
    {
        this.exception = exception;
        this.message = null;
    }

    public ErrorMemoryPackFormatter(string message)
    {
        this.exception = null;
        this.message = message;
    }

    public override void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref T? value)
    {
        Throw();
    }

    public override void Deserialize(ref MemoryPackReader reader, scoped ref T? value)
    {
        Throw();
    }

    [DoesNotReturn]
    void Throw()
    {
        if (exception != null)
        {
            MemoryPackSerializationException.ThrowRegisterInProviderFailed(typeof(T), exception);
        }
        else if (message != null)
        {
            MemoryPackSerializationException.ThrowMessage(message);
        }
        else
        {
            MemoryPackSerializationException.ThrowNotRegisteredInProvider(typeof(T));
        }
    }
}
