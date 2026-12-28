using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using PPDS.DocsGen.Common;

namespace PPDS.DocsGen.Cli;

/// <summary>
/// Reflects over a built CLI assembly to produce markdown reference docs for
/// its <c>System.CommandLine</c> command tree. The tree comes from the CLI's own
/// <c>Program.CreateRootCommand</c>, and every visible command in it is covered
/// at the path under which the CLI accepts it.
/// </summary>
/// <remarks>
/// Unlike <c>mcp-reflect</c>, this generator uses a full
/// <see cref="AssemblyLoadContext"/> rather than <see cref="MetadataLoadContext"/>
/// because System.CommandLine Command descriptions live on the runtime
/// instance — they are set either in the 2-arg constructor or via an object
/// initializer, so obtaining them requires invoking the factory method. The
/// factory contract is "construct and return a Command; no side effects," and
/// all target code in this repository adheres to it. Access to the resulting
/// Command tree is done via <see cref="PropertyInfo.GetValue"/> rather than
/// typed casts, so the generator is agnostic to which
/// <c>System.CommandLine</c> version the target assembly bound against.
/// </remarks>
public sealed class CliReferenceGenerator : IReferenceGenerator
{
    internal const string ToolName = "cli-reflect";

    private const string CommandTypeFullName = "System.CommandLine.Command";
    private const string RootTypeName = "Program";
    private const string RootFactoryName = "CreateRootCommand";

    public Task<GenerationResult> GenerateAsync(GenerationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!File.Exists(input.SourceAssemblyPath))
        {
            throw new FileNotFoundException(
                $"Source assembly not found: {input.SourceAssemblyPath}",
                input.SourceAssemblyPath);
        }

        var diagnostics = new List<string>();
        var root = LoadRootCommand(input.SourceAssemblyPath, diagnostics);
        var files = new List<GeneratedFile>();
        if (root is not null)
        {
            var topLevel = VisibleSubcommands(root);
            var names = topLevel.Select(c => GetString(c, "Name")).ToHashSet(StringComparer.Ordinal);
            foreach (var command in topLevel.Where(c => !IsAliasOfSibling(c, names)))
            {
                AddPages(BuildCommandRecord([], command), files);
            }
        }

        return Task.FromResult(new GenerationResult(files, diagnostics));
    }

    /// <summary>
    /// Adds the pages of a command and of everything below it. A group gets an <c>_index.md</c>. A command that runs by
    /// itself, and every command below a group, gets a page. The page of a command that has subcommands lies in their
    /// folder under the folder's own name, which the site shows as the page of that folder.
    /// </summary>
    private static void AddPages(DiscoveredCommand command, List<GeneratedFile> files)
    {
        var folder = string.Join('/', command.Path);
        var isGroup = command.Path.Count == 1 && command.Subcommands.Count > 0;

        foreach (var subcommand in command.Subcommands)
        {
            AddPages(subcommand, files);
        }

        if (isGroup)
        {
            files.Add(new GeneratedFile($"{folder}/_index.md", MarkdownRenderer.RenderGroupIndex(command)));
        }

        if (!isGroup || command.Runs)
        {
            var page = command.Subcommands.Count > 0 ? $"{folder}/{command.Name}.md" : $"{folder}.md";
            files.Add(new GeneratedFile(page, MarkdownRenderer.RenderCommand(command)));
        }
    }

    /// <summary>
    /// Builds the command tree with the CLI's own <c>Program.CreateRootCommand</c>, so that every command has the path
    /// under which the CLI accepts it.
    /// </summary>
    private static object? LoadRootCommand(string assemblyPath, List<string> diagnostics)
    {
        var loader = new FactoryLoadContext(assemblyPath);
        Type[] types;
        try
        {
            types = loader.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath)).GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
            foreach (var loaderEx in ex.LoaderExceptions)
            {
                if (loaderEx is not null) diagnostics.Add($"load: {loaderEx.Message}");
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add($"load: {ex.Message}");
            return null;
        }

        var factory = types
            .Where(t => t.Name == RootTypeName)
            .Select(t => t.GetMethod(
                RootFactoryName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: [typeof(bool)],
                modifiers: null))
            .FirstOrDefault(m => m is not null && IsCommandType(m.ReturnType));
        if (factory is null)
        {
            diagnostics.Add($"load: no {RootTypeName}.{RootFactoryName}(bool) that returns a command");
            return null;
        }

        try
        {
            // false: without the commands that are only for work on PPDS itself.
            return factory.Invoke(null, [false]);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"factory {factory.DeclaringType!.FullName}.{RootFactoryName} threw: {ex.InnerException?.Message ?? ex.Message}");
            return null;
        }
    }

    private static List<object> VisibleSubcommands(object command) =>
        EnumerateChildren(command, "Subcommands")
            .Where(c => !IsHidden(c))
            .OrderBy(c => GetString(c, "Name") ?? string.Empty, StringComparer.Ordinal)
            .ToList();

    /// <summary>Whether a command only repeats another one next to it, as <c>org</c> repeats <c>env</c>.</summary>
    private static bool IsAliasOfSibling(object command, IReadOnlySet<string?> siblings)
    {
        var match = Regex.Match(GetString(command, "Description") ?? string.Empty, @"\(alias for '([^']+)'\)$");
        return match.Success && siblings.Contains(match.Groups[1].Value);
    }

    private static DiscoveredCommand BuildCommandRecord(IReadOnlyList<string> parentPath, object command)
    {
        var name = GetString(command, "Name") ?? string.Empty;
        var description = GetString(command, "Description") ?? string.Empty;

        var arguments = new List<CommandArgument>();
        foreach (var arg in EnumerateChildren(command, "Arguments"))
        {
            if (IsHidden(arg)) continue;
            arguments.Add(new CommandArgument(
                Name: GetString(arg, "Name") ?? string.Empty,
                Required: MinimumValues(arg) > 0 && !HasDefaultValueFactory(arg),
                Repeats: MaximumValues(arg) > 1,
                Description: GetString(arg, "Description") ?? string.Empty,
                TypeDisplay: DescribeValueType(arg.GetType(), openGenericBase: "Argument")));
        }

        // Options are sorted alphabetically by long name per AC-15 so that
        // generated markdown does not depend on source-declaration order or
        // System.CommandLine's enumeration order. Arguments remain in
        // declaration order — their position is semantic for invocation.
        var options = new List<CommandOption>();
        foreach (var opt in EnumerateChildren(command, "Options")
            .Where(o => !IsHidden(o))
            .OrderBy(o => GetString(o, "Name") ?? string.Empty, StringComparer.Ordinal))
        {
            var (longName, shortName) = SplitOptionAliases(opt);
            options.Add(new CommandOption(
                LongName: longName,
                ShortName: shortName,
                TypeDisplay: DescribeValueType(opt.GetType(), openGenericBase: "Option"),
                DefaultValue: ReadDefaultValue(opt),
                Description: GetString(opt, "Description") ?? string.Empty));
        }

        IReadOnlyList<string> path = [.. parentPath, name];
        return new DiscoveredCommand(
            Path: path,
            Description: description,
            Runs: command.GetType().GetProperty("Action")?.GetValue(command) is not null,
            Arguments: arguments,
            Options: options,
            Subcommands: VisibleSubcommands(command).Select(c => BuildCommandRecord(path, c)).ToList());
    }

    private static (string LongName, string? ShortName) SplitOptionAliases(object option)
    {
        var name = GetString(option, "Name") ?? string.Empty;
        var aliases = EnumerateStringCollection(option, "Aliases").ToList();

        // By System.CommandLine convention, Name is the long form ("--foo").
        // Aliases contains short forms like "-f". Pick the first alias that
        // looks like a short form (single-dash), for stability.
        string? shortName = aliases
            .Where(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal))
            .OrderBy(a => a, StringComparer.Ordinal)
            .FirstOrDefault();

        return (name, shortName);
    }

    private static string ReadDefaultValue(object option)
    {
        // Only surface explicit constant defaults (from a DefaultValue property,
        // when the option type exposes one). DefaultValueFactory-based defaults
        // are intentionally rendered as empty — the factory requires a parse
        // context to invoke, and the (factory) placeholder leaks an
        // implementation detail into user-facing reference docs. Most PPDS
        // options surface their defaults in the Description prose.
        var defaultValueProp = option.GetType().GetProperty("DefaultValue");
        if (defaultValueProp is not null)
        {
            var raw = defaultValueProp.GetValue(option);
            return FormatDefault(raw);
        }

        return string.Empty;
    }

    private static string FormatDefault(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static bool IsCommandType(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName == CommandTypeFullName) return true;
        }
        return false;
    }

    private static bool IsHidden(object obj)
    {
        var prop = obj.GetType().GetProperty("Hidden", BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(obj) is bool b && b;
    }

    private static string? GetString(object obj, string propName)
    {
        var prop = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(obj) as string;
    }

    private static bool HasDefaultValueFactory(object obj)
    {
        var prop = obj.GetType().GetProperty("DefaultValueFactory", BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(obj) is not null;
    }

    private static int MinimumValues(object argument) => ReadArity(argument, "MinimumNumberOfValues");

    private static int MaximumValues(object argument) => ReadArity(argument, "MaximumNumberOfValues");

    private static int ReadArity(object argument, string bound)
    {
        var arity = argument.GetType().GetProperty("Arity", BindingFlags.Public | BindingFlags.Instance)?.GetValue(argument);
        return arity?.GetType().GetProperty(bound)?.GetValue(arity) is int value ? value : 1;
    }

    private static IEnumerable<object> EnumerateChildren(object owner, string propName)
    {
        var prop = owner.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        if (prop?.GetValue(owner) is not IEnumerable items) yield break;
        foreach (var item in items)
        {
            if (item is not null) yield return item;
        }
    }

    private static IEnumerable<string> EnumerateStringCollection(object owner, string propName)
    {
        foreach (var item in EnumerateChildren(owner, propName))
        {
            if (item is string s) yield return s;
        }
    }

    /// <summary>
    /// Renders <c>Option&lt;T&gt;</c> as the short form of <c>T</c>, falling
    /// back to a neutral token if the type is non-generic.
    /// </summary>
    private static string DescribeValueType(Type symbolType, string openGenericBase)
    {
        // Walk up until we find the generic Option`1 / Argument`1 form.
        for (var current = symbolType; current is not null; current = current.BaseType)
        {
            if (!current.IsGenericType) continue;
            var def = current.GetGenericTypeDefinition();
            if (def.Name != openGenericBase + "`1") continue;
            var arg = current.GenericTypeArguments[0];
            return TypeDisplay(arg);
        }

        return openGenericBase.ToLowerInvariant();
    }

    private static string TypeDisplay(Type t)
    {
        if (t.IsGenericType && t.Name == "Nullable`1" && t.GenericTypeArguments.Length == 1)
        {
            return TypeDisplay(t.GenericTypeArguments[0]) + "?";
        }

        if (t.IsGenericType)
        {
            var defName = t.Name;
            var tick = defName.IndexOf('`');
            var baseName = tick >= 0 ? defName[..tick] : defName;
            var args = string.Join(", ", t.GenericTypeArguments.Select(TypeDisplay));
            return $"{baseName}<{args}>";
        }

        return t.FullName switch
        {
            "System.String" => "string",
            "System.Int32" => "int",
            "System.Int64" => "long",
            "System.Boolean" => "bool",
            "System.Double" => "double",
            "System.Single" => "float",
            "System.Decimal" => "decimal",
            "System.Object" => "object",
            _ => t.Name,
        };
    }

    private sealed class FactoryLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _targetDir;

        public FactoryLoadContext(string targetAssemblyPath)
            : base(isCollectible: false)
        {
            var full = Path.GetFullPath(targetAssemblyPath);
            _resolver = new AssemblyDependencyResolver(full);
            _targetDir = Path.GetDirectoryName(full)!;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Prefer dependency manifest (.deps.json) resolution first.
            var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            if (resolved is not null && File.Exists(resolved))
                return LoadFromAssemblyPath(resolved);

            // Fallback: scan the target directory for a matching file.
            var candidate = Path.Combine(_targetDir, assemblyName.Name + ".dll");
            if (File.Exists(candidate))
                return LoadFromAssemblyPath(candidate);

            // Delegate to the default context for BCL / runtime assemblies.
            return null;
        }
    }

    /// <param name="Path">The names that lead to the command, without <c>ppds</c>.</param>
    /// <param name="Runs">Whether the command does something without a subcommand.</param>
    internal sealed record DiscoveredCommand(
        IReadOnlyList<string> Path,
        string Description,
        bool Runs,
        IReadOnlyList<CommandArgument> Arguments,
        IReadOnlyList<CommandOption> Options,
        IReadOnlyList<DiscoveredCommand> Subcommands)
    {
        public string Name => Path[^1];
    }

    internal sealed record CommandArgument(string Name, bool Required, bool Repeats, string Description, string TypeDisplay);

    internal sealed record CommandOption(string LongName, string? ShortName, string TypeDisplay, string DefaultValue, string Description);
}
