using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace MemoryPack.Generator;

// dotnet/runtime generators.

// https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.RegularExpressions/gen/
// https://github.com/dotnet/runtime/tree/main/src/libraries/System.Text.Json/gen
// https://github.com/dotnet/runtime/tree/main/src/libraries/System.Private.CoreLib/gen
// https://github.com/dotnet/runtime/tree/main/src/libraries/Microsoft.Extensions.Logging.Abstractions/gen
// https://github.com/dotnet/runtime/tree/main/src/libraries/System.Runtime.InteropServices.JavaScript/gen/JSImportGenerator
// https://github.com/dotnet/runtime/tree/main/src/libraries/System.Runtime.InteropServices/gen/LibraryImportGenerator
// https://github.com/dotnet/runtime/tree/main/src/tests/Common/XUnitWrapperGenerator

// documents, blogs.

// https://github.com/dotnet/roslyn/blob/main/docs/features/incremental-generators.md
// https://andrewlock.net/creating-a-source-generator-part-1-creating-an-incremental-source-generator/
// https://qiita.com/WiZLite/items/48f37278cf13be899e40
// https://zenn.dev/pcysl5edgo/articles/6d9be0dd99c008
// https://neue.cc/2021/05/08_600.html
// https://www.thinktecture.com/en/net/roslyn-source-generators-introduction/

// for check generated file
// <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
// <CompilerGeneratedFilesOutputPath>Generated</CompilerGeneratedFilesOutputPath>

[Generator(LanguageNames.CSharp)]
public partial class MemoryPackGenerator : IIncrementalGenerator
{
    public const string MemoryPackableAttributeFullName = "MemoryPack.MemoryPackableAttribute";
    public const string MemoryPackUnionFormatterAttributeFullName = "MemoryPack.MemoryPackUnionFormatterAttribute";
    public const string GenerateTypeScriptAttributeFullName = "MemoryPack.GenerateTypeScriptAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // no need RegisterPostInitializationOutput

        RegisterMemoryPackable(context);
        RegisterCallSiteRegistration(context);
        RegisterTypeScript(context);
    }

    void RegisterMemoryPackable(IncrementalGeneratorInitializationContext context)
    {
        // The info output directory (or null) and whether raw-copied enums and bools are checked.
        var logProvider = context.AnalyzerConfigOptionsProvider
            .Select((configOptions, token) =>
            {
                if (!configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_SerializationInfoOutputDirectory", out var path))
                {
                    path = null;
                }

                var validate = configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_ValidateEnumsAndBools", out var text)
                               && bool.TryParse(text, out var parsed) && parsed;

                return new GenerateOptions(path, validate);
            })
            .WithTrackingName("MemoryPack.MemoryPackable.0_AnalyzerConfigOptionsProvider"); // annotate for IncrementalGeneratorTest

        var typeDeclarations = context.SyntaxProvider.ForAttributeWithMetadataName(
                MemoryPackableAttributeFullName,
                predicate: static (node, token) =>
                {
                    // search [MemoryPackable] class or struct or interface or record
                    return (node is ClassDeclarationSyntax
                                 or StructDeclarationSyntax
                                 or RecordDeclarationSyntax
                                 or InterfaceDeclarationSyntax);
                },
                transform: static (context, token) =>
                {
                    return (TypeDeclarationSyntax)context.TargetNode;
                })
                .WithTrackingName("MemoryPack.MemoryPackable.1_ForAttributeMemoryPackableAttribute");

        var typeDeclarations2 = context.SyntaxProvider.ForAttributeWithMetadataName(
                MemoryPackUnionFormatterAttributeFullName,
                predicate: static (node, token) =>
                {
                    return (node is ClassDeclarationSyntax);
                },
                transform: static (context, token) =>
                {
                    return (TypeDeclarationSyntax)context.TargetNode;
                })
                .WithTrackingName("MemoryPack.MemoryPackable.1_ForAttributeMemoryPackUnion");

        {
            var source = typeDeclarations
                .Combine(context.CompilationProvider)
                .WithComparer(Comparer.Instance)
                .Combine(logProvider)
                .WithTrackingName("MemoryPack.MemoryPackable.2_MemoryPackableCombined");

            if (CommandLineBuild.IsActive)
            {
                context.RegisterSourceOutput(source.Collect(), static (context, sources) =>
                {
                    var outputs = CommandLineBuild.Map(sources, source =>
                    {
                        var output = new HeldGeneratorContext(context.CancellationToken);
                        Generate(source.Left.Item1, source.Left.Item2, source.Right, output);
                        return output;
                    }, context.CancellationToken);

                    foreach (var output in outputs) output.Release(context);
                });
            }
            else
            {
                context.RegisterSourceOutput(source, static (context, source) =>
                {
                    var (typeDeclaration, compilation) = source.Left;

                    Generate(typeDeclaration, compilation, source.Right, new GeneratorContext(context));
                });
            }
        }
        {
            // One module initializer per assembly. Without a JIT it runs the static constructor of every
            // [MemoryPackable] type it can name, which registers that type's formatters and keeps the
            // constructor: NativeAOT can't find a type's registration method at runtime. With a JIT each type
            // registers when it is first asked for, and the initializer names what a type registers for others.
            var registrationSource = typeDeclarations
                .Combine(context.CompilationProvider)
                .WithComparer(Comparer.Instance)
                .Combine(logProvider);

            var registrations = CommandLineBuild.IsActive
                ? registrationSource.Collect().SelectMany(static (sources, token) => CommandLineBuild.Map(sources,
                    source => ModuleRegistration.Create(source.Left.Item1, source.Left.Item2, source.Right, token), token))
                : registrationSource.Select(static (source, token) => ModuleRegistration.Create(source.Left.Item1, source.Left.Item2, source.Right, token));

            var registrationTargets = registrations
                .Where(static x => x != null)
                .Collect()
                .WithTrackingName("MemoryPack.MemoryPackable.3_ModuleRegistrationTargets");

            var moduleSupport = context.CompilationProvider
                .Select(static (compilation, token) => ModuleSupportOf(compilation));

            context.RegisterSourceOutput(registrationTargets.Combine(moduleSupport), static (context, source) =>
            {
                var (targets, support) = source;
                if (support == ModuleSupport.None || targets.IsDefaultOrEmpty) return;

                context.AddSource("MemoryPack.ModuleRegistration.g.cs", EmitModuleRegistration(targets!, support == ModuleSupport.OnDemand));
            });
        }
        {
            var source = typeDeclarations2
                .Combine(context.CompilationProvider)
                .WithComparer(Comparer.Instance)
                .Combine(logProvider)
                .WithTrackingName("MemoryPack.MemoryPackable.2_MemoryPackUnionCombined");

            context.RegisterSourceOutput(source, static (context, source) =>
            {
                var (typeDeclaration, compilation) = source.Left;

                Generate(typeDeclaration, compilation, source.Right, new GeneratorContext(context));
            });
        }
    }

    record GenerateOptions(string? SerializationInfoLogDirectoryPath, bool ValidateEnumsAndBools);

    // The fully qualified name of a type the module initializer can name: not generic, not nested in a
    // generic type, not file-local, and visible to other types in its assembly. Others still register
    // through their static constructor the first time the provider looks them up.
    static string? ModuleRegistrationTarget(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration)
    {
        for (var type = symbol; type != null; type = type.ContainingType)
        {
            if (type.IsGenericType) return null;
            if (type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)) return null;
        }

        // Roslyn 4.3 has no IsFileLocal, so look for the modifier on the declaration and its parents.
        for (SyntaxNode? node = declaration; node != null; node = node.Parent)
        {
            if (node is TypeDeclarationSyntax typeDeclaration && typeDeclaration.Modifiers.Any(x => x.Text == "file")) return null;
        }

        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    enum ModuleSupport
    {
        None,
        AtModuleLoad,
        OnDemand,
    }

    // Whether the compilation can hold a module initializer, and whether the runtime library it builds
    // against lets types register on demand.
    static ModuleSupport ModuleSupportOf(Compilation compilation)
    {
        if (compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ModuleInitializerAttribute") == null) return ModuleSupport.None;

        var provider = compilation.GetTypeByMetadataName("MemoryPack.MemoryPackFormatterProvider");
        var runtimeFeature = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeFeature");
        var onDemand = provider != null && provider.GetMembers("RegistersOnDemand").Length != 0
                       && runtimeFeature != null && runtimeFeature.GetMembers("IsDynamicCodeSupported").Length != 0;
        return onDemand ? ModuleSupport.OnDemand : ModuleSupport.AtModuleLoad;
    }

    readonly record struct ValidatorRegistration(string Type, bool OwnerSpecific);

    // One [MemoryPackable] type the module initializer can name: the raw-copied types it registers a formatter
    // or a check for, and whether it registers for a type the initializer can't name.
    sealed record ModuleRegistration(string Target, EquatableArray<string> Formatters, EquatableArray<ValidatorRegistration> Validators, bool NamesUnnameable)
    {
        public static ModuleRegistration? Create(TypeDeclarationSyntax syntax, Compilation compilation, GenerateOptions options, CancellationToken token)
        {
            if (compilation.GetSemanticModel(syntax.SyntaxTree).GetDeclaredSymbol(syntax, token) is not INamedTypeSymbol symbol) return null;

            var target = ModuleRegistrationTarget(symbol, syntax);
            if (target == null) return null;

            var formatters = new List<string>();
            var validators = new List<ValidatorRegistration>();
            var namesUnnameable = false;

            // A type nothing is generated for has no registrations of its own.
            if (IsPartial(syntax) && (!IsNested(syntax) || IsNestedContainingTypesPartial(syntax)))
            {
                try
                {
                    var meta = new TypeMeta(symbol, ReferenceSymbols.Of(compilation)) { ValidateEnumsAndBools = options.ValidateEnumsAndBools };
                    if (meta.IsUnion || meta.GenerateType != GenerateType.NoGenerate)
                    {
                        foreach (var type in meta.UnmanagedFormatterRegistrations())
                        {
                            if (IsNameable(type, compilation)) formatters.Add(type.FullyQualifiedToString());
                            else namesUnnameable = true;
                        }
                        foreach (var (type, ownerSpecific) in meta.ValidatorRegistrations())
                        {
                            if (IsNameable(type, compilation)) validators.Add(new ValidatorRegistration(type.FullyQualifiedToString(), ownerSpecific));
                            else namesUnnameable = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A type the generator can't read is reported where its code is generated; register it at module load.
                    namesUnnameable = true;
                }
            }

            return new ModuleRegistration(target, formatters.ToArray(), validators.ToArray(), namesUnnameable);
        }
    }

    static string EmitModuleRegistration(IEnumerable<ModuleRegistration> registrations, bool onDemand)
    {
        var targets = registrations
            .GroupBy(x => x.Target, StringComparer.Ordinal)
            .Select(x => x.First())
            .OrderBy(x => x.Target, StringComparer.Ordinal)
            .ToArray();

        const string RunConstructor = "global::System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor";
        const string Provider = "global::MemoryPack.MemoryPackFormatterProvider";

        var sb = new StringBuilder();
        sb.AppendLine("""
// <auto-generated/>
#pragma warning disable CA2255
#pragma warning disable CS0612 // Type or member is obsolete
#pragma warning disable CS0618 // Type or member is obsolete

namespace MemoryPack.Generated
{
    internal static class MemoryPackModuleRegistration
    {
        [global::System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Register()
        {
""");
        if (onDemand)
        {
            sb.AppendLine($$"""
            if (global::System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && {{Provider}}.RegistersOnDemand)
            {
                RegisterOnDemand();
                return;
            }
""");
        }
        sb.AppendLine("""
            RegisterAll();
        }

        static void RegisterAll()
        {
""");
        foreach (var target in targets)
        {
            sb.AppendLine($"            {RunConstructor}(typeof({target.Target}).TypeHandle);");
        }
        sb.AppendLine("""
        }
""");
        if (onDemand)
        {
            // The first type in this order to register for a type is the one named for it, as it is the first
            // whose static constructor RegisterAll runs.
            sb.AppendLine("""

        static void RegisterOnDemand()
        {
""");
            var formatters = new HashSet<string>(StringComparer.Ordinal);
            var validators = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in targets)
            {
                if (target.NamesUnnameable)
                {
                    sb.AppendLine($"            {RunConstructor}(typeof({target.Target}).TypeHandle);");
                    continue;
                }
                foreach (var type in target.Formatters)
                {
                    if (!formatters.Add(type)) continue;
                    sb.AppendLine($"            {Provider}.AddFormatterRegistrant(typeof({type}), typeof({target.Target}));");
                }
                foreach (var validator in target.Validators)
                {
                    if (!validators.Add(validator.Type)) continue;
                    sb.AppendLine($"            {Provider}.AddValidatorRegistrant(typeof({validator.Type}), typeof({target.Target}), {(validator.OwnerSpecific ? "true" : "false")});");
                }
            }
            sb.AppendLine("""
        }
""");
        }
        sb.AppendLine("""
    }
}
""");
        return sb.ToString();
    }

    void RegisterTypeScript(IncrementalGeneratorInitializationContext context)
    {
        var typeScriptEnabled = context.AnalyzerConfigOptionsProvider
            .Select((configOptions, token) =>
            {
                // https://github.com/dotnet/project-system/blob/main/docs/design-time-builds.md
                var isDesignTimeBuild = configOptions.GlobalOptions.TryGetValue("build_property.DesignTimeBuild", out var designTimeBuild) && designTimeBuild == "true";

                string? path;
                if (!configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_TypeScriptOutputDirectory", out path))
                {
                    path = null;
                }
                string ext;
                if (!configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_TypeScriptImportExtension", out ext!))
                {
                    ext = ".js";
                }

                string convertProp;
                if (!configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_TypeScriptConvertPropertyName", out convertProp!))
                {
                    convertProp = "true";
                }

                if (!configOptions.GlobalOptions.TryGetValue("build_property.MemoryPackGenerator_TypeScriptEnableNullableTypes", out var enableNullableTypes))
                {
                    enableNullableTypes = "false";
                }

                if (!bool.TryParse(convertProp, out var convert)) convert = true;

                if (path == null) return null;

                return new TypeScriptGenerateOptions
                {
                    OutputDirectory = path,
                    ImportExtension = ext,
                    ConvertPropertyName = convert,
                    EnableNullableTypes = bool.TryParse(enableNullableTypes, out var enabledNullableTypesParsed) && enabledNullableTypesParsed,
                    IsDesignTimeBuild = isDesignTimeBuild
                };
            });

        var typeScriptDeclarations = context.SyntaxProvider.ForAttributeWithMetadataName(
                GenerateTypeScriptAttributeFullName,
                predicate: static (node, token) =>
                {
                    return (node is ClassDeclarationSyntax
                                 or RecordDeclarationSyntax
                                 or InterfaceDeclarationSyntax);
                },
                transform: static (context, token) =>
                {
                    return (TypeDeclarationSyntax)context.TargetNode;
                });

        var typeScriptGenerateSource = typeScriptDeclarations
            .Combine(context.CompilationProvider)
            .WithComparer(Comparer.Instance)
            .Combine(typeScriptEnabled)
            .Where(x => x.Right != null) // filter
            .Collect();

        context.RegisterSourceOutput(typeScriptGenerateSource, static (context, source) =>
        {
            ReferenceSymbols? reference = null;
            string? generatePath = null;

            var unionMap = new Dictionary<ITypeSymbol, ITypeSymbol>(SymbolEqualityComparer.Default); // <impl, base>
            foreach (var item in source)
            {
                var tsOptions = item.Right;
                if (tsOptions == null) continue;
                if (tsOptions.IsDesignTimeBuild) continue; // designtime build(in IDE), do nothing.

                var syntax = item.Left.Item1;
                var compilation = item.Left.Item2;
                var semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
                var typeSymbol = semanticModel.GetDeclaredSymbol(syntax, context.CancellationToken) as ITypeSymbol;
                if (typeSymbol == null) continue;
                if (reference == null)
                {
                    reference = ReferenceSymbols.Of(compilation);
                }

                if (generatePath is null && item.Right is { } options)
                {
                    generatePath = options.OutputDirectory;
                }

                var isUnion = typeSymbol.ContainsAttribute(reference.MemoryPackUnionAttribute);

                if (isUnion)
                {
                    var unionTags = typeSymbol.GetAttributes()
                        .Where(x => SymbolEqualityComparer.Default.Equals(x.AttributeClass, reference.MemoryPackUnionAttribute))
                        .Where(x => x.ConstructorArguments.Length == 2)
                        .Select(x => (INamedTypeSymbol)x.ConstructorArguments[1].Value!);
                    foreach (var implType in unionTags)
                    {
                        unionMap[implType] = typeSymbol;
                    }
                }
            }

            if (generatePath != null)
            {
                var collector = new TypeCollector();
                foreach (var item in source)
                {
                    var typeDeclaration = item.Left.Item1;
                    var compilation = item.Left.Item2;

                    if (reference == null)
                    {
                        reference = ReferenceSymbols.Of(compilation);
                    }

                    var meta = GenerateTypeScript(typeDeclaration, compilation, item.Right!, context, reference, unionMap);
                    if (meta != null)
                    {
                        collector.Visit(meta, false);
                    }
                }

                GenerateEnums(collector.GetEnums(), generatePath);

                // generate runtime
                var runtime = new[]{
                    ("MemoryPackWriter.ts", TypeScriptRuntime.MemoryPackWriter),
                    ("MemoryPackReader.ts", TypeScriptRuntime.MemoryPackReader),
                };

                foreach (var item in runtime)
                {
                    var filePath = Path.Combine(generatePath, item.Item1);
                    if (!File.Exists(filePath))
                    {
                        File.WriteAllText(filePath, item.Item2, new UTF8Encoding(false));
                    }
                }
            }
        });
    }

    class Comparer : IEqualityComparer<(TypeDeclarationSyntax, Compilation)>
    {
        public static readonly Comparer Instance = new Comparer();

        public bool Equals((TypeDeclarationSyntax, Compilation) x, (TypeDeclarationSyntax, Compilation) y)
        {
            return x.Item1.Equals(y.Item1);
        }

        public int GetHashCode((TypeDeclarationSyntax, Compilation) obj)
        {
            return obj.Item1.GetHashCode();
        }
    }

    class GeneratorContext : IGeneratorContext
    {
        SourceProductionContext context;

        public GeneratorContext(SourceProductionContext context)
        {
            this.context = context;
        }

        public CancellationToken CancellationToken => context.CancellationToken;

        public void AddSource(string hintName, string source)
        {
            context.AddSource(hintName, source);
        }

        public void ReportDiagnostic(Diagnostic diagnostic)
        {
            context.ReportDiagnostic(diagnostic);
        }
    }

    // Keeps what one type's generation produced until its turn comes.
    class HeldGeneratorContext : IGeneratorContext
    {
        readonly List<(string HintName, string Source)> sources = new();
        readonly List<Diagnostic> diagnostics = new();

        public HeldGeneratorContext(CancellationToken cancellationToken)
        {
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }

        public void AddSource(string hintName, string source) => sources.Add((hintName, source));

        public void ReportDiagnostic(Diagnostic diagnostic) => diagnostics.Add(diagnostic);

        public void Release(SourceProductionContext context)
        {
            foreach (var diagnostic in diagnostics) context.ReportDiagnostic(diagnostic);
            foreach (var (hintName, source) in sources) context.AddSource(hintName, source);
        }
    }
}
