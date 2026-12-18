using System.Reflection;

namespace SharpThon.LSP;

internal sealed record DotNetCompletionEntry(string Name, string FullName, bool IsNamespace, string Detail);
internal sealed record DotNetMemberEntry(string Name, string Signature, bool IsMethod, bool IsStatic, string Detail);

/// <summary>
/// A lazy reflection index over the .NET reference/runtime assemblies available
/// to the language server. It is built only when namespace/member completion is requested.
/// </summary>
internal static class DotNetMetadataIndex
{
    private static readonly Lazy<IndexData> Data = new(
        BuildIndex,
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<DotNetCompletionEntry> GetChildren(
        string parentNamespace,
        bool namespaces = true,
        bool types = true)
    {
        var index = Data.Value;
        var parent = parentNamespace.Trim('.');
        var prefix = parent.Length == 0 ? string.Empty : parent + ".";
        var entries = new Dictionary<string, DotNetCompletionEntry>(StringComparer.OrdinalIgnoreCase);

        if (namespaces)
        {
            foreach (var fullName in index.Namespaces)
            {
                if (!fullName.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                var remainder = fullName[prefix.Length..];
                var dot = remainder.IndexOf('.');
                if (dot >= 0)
                    remainder = remainder[..dot];
                if (remainder.Length == 0)
                    continue;

                entries.TryAdd("N:" + remainder, new DotNetCompletionEntry(
                    remainder, prefix + remainder, true, ".NET namespace"));
            }
        }

        if (types)
        {
            foreach (var type in index.TypesByNamespace.TryGetValue(parent, out var matchingTypes)
                         ? matchingTypes
                         : Array.Empty<Type>())
            {
                var name = DisplayName(type);
                entries.TryAdd("T:" + name, new DotNetCompletionEntry(
                    name,
                    type.FullName ?? (prefix + name),
                    false,
                    $"{GetTypeKind(type)} · {type.Assembly.GetName().Name}"));
            }
        }

        return entries.Values
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(400)
            .ToArray();
    }

    public static Type? ResolveType(string name, IEnumerable<string> importedNamespaces)
    {
        var index = Data.Value;
        var normalized = name.Trim();
        if (normalized.Length == 0)
            return null;

        if (index.TypesByFullName.TryGetValue(normalized, out var exact))
            return exact;

        foreach (var importedNamespace in importedNamespaces)
        {
            var candidate = importedNamespace.Length == 0
                ? normalized
                : importedNamespace + "." + normalized;
            if (index.TypesByFullName.TryGetValue(candidate, out var imported))
                return imported;
        }

        if (index.TypesBySimpleName.TryGetValue(normalized, out var sameName))
        {
            if (sameName.Count == 1)
                return sameName[0];

            return sameName.FirstOrDefault(type =>
                       type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
                   ?? sameName[0];
        }

        return null;
    }

    public static IReadOnlyList<DotNetMemberEntry> GetMembers(Type type, bool staticOnly = false)
    {
        var flags = BindingFlags.Public |
                    (staticOnly ? BindingFlags.Static : BindingFlags.Static | BindingFlags.Instance);
        var results = new Dictionary<string, DotNetMemberEntry>(StringComparer.Ordinal);

        foreach (var method in type.GetMethods(flags)
                     .Where(method => !method.IsSpecialName && !method.ContainsGenericParameters)
                     .OrderBy(method => method.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (method.DeclaringType == typeof(object))
                continue;

            var parameters = string.Join(", ", method.GetParameters().Select(parameter =>
                $"{FormatType(parameter.ParameterType)} {parameter.Name}" +
                (parameter.IsOptional ? " = ..." : string.Empty)));
            var signature = $"{FormatType(method.ReturnType)} {method.Name}({parameters})";
            results.TryAdd("M:" + method.Name, new DotNetMemberEntry(
                method.Name, signature, true, method.IsStatic,
                method.DeclaringType?.FullName ?? type.FullName ?? type.Name));
        }

        foreach (var property in type.GetProperties(flags)
                     .Where(property => property.GetIndexParameters().Length == 0)
                     .OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase))
        {
            var accessor = property.GetMethod ?? property.SetMethod;
            if (accessor is null || (staticOnly && !accessor.IsStatic))
                continue;

            results.TryAdd("P:" + property.Name, new DotNetMemberEntry(
                property.Name, $"{FormatType(property.PropertyType)} {property.Name}",
                false, accessor.IsStatic,
                property.DeclaringType?.FullName ?? type.FullName ?? type.Name));
        }

        foreach (var field in type.GetFields(flags)
                     .OrderBy(field => field.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (staticOnly && !field.IsStatic)
                continue;

            results.TryAdd("F:" + field.Name, new DotNetMemberEntry(
                field.Name, $"{FormatType(field.FieldType)} {field.Name}",
                false, field.IsStatic,
                field.DeclaringType?.FullName ?? type.FullName ?? type.Name));
        }

        return results.Values
            .OrderBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<DotNetMemberEntry> GetMethodOverloads(
        Type type,
        string methodName,
        bool staticOnly = false)
    {
        var flags = BindingFlags.Public |
                    (staticOnly ? BindingFlags.Static : BindingFlags.Static | BindingFlags.Instance);
        return type.GetMethods(flags)
            .Where(method =>
                method.Name == methodName &&
                !method.IsSpecialName &&
                !method.ContainsGenericParameters &&
                method.DeclaringType != typeof(object))
            .Select(method =>
            {
                var parameters = string.Join(", ", method.GetParameters().Select(parameter =>
                    FormatType(parameter.ParameterType) + " " + parameter.Name +
                    (parameter.IsOptional ? " = ..." : string.Empty)));
                return new DotNetMemberEntry(
                    method.Name,
                    FormatType(method.ReturnType) + " " + method.Name + "(" + parameters + ")",
                    true,
                    method.IsStatic,
                    method.DeclaringType?.FullName ?? type.FullName ?? type.Name);
            })
            .OrderBy(item => item.Signature, StringComparer.Ordinal)
            .ToArray();
    }

    public static string FormatType(Type type)
    {
        if (type.IsByRef)
            return FormatType(type.GetElementType()!) + "&";
        if (type.IsArray)
            return FormatType(type.GetElementType()!) + "[]";
        if (type.IsGenericParameter)
            return type.Name;

        if (type.IsGenericType)
        {
            var name = type.Name;
            var tick = name.IndexOf((char)96);
            if (tick >= 0)
                name = name[..tick];
            return name + "<" + string.Join(", ", type.GetGenericArguments().Select(FormatType)) + ">";
        }

        return type.FullName switch
        {
            "System.Void" => "void",
            "System.Boolean" => "bool",
            "System.Byte" => "byte",
            "System.SByte" => "sbyte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            "System.String" => "string",
            "System.Char" => "char",
            "System.Object" => "object",
            _ => type.Name
        };
    }

    private static IndexData BuildIndex()
    {
        var assemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                assemblies[assembly.Location] = assembly;
        }

        // Also include package assemblies copied beside the language server.
        // This makes using completion aware of extension/plugin dependencies,
        // not only the shared framework reference assemblies.
        try
        {
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
            {
                if (assemblies.ContainsKey(path))
                    continue;

                try
                {
                    assemblies[path] = Assembly.LoadFrom(path);
                }
                catch (Exception exception) when (
                    exception is BadImageFormatException or
                    FileLoadException or
                    FileNotFoundException or
                    UnauthorizedAccessException)
                {
                    // Ignore non-managed or optional assemblies.
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Assembly indexing remains available for the runtime assemblies.
        }

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trustedAssemblies)
        {
            foreach (var path in trustedAssemblies.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(path) || assemblies.ContainsKey(path))
                    continue;

                try
                {
                    assemblies[path] = Assembly.LoadFrom(path);
                }
                catch (Exception exception) when (
                    exception is BadImageFormatException or
                    FileLoadException or
                    FileNotFoundException or
                    UnauthorizedAccessException)
                {
                    // One optional runtime assembly must not disable completion.
                }
            }
        }

        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var typesByNamespace = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
        var typesByFullName = new Dictionary<string, Type>(StringComparer.Ordinal);
        var typesBySimpleName = new Dictionary<string, List<Type>>(StringComparer.Ordinal);

        foreach (var assembly in assemblies.Values)
        foreach (var type in GetExportedTypes(assembly))
        {
            if (type.IsNested || string.IsNullOrEmpty(type.Namespace) ||
                string.IsNullOrEmpty(type.FullName))
                continue;

            AddNamespaceAndParents(namespaces, type.Namespace);

            if (!typesByNamespace.TryGetValue(type.Namespace, out var namespaceTypes))
            {
                namespaceTypes = new List<Type>();
                typesByNamespace[type.Namespace] = namespaceTypes;
            }

            namespaceTypes.Add(type);
            typesByFullName.TryAdd(type.FullName, type);
            AddSimpleType(typesBySimpleName, type.Name, type);
            AddSimpleType(typesBySimpleName, DisplayName(type), type);
        }

        return new IndexData(
            namespaces,
            typesByNamespace.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.OrderBy(type => type.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                StringComparer.Ordinal),
            typesByFullName,
            typesBySimpleName);
    }

    private static void AddSimpleType(Dictionary<string, List<Type>> map, string name, Type type)
    {
        if (!map.TryGetValue(name, out var values))
        {
            values = new List<Type>();
            map[name] = values;
        }

        if (!values.Contains(type))
            values.Add(type);
    }

    private static IEnumerable<Type> GetExportedTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.OfType<Type>()
                .Where(type => type.IsPublic || type.IsNestedPublic)
                .ToArray();
        }
        catch (Exception exception) when (
            exception is NotSupportedException or FileNotFoundException or FileLoadException)
        {
            return Array.Empty<Type>();
        }
    }

    private static void AddNamespaceAndParents(HashSet<string> namespaces, string value)
    {
        var current = value;
        while (current.Length > 0)
        {
            namespaces.Add(current);
            var dot = current.LastIndexOf('.');
            if (dot < 0)
                break;
            current = current[..dot];
        }
    }

    private static string DisplayName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf((char)96);
        return tick < 0 ? name : name[..tick];
    }

    private static string GetTypeKind(Type type) =>
        type.IsInterface ? "interface"
        : type.IsEnum ? "enum"
        : type.IsValueType ? "struct"
        : "class";

    private sealed record IndexData(
        HashSet<string> Namespaces,
        Dictionary<string, Type[]> TypesByNamespace,
        Dictionary<string, Type> TypesByFullName,
        Dictionary<string, List<Type>> TypesBySimpleName);
}
