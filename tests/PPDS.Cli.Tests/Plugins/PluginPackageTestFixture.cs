using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PPDS.Cli.Plugins.Extraction;

namespace PPDS.Cli.Tests.Plugins;

internal sealed record TestPackageAssembly(
    string AssemblyName,
    string FileName,
    string Source,
    bool ReferencesSdk = false,
    bool ReferencesPpdsPlugins = false,
    bool IncludeInPackage = true,
    IReadOnlyList<string>? AssemblyReferences = null,
    byte[]? StrongNamePublicKey = null,
    byte[]? PrecompiledImage = null,
    string? PpdsPluginsAlias = null,
    IReadOnlyDictionary<string, string>? AssemblyReferenceAliases = null);

public enum TestPluginTypeShape
{
    Concrete,
    Private,
    Abstract,
    Interface,
    OpenGeneric,
    Static,
    ValueType,
    PrivateConstructor,
    UnsupportedConstructor
}

internal static class PluginPackageTestFixture
{
    internal static string Create(
        string directory,
        string fileName,
        string packageId,
        params TestPackageAssembly[] assemblies)
    {
        var nupkgPath = Path.Combine(directory, fileName);
        using var stream = File.Create(nupkgPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        var nuspec = archive.CreateEntry($"{packageId}.nuspec");
        using (var writer = new StreamWriter(nuspec.Open(), Encoding.UTF8))
        {
            writer.Write($$"""
                <?xml version="1.0"?>
                <package><metadata><id>{{packageId}}</id><version>1.0.0</version></metadata></package>
                """);
        }

        var compiledAssemblies = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies)
        {
            var image = Compile(assembly, compiledAssemblies);
            // Replacing an earlier reference image lets adversarial tests compile against one
            // strong-name identity and then package a same-simple-name assembly with a different
            // identity. Normal fixtures still use unique names.
            compiledAssemblies[assembly.AssemblyName] = image;

            if (assembly.IncludeInPackage)
            {
                var entry = archive.CreateEntry($"lib/net462/{assembly.FileName}");
                using var entryStream = entry.Open();
                entryStream.Write(image);
            }
            else
            {
                File.WriteAllBytes(Path.Combine(directory, assembly.FileName), image);
            }
        }

        if (assemblies.Any(assembly => assembly.ReferencesPpdsPlugins))
        {
            var attributesEntry = archive.CreateEntry("lib/net462/PPDS.Plugins.dll");
            using var attributesStream = attributesEntry.Open();
            using var attributesFile = File.OpenRead(typeof(PPDS.Plugins.PluginStepAttribute).Assembly.Location);
            attributesFile.CopyTo(attributesStream);
        }

        return nupkgPath;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> SingleAssemblies = new();

    /// <summary>A real, empty assembly of the given name, for tests whose upload is checked but never loaded.</summary>
    internal static byte[] CreateAssembly(string name) => SingleAssemblies.GetOrAdd(name,
        static key => Compile(new TestPackageAssembly(key, key + ".dll", "public class Marker { }"), new Dictionary<string, byte[]>()));

    /// <summary>An assembly of the given source, which can use the Dataverse SDK.</summary>
    internal static byte[] CreateAssembly(string name, string source, bool referencesPpdsPlugins = false, bool signed = false)
        => Compile(new TestPackageAssembly(name, name + ".dll", source, ReferencesSdk: true, ReferencesPpdsPlugins: referencesPpdsPlugins,
            StrongNamePublicKey: signed ? typeof(object).Assembly.GetName().GetPublicKey() : null), new Dictionary<string, byte[]>());

    /// <summary>An assembly whose source uses <c>Missing.Base</c> or <c>Missing.IHelper</c>, from an assembly that is not provided.</summary>
    internal static byte[] CreateAssemblyMissingItsDependency(string name, string source)
    {
        var missing = Compile(new TestPackageAssembly("Missing", "Missing.dll", "namespace Missing { public class Base { } public interface IHelper { } }"), new Dictionary<string, byte[]>());
        return Compile(new TestPackageAssembly(name, name + ".dll", source, ReferencesSdk: true, AssemblyReferences: ["Missing"]),
            new Dictionary<string, byte[]> { ["Missing"] = missing });
    }

    private static byte[] Compile(
        TestPackageAssembly source,
        IReadOnlyDictionary<string, byte[]> compiledAssemblies)
    {
        if (source.PrecompiledImage != null)
            return source.PrecompiledImage;

        var referenceDirectory = AssemblyExtractor.GetNet462ReferenceAssemblyDirectory();
        if (referenceDirectory == null)
            throw new InvalidOperationException("The embedded net462 reference assemblies are unavailable.");

        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(Path.Combine(referenceDirectory, "mscorlib.dll"))
        };

        if (source.ReferencesSdk)
        {
            references.Add(MetadataReference.CreateFromFile(Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Microsoft.Xrm.Sdk.net462.dll")));
            // Early-bound classes derive from SDK classes, which use types from these libraries.
            foreach (var library in new[] { "System.dll", "System.Core.dll", "System.Runtime.Serialization.dll" })
                references.Add(MetadataReference.CreateFromFile(Path.Combine(referenceDirectory, library)));
        }
        if (source.ReferencesPpdsPlugins)
        {
            var properties = string.IsNullOrEmpty(source.PpdsPluginsAlias)
                ? MetadataReferenceProperties.Assembly
                : MetadataReferenceProperties.Assembly.WithAliases([source.PpdsPluginsAlias]);
            references.Add(MetadataReference.CreateFromFile(
                typeof(PPDS.Plugins.PluginStepAttribute).Assembly.Location,
                properties));
        }
        if (source.AssemblyReferences != null)
        {
            foreach (var assemblyName in source.AssemblyReferences)
            {
                if (!compiledAssemblies.TryGetValue(assemblyName, out var image))
                {
                    throw new InvalidOperationException(
                        $"Test assembly reference '{assemblyName}' must be declared before '{source.AssemblyName}'.");
                }

                var properties = source.AssemblyReferenceAliases?.TryGetValue(
                    assemblyName,
                    out var alias) == true
                        ? MetadataReferenceProperties.Assembly.WithAliases([alias])
                        : MetadataReferenceProperties.Assembly;
                references.Add(MetadataReference.CreateFromImage(image, properties));
            }
        }

        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        if (source.StrongNamePublicKey is { Length: > 0 })
        {
            options = options
                .WithCryptoPublicKey(ImmutableArray.Create(source.StrongNamePublicKey))
                .WithPublicSign(true);
        }

        var compilation = CSharpCompilation.Create(
            source.AssemblyName,
            [CSharpSyntaxTree.ParseText(source.Source)],
            references,
            options);

        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                string.Join(Environment.NewLine, result.Diagnostics.Select(diagnostic => diagnostic.ToString())));
        }

        return output.ToArray();
    }

    /// <summary>
    /// Emits the minimal metadata shape C# cannot preserve: a concrete class whose only
    /// InterfaceImpl is an externally declared derived interface. Roslyn flattens IPlugin onto
    /// the class, which would bypass the external AssemblyRef identity branch this fixture is
    /// intended to exercise.
    /// </summary>
    internal static byte[] CreateExternalDerivedInterfaceConsumerImage(
        string referencedAssemblyName,
        byte[] referencedAssemblyPublicKey)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(
            generation: 0,
            metadata.GetOrAddString("Contoso.RuntimePlugins.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default,
            default);
        metadata.AddAssembly(
            metadata.GetOrAddString("Contoso.RuntimePlugins"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None);

        var mscorlib = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 }),
            (AssemblyFlags)0,
            default);
        var frameworkToken = SHA1.HashData(referencedAssemblyPublicKey)[^8..];
        Array.Reverse(frameworkToken);
        var framework = metadata.AddAssemblyReference(
            metadata.GetOrAddString(referencedAssemblyName),
            new Version(0, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(frameworkToken),
            (AssemblyFlags)0,
            default);
        var objectType = metadata.AddTypeReference(
            mscorlib,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("Object"));
        var derivedInterface = metadata.AddTypeReference(
            framework,
            metadata.GetOrAddString("Contoso.Framework"),
            metadata.GetOrAddString("IDerivedPlugin"));

        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        var runtimePlugin = metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("Contoso"),
            metadata.GetOrAddString("RuntimePlugin"),
            objectType,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddInterfaceImplementation(runtimePlugin, derivedInterface);
        AddInstanceConstructor(metadata, MethodAttributes.Public);

        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(
                imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();
    }

    /// <summary>
    /// Emits a concrete type whose direct IPlugin TypeRef uses a caller-controlled SDK
    /// version/culture while retaining the official public-key token. C# compilation always
    /// copies the real reference identity, so raw metadata is required for these adversarial cases.
    /// </summary>
    internal static byte[] CreateDirectPluginInterfaceConsumerImage(
        Version sdkVersion,
        string? sdkCulture)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(
            generation: 0,
            metadata.GetOrAddString("Contoso.RuntimePlugins.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default,
            default);
        metadata.AddAssembly(
            metadata.GetOrAddString("Contoso.RuntimePlugins"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None);

        var mscorlib = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 }),
            (AssemblyFlags)0,
            default);
        var sdk = metadata.AddAssemblyReference(
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            sdkVersion,
            string.IsNullOrEmpty(sdkCulture) ? default : metadata.GetOrAddString(sdkCulture),
            metadata.GetOrAddBlob(new byte[] { 0x31, 0xbf, 0x38, 0x56, 0xad, 0x36, 0x4e, 0x35 }),
            (AssemblyFlags)0,
            default);
        var objectType = metadata.AddTypeReference(
            mscorlib,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("Object"));
        var pluginInterface = metadata.AddTypeReference(
            sdk,
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            metadata.GetOrAddString("IPlugin"));

        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        var runtimePlugin = metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("Contoso"),
            metadata.GetOrAddString("RuntimePlugin"),
            objectType,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddInterfaceImplementation(runtimePlugin, pluginInterface);
        AddInstanceConstructor(metadata, MethodAttributes.Public);

        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(
                imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();
    }

    /// <summary>
    /// Emits one valid IPlugin plus a second caller-shaped type with a stable metadata name.
    /// Raw metadata lets tests retain the configured type name while changing visibility,
    /// abstractness, generic arity, or static/interface shape in ways C# source cannot express.
    /// </summary>
    internal static byte[] CreateMixedPluginImage(
        TestPluginTypeShape secondaryShape,
        bool secondaryImplementsPlugin,
        string? attributeName = null,
        byte[]? attributeToken = null,
        bool primaryImplementsPlugin = true)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(
            generation: 0,
            metadata.GetOrAddString("Contoso.RuntimePlugins.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default,
            default);
        metadata.AddAssembly(
            metadata.GetOrAddString("Contoso.RuntimePlugins"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None);

        var mscorlib = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 }),
            (AssemblyFlags)0,
            default);
        var sdk = metadata.AddAssemblyReference(
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            new Version(9, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0x31, 0xbf, 0x38, 0x56, 0xad, 0x36, 0x4e, 0x35 }),
            (AssemblyFlags)0,
            default);
        var objectType = metadata.AddTypeReference(
            mscorlib,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("Object"));
        var pluginInterface = metadata.AddTypeReference(
            sdk,
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            metadata.GetOrAddString("IPlugin"));

        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        var validPlugin = metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("Contoso.Plugins"),
            metadata.GetOrAddString("ValidPlugin"),
            objectType,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        if (primaryImplementsPlugin)
            metadata.AddInterfaceImplementation(validPlugin, pluginInterface);

        var valueType = metadata.AddTypeReference(
            mscorlib,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("ValueType"));

        var secondaryAttributes = secondaryShape switch
        {
            TestPluginTypeShape.Private => TypeAttributes.NotPublic | TypeAttributes.Class,
            TestPluginTypeShape.Abstract =>
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract,
            TestPluginTypeShape.Interface =>
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
            TestPluginTypeShape.Static =>
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed,
            TestPluginTypeShape.ValueType =>
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
            _ => TypeAttributes.Public | TypeAttributes.Class
        } | TypeAttributes.BeforeFieldInit;
        var secondary = metadata.AddTypeDefinition(
            secondaryAttributes,
            metadata.GetOrAddString("Contoso.Plugins"),
            metadata.GetOrAddString("ConfiguredPlugin"),
            secondaryShape switch
            {
                TestPluginTypeShape.Interface => default,
                TestPluginTypeShape.ValueType => valueType,
                _ => objectType
            },
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(2));
        if (secondaryImplementsPlugin)
            metadata.AddInterfaceImplementation(secondary, pluginInterface);
        if (secondaryShape == TestPluginTypeShape.OpenGeneric)
        {
            metadata.AddGenericParameter(
                secondary,
                GenericParameterAttributes.None,
                metadata.GetOrAddString("T"),
                index: 0);
        }

        AddInstanceConstructor(metadata, MethodAttributes.Public);
        if (secondaryShape is not (TestPluginTypeShape.Interface or TestPluginTypeShape.Static))
        {
            var constructorAccess = secondaryShape == TestPluginTypeShape.PrivateConstructor
                ? MethodAttributes.Private
                : MethodAttributes.Public;
            AddInstanceConstructor(
                metadata,
                constructorAccess,
                hasUnsupportedIntParameter: secondaryShape == TestPluginTypeShape.UnsupportedConstructor);
        }

        if (attributeName != null)
        {
            var ppdsPlugins = metadata.AddAssemblyReference(
                metadata.GetOrAddString("PPDS.Plugins"),
                new Version(3, 0, 0, 0),
                default,
                metadata.GetOrAddBlob(attributeToken ?? new byte[] { 0x0b, 0x08, 0x09, 0xfa, 0xff, 0x13, 0x57, 0x78 }),
                (AssemblyFlags)0,
                default);
            var attributeType = metadata.AddTypeReference(
                ppdsPlugins,
                metadata.GetOrAddString("PPDS.Plugins"),
                metadata.GetOrAddString(attributeName));
            var constructor = metadata.AddMemberReference(
                attributeType,
                metadata.GetOrAddString(".ctor"),
                metadata.GetOrAddBlob(new byte[] { 0x20, 0x00, 0x01 }));
            metadata.AddCustomAttribute(
                secondary,
                constructor,
                metadata.GetOrAddBlob(new byte[] { 0x01, 0x00, 0x00, 0x00 }));
        }

        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(
                imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();
    }

    /// <summary>
    /// Emits a valid runtime IPlugin with one official top-level PPDS registration attribute and
    /// a subordinate attribute whose TypeRef is deliberately scoped to a forwarding shim. The CLR
    /// can resolve the forwarded type to PPDS.Plugins, but raw registration trust must reject the
    /// non-official AssemblyRef rather than serialize the subordinate metadata.
    /// </summary>
    internal static byte[] CreatePluginWithForwardedSubordinateAttribute(
        string forwarderAssemblyName,
        bool customApiParameter)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(
            generation: 0,
            metadata.GetOrAddString("Contoso.ForwardedSubordinate.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default,
            default);
        metadata.AddAssembly(
            metadata.GetOrAddString("Contoso.ForwardedSubordinate"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None);

        var mscorlib = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 }),
            (AssemblyFlags)0,
            default);
        var sdk = metadata.AddAssemblyReference(
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            new Version(9, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0x31, 0xbf, 0x38, 0x56, 0xad, 0x36, 0x4e, 0x35 }),
            (AssemblyFlags)0,
            default);
        var ppdsPlugins = metadata.AddAssemblyReference(
            metadata.GetOrAddString("PPDS.Plugins"),
            new Version(3, 0, 0, 0),
            default,
            metadata.GetOrAddBlob(new byte[] { 0x0b, 0x08, 0x09, 0xfa, 0xff, 0x13, 0x57, 0x78 }),
            (AssemblyFlags)0,
            default);
        var forwarder = metadata.AddAssemblyReference(
            metadata.GetOrAddString(forwarderAssemblyName),
            new Version(0, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            default);
        var objectType = metadata.AddTypeReference(
            mscorlib,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("Object"));
        var pluginInterface = metadata.AddTypeReference(
            sdk,
            metadata.GetOrAddString("Microsoft.Xrm.Sdk"),
            metadata.GetOrAddString("IPlugin"));
        var topLevelAttribute = metadata.AddTypeReference(
            ppdsPlugins,
            metadata.GetOrAddString("PPDS.Plugins"),
            metadata.GetOrAddString(customApiParameter ? "CustomApiAttribute" : "PluginStepAttribute"));
        var subordinateAttribute = metadata.AddTypeReference(
            forwarder,
            metadata.GetOrAddString("PPDS.Plugins"),
            metadata.GetOrAddString(
                customApiParameter ? "CustomApiParameterAttribute" : "PluginImageAttribute"));

        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        var plugin = metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            metadata.GetOrAddString("Contoso"),
            metadata.GetOrAddString("ForwardedSubordinatePlugin"),
            objectType,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddInterfaceImplementation(plugin, pluginInterface);
        AddInstanceConstructor(metadata, MethodAttributes.Public);

        var constructorSignature = metadata.GetOrAddBlob(new byte[] { 0x20, 0x00, 0x01 });
        var topLevelConstructor = metadata.AddMemberReference(
            topLevelAttribute,
            metadata.GetOrAddString(".ctor"),
            constructorSignature);
        var subordinateConstructor = metadata.AddMemberReference(
            subordinateAttribute,
            metadata.GetOrAddString(".ctor"),
            constructorSignature);
        var emptyAttributeValue = metadata.GetOrAddBlob(new byte[] { 0x01, 0x00, 0x00, 0x00 });
        metadata.AddCustomAttribute(plugin, topLevelConstructor, emptyAttributeValue);
        metadata.AddCustomAttribute(plugin, subordinateConstructor, emptyAttributeValue);

        var pe = new ManagedPEBuilder(
            new PEHeaderBuilder(
                imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        return image.ToArray();
    }

    private static void AddInstanceConstructor(
        MetadataBuilder metadata,
        MethodAttributes access,
        bool hasUnsupportedIntParameter = false)
    {
        var signature = hasUnsupportedIntParameter
            ? new byte[] { 0x20, 0x01, 0x01, 0x08 }
            : new byte[] { 0x20, 0x00, 0x01 };
        metadata.AddMethodDefinition(
            access | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.Runtime,
            metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(signature),
            bodyOffset: 0,
            MetadataTokens.ParameterHandle(1));
    }
}
