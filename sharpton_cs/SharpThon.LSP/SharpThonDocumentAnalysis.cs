using System.Text.RegularExpressions;
using Microsoft.VisualStudio.LanguageServer.Protocol;
using Sharpton.Core;
using LspPosition = Microsoft.VisualStudio.LanguageServer.Protocol.Position;
using LspRange = Microsoft.VisualStudio.LanguageServer.Protocol.Range;

namespace SharpThon.LSP;

/// <summary>
/// Source-preserving, document-local semantic index used by language features.
/// </summary>
internal sealed class SharpThonDocumentAnalysis
{
    private static readonly Regex FunctionDeclaration = new(
        @"^\s*(?:(?:public|private|protected|static|async)\s+)*def\s+(?<name>[A-Za-z_]\w*)\s*\(");
    private static readonly Regex TypeDeclaration = new(
        @"^\s*(?:(?:public|private|protected|static)\s+)*(?<kind>class|interface)\s+(?<name>[A-Za-z_]\w*)");
    private static readonly Regex VariableDeclaration = new(
        @"^\s*(?<name>[A-Za-z_]\w*)\s*(?::\s*(?<type>[^=]+?))?\s*=(?!=|>)");
    private static readonly Regex ParameterDeclaration = new(
        @"^\s*(?<name>[A-Za-z_]\w*)\s*(?::\s*(?<type>[^=]+?))?\s*(?:=\s*(?<default>.*))?$");

    private static readonly string[] Keywords =
    {
        "as", "async", "await", "break", "case", "catch", "class", "continue",
        "def", "elif", "else", "except", "finally", "for", "from", "go", "if",
        "import", "in", "interface", "is", "new", "not", "or", "and", "pass",
        "raise", "require", "return", "try", "while", "with", "yield"
    };

    private static readonly string[] BuiltinTypes =
    {
        "Any", "any", "bool", "byte", "char", "decimal", "dict", "double",
        "dynamic", "float", "int", "list", "long", "object", "set", "short",
        "str", "string", "tuple", "uint", "ulong", "void", "None"
    };

    private static readonly IReadOnlyDictionary<string, BuiltinFunction> Builtins =
        new Dictionary<string, BuiltinFunction>(StringComparer.Ordinal)
        {
            ["Write"] = new("Write(value)", "void", "Writes a value to the console."),
            ["len"] = new("len(value)", "int", "Returns the length of a collection or string."),
            ["type"] = new("type(value)", "str", "Returns the SharpThon type name of a value."),
            ["str"] = new("str(value)", "str", "Converts a value to a string."),
            ["Int"] = new("Int(value)", "int", "Converts a value to an integer."),
            ["Float"] = new("Float(value)", "float", "Converts a value to a floating-point number."),
            ["Bool"] = new("Bool(value)", "bool", "Converts a value to a boolean."),
            ["range"] = new("range(stop) / range(start, stop[, step])", "list[int]", "Creates a sequence of integers."),
            ["enumerate"] = new("enumerate(iterable[, start])", "list[tuple]", "Returns indexed items."),
            ["zip"] = new("zip(iterables)", "list[tuple]", "Combines items from multiple iterables."),
            ["sorted"] = new("sorted(iterable[, reverse])", "list", "Returns a sorted list."),
            ["reversed"] = new("reversed(iterable)", "list", "Returns items in reverse order."),
            ["min"] = new("min(values) / min(a, b, ...)", "dynamic", "Returns the smallest value."),
            ["max"] = new("max(values) / max(a, b, ...)", "dynamic", "Returns the largest value."),
            ["sum"] = new("sum(values[, start])", "dynamic", "Returns the sum of numeric values."),
            ["any"] = new("any(values)", "bool", "Returns true when at least one item is truthy."),
            ["all"] = new("all(values)", "bool", "Returns true when every item is truthy."),
            ["map"] = new("map(function, iterables)", "list", "Applies a function to iterable items."),
            ["filter"] = new("filter(function, iterable)", "list", "Filters an iterable."),
            ["list"] = new("list([iterable])", "list", "Creates a list."),
            ["dict"] = new("dict([iterable])", "dict", "Creates a dictionary."),
            ["set"] = new("set([iterable])", "set", "Creates a set."),
            ["tuple"] = new("tuple([iterable])", "tuple", "Creates a tuple.")
        };

    private readonly string source;
    private readonly string masked;
    private readonly Uri uri;
    private readonly List<SharpThonSymbol> symbols = new();

    public SharpThonDocumentAnalysis(string text, Uri documentUri)
    {
        source = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        uri = documentUri;
        masked = MaskCommentsAndStrings(source);
        IndexDeclarations();
    }

    public CompletionItem[] GetCompletions(LspPosition position)
    {
        var offset = GetOffset(position);
        var lineStartIndex = offset == 0 ? -1 : masked.LastIndexOf('\n', offset - 1);
        var lineStart = lineStartIndex < 0 ? 0 : lineStartIndex + 1;
        var prefixStart = offset;

        while (prefixStart > lineStart && IsIdentifierCharacter(masked[prefixStart - 1]))
            prefixStart--;

        var prefix = source[prefixStart..offset];
        var beforeCursor = source[lineStart..offset];
        var items = new Dictionary<string, CompletionItem>(StringComparer.Ordinal);

        void Add(string name, CompletionItemKind kind, string detail, string? insertText = null)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.TryAdd(name, new CompletionItem
                {
                    Label = name,
                    Kind = kind,
                    Detail = detail,
                    InsertText = insertText ?? name,
                    SortText = name
                });
        }

        // require accepts a comma-separated list and optional aliases.
        if (TryGetRequireCompletionContext(beforeCursor, out var requiredNames, out var aliasPosition))
        {
            if (!aliasPosition)
            {
                foreach (var library in SharpThonLibraries.Order)
                {
                    if (!requiredNames.Contains(library, StringComparer.OrdinalIgnoreCase))
                        Add(library, CompletionItemKind.Module, "Built-in SharpThon compatibility library");
                }
            }

            return OrderCompletions(items);
        }

        // from module import name completion is based on the module's actual exports.
        var fromImport = Regex.Match(
            beforeCursor,
            @"^\s*from\s+(?<module>""[^""]+""|'[^']+'|[A-Za-z0-9_./\\-]+)\s+import\s+(?<names>.*)$");
        if (fromImport.Success)
        {
            foreach (var exported in GetModuleExports(fromImport.Groups["module"].Value))
                Add(exported.Name, exported.Kind, exported.Detail);
            return OrderCompletions(items);
        }

        // import/from module path completion is file-system aware.
        var importContext = Regex.Match(
            beforeCursor,
            @"^\s*(?:import|from)\s+(?<items>.*)$");
        if (importContext.Success)
        {
            var partial = importContext.Groups["items"].Value;
            var lastComma = partial.LastIndexOf(',');
            if (lastComma >= 0)
                partial = partial[(lastComma + 1)..];

            partial = partial.Trim();
            if (partial.Contains(" as ", StringComparison.Ordinal))
                return Array.Empty<CompletionItem>();

            foreach (var candidate in GetImportCandidates(partial))
                Add(candidate, CompletionItemKind.Module, "Local SharpThon module/package");
            return OrderCompletions(items);
        }

        // Resolve real .NET namespaces and types for using, aliases and using static.
        if (TryGetUsingCompletions(beforeCursor, prefix, Add))
            return OrderCompletions(items);

        var memberAccess = Regex.Match(
            beforeCursor,
            @"(?<receiver>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\.(?<member>[A-Za-z_]\w*)?$");
        if (memberAccess.Success)
        {
            var receiver = memberAccess.Groups["receiver"].Value;
            var memberPrefix = memberAccess.Groups["member"].Value;
            var library = ResolveRequiredLibrary(receiver);

            if (library is not null)
            {
                foreach (var item in GetLibraryCompletions(library, receiver))
                {
                    if (item.Label.StartsWith(memberPrefix, StringComparison.OrdinalIgnoreCase))
                        items.TryAdd(item.Label, item);
                }
            }
            else
            {
                var dotNetType = ResolveDotNetType(receiver);
                if (dotNetType is not null)
                {
                    foreach (var member in DotNetMetadataIndex.GetMembers(dotNetType))
                    {
                        if (!member.Name.StartsWith(memberPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var kind = member.IsMethod
                            ? CompletionItemKind.Method
                            : CompletionItemKind.Property;
                        items.TryAdd(member.Name, new CompletionItem
                        {
                            Label = member.Name,
                            Kind = kind,
                            Detail = member.Signature,
                            InsertText = member.IsMethod ? member.Name + "()" : member.Name,
                            SortText = member.Name
                        });
                    }
                }
                else
                {
                    foreach (var child in DotNetMetadataIndex.GetChildren(receiver))
                    {
                        if (!child.Name.StartsWith(memberPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        items.TryAdd(child.Name, new CompletionItem
                        {
                            Label = child.Name,
                            Kind = child.IsNamespace ? CompletionItemKind.Module : CompletionItemKind.Class,
                            Detail = child.Detail,
                            SortText = child.Name
                        });
                    }
                }
            }

            return OrderCompletions(items);
        }

        var typeContext = Regex.IsMatch(masked[lineStart..prefixStart], @"(?::|->)\s*$");
        if (typeContext)
        {
            foreach (var type in BuiltinTypes)
                Add(type, CompletionItemKind.Class, "Built-in SharpThon type");

            foreach (var symbol in symbols.Where(item =>
                         item.Kind is SharpThonSymbolKind.Class or SharpThonSymbolKind.Interface))
                Add(symbol.Name, CompletionItemKind.Class, symbol.Signature);
        }
        else
        {
            foreach (var keyword in Keywords)
                Add(keyword, CompletionItemKind.Keyword, "SharpThon keyword");

            foreach (var builtin in Builtins)
                Add(builtin.Key, CompletionItemKind.Function, builtin.Value.Signature, builtin.Key + "()");

            foreach (var symbol in symbols)
            {
                var kind = symbol.Kind switch
                {
                    SharpThonSymbolKind.Function => CompletionItemKind.Function,
                    SharpThonSymbolKind.Class => CompletionItemKind.Class,
                    SharpThonSymbolKind.Interface => CompletionItemKind.Interface,
                    _ => CompletionItemKind.Variable
                };
                Add(symbol.Name, kind, symbol.Signature,
                    symbol.Kind == SharpThonSymbolKind.Function ? symbol.Name + "()" : symbol.Name);
            }

            // using static imports place the type's public static members in scope.
            foreach (var typeName in GetUsingStaticTypeNames())
            {
                var type = DotNetMetadataIndex.ResolveType(typeName, GetImportedNamespaces());
                if (type is null)
                    continue;

                foreach (var member in DotNetMetadataIndex.GetMembers(type, staticOnly: true))
                {
                    var kind = member.IsMethod ? CompletionItemKind.Method : CompletionItemKind.Property;
                    Add(member.Name, kind, member.Signature,
                        member.IsMethod ? member.Name + "()" : member.Name);
                }
            }
        }

        var annotation = CreateTypeAnnotationCompletion(lineStart, offset);
        if (annotation is not null)
            items[annotation.Label] = annotation;

        return OrderCompletions(items);
    }

    private bool TryGetRequireCompletionContext(
        string beforeCursor,
        out HashSet<string> requiredNames,
        out bool aliasPosition)
    {
        requiredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        aliasPosition = false;

        var match = Regex.Match(beforeCursor, @"^\s*require\s+(?<items>.*)$");
        if (!match.Success)
            return false;

        var items = match.Groups["items"].Value.Split(',');
        var current = items[^1].Trim();
        aliasPosition = Regex.IsMatch(current, @"\bas(?:\s+[A-Za-z_]\w*)?$");

        foreach (var item in items.Take(items.Length - 1))
        {
            var parsed = Regex.Match(
                item.Trim(),
                @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+[A-Za-z_]\w*)?$");
            if (parsed.Success)
                requiredNames.Add(parsed.Groups["name"].Value);
        }

        return true;
    }

    private bool TryGetUsingCompletions(
        string beforeCursor,
        string prefix,
        Action<string, CompletionItemKind, string, string?> add)
    {
        var match = Regex.Match(
            beforeCursor,
            @"^\s*(?:global\s+)?using\s+(?<static>static\s+)?(?:(?<alias>[A-Za-z_]\w*)\s*=\s*)?(?<target>[A-Za-z0-9_.]*)$");
        if (!match.Success)
            return false;

        var target = match.Groups["target"].Value;
        var isStatic = match.Groups["static"].Success;
        var dot = target.LastIndexOf('.');
        var parent = dot < 0 ? string.Empty : target[..dot];
        var candidatePrefix = dot < 0 ? target : target[(dot + 1)..];

        foreach (var child in DotNetMetadataIndex.GetChildren(
                     parent,
                     namespaces: !isStatic,
                     types: true))
        {
            if (!child.Name.StartsWith(candidatePrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            add(
                child.Name,
                child.IsNamespace ? CompletionItemKind.Module : CompletionItemKind.Class,
                child.Detail,
                child.Name);
        }

        return true;
    }

    private IEnumerable<string> GetImportCandidates(string partial)
    {
        if (!uri.IsFile)
            return Array.Empty<string>();

        try
        {
            var currentDirectory = Path.GetDirectoryName(uri.LocalPath);
            if (string.IsNullOrEmpty(currentDirectory) || !Directory.Exists(currentDirectory))
                return Array.Empty<string>();

            var raw = partial.Trim().Trim('"', '\'').Replace('\\', '/');
            var separator = raw.Contains('/') ? '/' : '.';
            var separatorIndex = raw.LastIndexOfAny(new[] { '/', '.' });
            var parent = separatorIndex >= 0 ? raw[..separatorIndex] : string.Empty;
            var leaf = separatorIndex >= 0 ? raw[(separatorIndex + 1)..] : raw;
            var relativeDirectory = parent.Replace('.', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            var targetDirectory = Path.GetFullPath(
                Path.Combine(currentDirectory, relativeDirectory));

            if (!Directory.Exists(targetDirectory))
                return Array.Empty<string>();

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(targetDirectory, "*.spy"))
            {
                if (Path.GetFullPath(file).Equals(
                        Path.GetFullPath(uri.LocalPath),
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith(leaf, StringComparison.OrdinalIgnoreCase))
                    continue;

                candidates.Add(parent.Length == 0 ? name : parent + separator + name);
            }

            foreach (var directory in Directory.EnumerateDirectories(targetDirectory))
            {
                if (!File.Exists(Path.Combine(directory, "index.spy")))
                    continue;

                var name = Path.GetFileName(directory);
                if (!name.StartsWith(leaf, StringComparison.OrdinalIgnoreCase))
                    continue;

                candidates.Add(parent.Length == 0 ? name : parent + separator + name);
            }

            return candidates.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Array.Empty<string>();
        }
    }

    private string? ResolveModuleFile(string moduleName)
    {
        if (!uri.IsFile)
            return null;

        try
        {
            var currentDirectory = Path.GetDirectoryName(uri.LocalPath);
            if (string.IsNullOrEmpty(currentDirectory))
                return null;

            var normalized = moduleName.Trim().Trim('"', '\'').Replace('\\', '/');
            var relative = normalized.Contains('/')
                ? normalized
                : normalized.Replace('.', '/');
            relative = relative.Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(currentDirectory, relative));

            if (File.Exists(candidate))
                return candidate;
            if (File.Exists(candidate + ".spy"))
                return candidate + ".spy";
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "index.spy")))
                return Path.Combine(candidate, "index.spy");

            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private IEnumerable<(string Name, CompletionItemKind Kind, string Detail)> GetModuleExports(
        string moduleName)
    {
        var moduleFile = ResolveModuleFile(moduleName);
        if (moduleFile is null)
            return Array.Empty<(string, CompletionItemKind, string)>();

        try
        {
            var lines = File.ReadAllLines(moduleFile);
            var exports = new Dictionary<string, (CompletionItemKind Kind, string Detail)>(
                StringComparer.Ordinal);

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                var function = Regex.Match(
                    line,
                    @"^(?:(?:public|static|async)\s+)*def\s+(?<name>[A-Za-z_]\w*)\s*\((?<args>[^)]*)\)(?:\s*->\s*(?<return>[^:{]+))?");
                if (function.Success)
                {
                    var signature = "def " + function.Groups["name"].Value +
                                    "(" + function.Groups["args"].Value + ")";
                    if (function.Groups["return"].Success)
                        signature += " -> " + function.Groups["return"].Value.Trim();
                    exports[function.Groups["name"].Value] =
                        (CompletionItemKind.Function, signature);
                    continue;
                }

                var type = Regex.Match(line, @"^(?:public\s+)?(?<kind>class|interface)\s+(?<name>[A-Za-z_]\w*)");
                if (type.Success)
                {
                    exports[type.Groups["name"].Value] =
                        (type.Groups["kind"].Value == "class"
                            ? CompletionItemKind.Class
                            : CompletionItemKind.Interface,
                         type.Groups["kind"].Value + " " + type.Groups["name"].Value);
                    continue;
                }

                var variable = Regex.Match(
                    line,
                    @"^(?:public\s+)?(?<name>[A-Za-z_]\w*)\s*(?::\s*(?<type>[^=]+?))?\s*=");
                if (variable.Success)
                {
                    var detail = variable.Groups["type"].Success
                        ? variable.Groups["name"].Value + ": " + variable.Groups["type"].Value.Trim()
                        : "Exported module variable";
                    exports[variable.Groups["name"].Value] = (CompletionItemKind.Variable, detail);
                }
            }

            return exports.Select(item => (item.Key, item.Value.Kind, item.Value.Detail)).ToArray();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<(string, CompletionItemKind, string)>();
        }
    }

    private IEnumerable<string> GetImportedNamespaces()
    {
        foreach (Match match in Regex.Matches(
                     source,
                     @"^\s*(?:global\s+)?using\s+(?!static\b)(?:(?<alias>[A-Za-z_]\w*)\s*=\s*)?(?<target>[A-Za-z_][A-Za-z0-9_.]*)\s*;?",
                     RegexOptions.Multiline))
        {
            if (!match.Groups["alias"].Success)
                yield return match.Groups["target"].Value;
        }
    }

    private IEnumerable<string> GetUsingStaticTypeNames() =>
        Regex.Matches(
                source,
                @"^\s*(?:global\s+)?using\s+static\s+(?<target>[A-Za-z_][A-Za-z0-9_.]*)\s*;?",
                RegexOptions.Multiline)
            .Select(match => match.Groups["target"].Value)
            .ToArray();

    private string? ResolveRequiredLibrary(string receiver)
    {
        var rootReceiver = receiver.Split('.')[0];

        foreach (Match match in Regex.Matches(
                     source,
                     @"^\s*require\s+(?<items>[^\r\n#]*?)(?:\s*//.*)?$",
                     RegexOptions.Multiline))
        {
            foreach (var item in match.Groups["items"].Value.Split(','))
            {
                var parsed = Regex.Match(
                    item.Trim(),
                    @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                if (!parsed.Success)
                    continue;

                var name = parsed.Groups["name"].Value;
                var exposedName = parsed.Groups["alias"].Success
                    ? parsed.Groups["alias"].Value
                    : name;

                if (exposedName.Equals(rootReceiver, StringComparison.Ordinal) &&
                    SharpThonLibraries.IsSupported(name))
                    return SharpThonLibraries.NormalizeName(name);
            }
        }

        return null;
    }

    private Type? ResolveDotNetType(string name)
    {
        var namespaces = GetImportedNamespaces().ToArray();

        foreach (Match match in Regex.Matches(
                     source,
                     @"^\s*(?:global\s+)?using\s+(?<alias>[A-Za-z_]\w*)\s*=\s*(?<target>[A-Za-z_][A-Za-z0-9_.]*)\s*;?",
                     RegexOptions.Multiline))
        {
            if (match.Groups["alias"].Value == name)
                return DotNetMetadataIndex.ResolveType(match.Groups["target"].Value, namespaces);
        }

        return DotNetMetadataIndex.ResolveType(name, namespaces);
    }

    private static CompletionItem[] GetLibraryCompletions(string library, string receiver)
    {
        var body = receiver.Contains('.')
            ? GetLibraryMemberBody(library, receiver)
            : ExtractLibraryClassBody(library);
        body = RemoveNestedLibraryClasses(body);

        var pattern = receiver.Contains('.')
            ? @"^\s*public\s+(?<modifiers>(?:(?:static|readonly|const|virtual|override)\s+)*)(?<type>[A-Za-z_][A-Za-z0-9_?.<>\[\], ]*?)\s+(?<name>[A-Za-z_]\w*)\s*(?<parameters>\([^;{}\r\n]*\))?\s*(?==>|=>|\{|\=|;)"
            : @"^\s*public\s+(?<modifiers>(?:(?:static|readonly|const|virtual|override)\s+)*)(?<type>[A-Za-z_][A-Za-z0-9_?.<>\[\], ]*?)\s+(?<name>[A-Za-z_]\w*)\s*(?<parameters>\([^;{}\r\n]*\))?\s*(?==>|=>|\{|\=|;)";
        var results = new Dictionary<string, CompletionItem>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(body, pattern, RegexOptions.Multiline))
        {
            var returnType = match.Groups["type"].Value.Trim();
            if (returnType is "class" or "struct" or "interface" or "enum")
                continue;

            var name = match.Groups["name"].Value;
            var isMethod = match.Groups["parameters"].Success;
            var signature = isMethod
                ? $"{returnType} {name}{match.Groups["parameters"].Value}"
                : $"{returnType} {name}";
            var kind = isMethod ? CompletionItemKind.Method : CompletionItemKind.Property;

            results.TryAdd(name, new CompletionItem
            {
                Label = name,
                Kind = kind,
                Detail = signature,
                InsertText = isMethod ? name + "()" : name,
                SortText = name
            });
        }

        return results.Values
            .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ExtractLibraryClassBody(string library)
    {
        var body = SharpThonLibraries.GetBody(library);
        var className = SharpThonLibraries.GetClassName(library);
        var declaration = Regex.Match(
            body,
            @"\bclass\s+" + Regex.Escape(className) + @"\b");
        if (!declaration.Success)
            return body;

        var openingBrace = body.IndexOf('{', declaration.Index + declaration.Length);
        if (openingBrace < 0)
            return body;

        var maskedBody = MaskCommentsAndStrings(body);
        var closingBrace = FindMatchingDelimiter(maskedBody, openingBrace, '{', '}');
        return closingBrace > openingBrace
            ? body[(openingBrace + 1)..closingBrace]
            : body;
    }

    private static string RemoveNestedLibraryClasses(string body)
    {
        var declarations = Regex.Matches(
            body,
            @"public\s+(?:(?:sealed|static|abstract)\s+)*class\s+[A-Za-z_]\w*\s*\{",
            RegexOptions.Multiline)
            .Cast<Match>()
            .ToArray();

        // The root module class has already been extracted. Remove every
        // nested helper type so its members are only exposed through that type.
        foreach (var declaration in declarations.Reverse())
        {
            var openingBrace = body.IndexOf('{', declaration.Index + declaration.Length - 1);
            var closingBrace = openingBrace < 0
                ? -1
                : FindMatchingDelimiter(MaskCommentsAndStrings(body), openingBrace, '{', '}');
            if (closingBrace >= openingBrace)
                body = body.Remove(declaration.Index, closingBrace - declaration.Index + 1);
        }

        return body;
    }

    private static string GetLibraryMemberBody(string library, string receiver)
    {
        var body = SharpThonLibraries.GetBody(library);
        var segments = receiver.Split('.');

        foreach (var segment in segments.Skip(1))
        {
            var property = Regex.Match(
                body,
                @"public\s+static\s+(?:readonly\s+)?(?<type>[A-Za-z_]\w*)\s+" +
                Regex.Escape(segment) + @"\b");
            if (!property.Success)
                return string.Empty;

            var typeName = property.Groups["type"].Value;
            var declaration = Regex.Match(
                body,
                @"public\s+(?:(?:sealed|static|abstract)\s+)*class\s+" +
                Regex.Escape(typeName) + @"\b");
            if (!declaration.Success)
                return string.Empty;

            var openingBrace = body.IndexOf('{', declaration.Index + declaration.Length);
            var closingBrace = openingBrace < 0
                ? -1
                : FindMatchingDelimiter(body, openingBrace, '{', '}');
            if (closingBrace <= openingBrace)
                return string.Empty;

            body = body[(openingBrace + 1)..closingBrace];
        }

        return body;
    }

    private CompletionItem? CreateTypeAnnotationCompletion(int lineStart, int offset)
    {
        var lineEnd = source.IndexOf('\n', lineStart);
        if (lineEnd >= 0 && offset < lineEnd)
            return null;

        var line = source[lineStart..offset];
        var match = Regex.Match(
            line,
            @"^(?<indent>\s*)(?<name>[A-Za-z_]\w*)\s*=(?!=|>)\s*(?<expression>.+?)\s*$");
        if (!match.Success)
            return null;

        var expression = match.Groups["expression"].Value;
        var inferredType = InferType(expression);
        if (inferredType is "dynamic" or "unknown" or "Task" or "Any")
            return null;

        var name = match.Groups["name"].Value;
        var newLine = match.Groups["indent"].Value +
                      name + ": " + inferredType + " = " + expression;

        return new CompletionItem
        {
            Label = $"Add type annotation: {name}: {inferredType}",
            Kind = CompletionItemKind.Snippet,
            Detail = "Use the inferred type of the initializer",
            SortText = "0000",
            TextEdit = new TextEdit
            {
                Range = CreateRange(lineStart, offset),
                NewText = newLine
            }
        };
    }

    private static CompletionItem[] OrderCompletions(
        Dictionary<string, CompletionItem> items) =>
        items.Values.OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase).ToArray();

    public Hover? GetHover(LspPosition position)
    {
        if (!TryGetWord(position, out var word, out var range))
            return null;

        if (Builtins.TryGetValue(word, out var builtin))
            return CreateHover(range, FormatBuiltinHover(word, builtin));

        var symbol = Resolve(word, GetOffset(position));
        if (symbol is not null)
        {
            var kind = symbol.Kind switch
            {
                SharpThonSymbolKind.Function => "Function",
                SharpThonSymbolKind.Class => "Class",
                SharpThonSymbolKind.Interface => "Interface",
                SharpThonSymbolKind.Parameter => "Parameter",
                _ => "Variable"
            };
            var documentation = GetDeclarationDocstring(symbol.DeclarationOffset);
            return CreateHover(range, FormatSymbolHover(symbol, kind, documentation));
        }

        var requiredLibrary = ResolveRequiredLibrary(word);
        if (requiredLibrary is not null)
        {
            var libraryMembers = GetLibraryCompletions(requiredLibrary, word)
                .Take(18)
                .Select(item => "- " + item.Detail)
                .ToArray();
            var moduleText = "**SharpThon library:** " + requiredLibrary;
            if (libraryMembers.Length > 0)
                moduleText += "\n\n**Public members**\n\n" + string.Join("\n", libraryMembers);
            return CreateHover(range, moduleText);
        }

        var wordOffset = GetOffset(range.Start);
        var memberContext = Regex.Match(
            masked[..wordOffset],
            @"(?<receiver>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\.\s*$");
        if (memberContext.Success)
        {
            var receiver = memberContext.Groups["receiver"].Value;
            var library = ResolveRequiredLibrary(receiver);
            if (library is not null)
            {
                var member = GetLibraryCompletions(library, receiver)
                    .FirstOrDefault(item => item.Label == word);
                if (member is not null)
                    return CreateHover(range, FormatMemberHover(
                        member.Label,
                        member.Detail ?? member.Label,
                        "SharpThon require library: " + library));
            }

            var dotNetType = ResolveDotNetType(receiver);
            if (dotNetType is not null)
            {
                var member = DotNetMetadataIndex.GetMembers(dotNetType)
                    .FirstOrDefault(item => item.Name == word);
                if (member is not null)
                    return CreateHover(range, FormatMemberHover(
                        member.Name,
                        member.Signature,
                        member.Detail));
            }
        }

        var moduleDocumentation = GetImportedModuleDocstring(word);
        if (!string.IsNullOrWhiteSpace(moduleDocumentation))
            return CreateHover(range, "**Module** " + word + "\n\n" + moduleDocumentation);

        var importedType = ResolveDotNetType(word);
        if (importedType is not null)
        {
            var builder = new System.Text.StringBuilder();
            builder.Append("### ").Append(GetDotNetTypeKind(importedType))
                .Append(" ").Append(importedType.FullName ?? importedType.Name).AppendLine();
            if (importedType.BaseType is not null && importedType.BaseType != typeof(object))
                builder.Append("**Base type:** ").Append(DotNetMetadataIndex.FormatType(importedType.BaseType)).AppendLine();
            var interfaces = importedType.GetInterfaces()
                .Select(DotNetMetadataIndex.FormatType)
                .Take(8)
                .ToArray();
            if (interfaces.Length > 0)
                builder.Append("**Interfaces:** ").Append(string.Join(", ", interfaces)).AppendLine();
            builder.Append("**Assembly:** ").Append(importedType.Assembly.GetName().Name);
            return CreateHover(range, builder.ToString());
        }

        if (BuiltinTypes.Contains(word, StringComparer.Ordinal))
            return CreateHover(range, $"**{word}**\n\nBuilt-in SharpThon type.");

        return null;
    }

    private static string FormatBuiltinHover(string name, BuiltinFunction builtin)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("### Built-in function ").Append((char)96)
            .Append(name).Append((char)96).AppendLine();
        builder.AppendLine();
        builder.AppendLine(new string((char)96, 3) + "sharpthon");
        builder.AppendLine(builtin.Signature);
        builder.AppendLine(new string((char)96, 3));
        builder.AppendLine();
        builder.AppendLine(builtin.Description);
        builder.AppendLine();
        builder.Append("**Returns:** ").Append((char)96)
            .Append(builtin.ReturnType).Append((char)96);
        return builder.ToString();
    }

    private static string GetDotNetTypeKind(Type type) =>
        type.IsInterface ? "Interface"
        : type.IsEnum ? "Enum"
        : type.IsValueType ? "Struct"
        : "Class";

    private static string FormatMemberHover(string name, string signature, string declaringType)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("### ").Append(name).AppendLine();
        builder.AppendLine();
        builder.AppendLine(new string((char)96, 3) + "csharp");
        builder.AppendLine(signature);
        builder.AppendLine(new string((char)96, 3));
        builder.AppendLine();
        builder.Append("**Declared by:** ").Append(declaringType);
        return builder.ToString();
    }

    private static string FormatSymbolHover(
        SharpThonSymbol symbol,
        string kind,
        string? documentation)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("### ").Append(kind).Append(" ").Append((char)96)
            .Append(symbol.Name).AppendLine(((char)96).ToString());
        builder.AppendLine();
        builder.AppendLine(new string((char)96, 3) + "sharpthon");
        builder.AppendLine(symbol.Signature);
        builder.AppendLine(new string((char)96, 3));

        if (symbol.Kind == SharpThonSymbolKind.Function)
        {
            if (symbol.Parameters.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("**Parameters**");
                foreach (var parameter in symbol.Parameters)
                {
                    builder.Append("- **").Append(parameter.Name).Append("**: ")
                        .Append((char)96).Append(parameter.Type).Append((char)96);
                    if (parameter.DefaultValue is not null)
                        builder.Append(" · Default: ").Append((char)96)
                            .Append(parameter.DefaultValue).Append((char)96);
                    builder.AppendLine();
                }
            }

            if (!string.IsNullOrWhiteSpace(symbol.ReturnType) &&
                symbol.ReturnType != "dynamic")
            {
                builder.AppendLine();
                builder.Append("**Returns:** ").Append((char)96)
                    .Append(symbol.ReturnType).Append((char)96).AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(documentation))
        {
            builder.AppendLine();
            builder.AppendLine("---");
            builder.AppendLine();
            builder.AppendLine(documentation.Trim());
        }

        return builder.ToString().TrimEnd();
    }

    public CodeAction[] GetCodeActions(LspRange requestedRange)
    {
        var sourceLines = source.Split('\n');
        if (sourceLines.Length == 0)
            return Array.Empty<CodeAction>();

        var lineNumber = Math.Clamp(requestedRange.Start.Line, 0, sourceLines.Length - 1);
        var lineStart = GetOffset(new LspPosition { Line = lineNumber, Character = 0 });
        var lineEnd = source.IndexOf('\n', lineStart);
        if (lineEnd < 0)
            lineEnd = source.Length;

        var line = source[lineStart..lineEnd];
        var match = Regex.Match(
            line,
            @"^(?<indent>\s*)(?<name>[A-Za-z_]\w*)\s*=(?!=|>)\s*(?<expression>.+?)\s*$");
        if (!match.Success)
            return Array.Empty<CodeAction>();

        var expression = match.Groups["expression"].Value;
        var inferredType = InferType(expression);
        if (inferredType is "dynamic" or "unknown" or "Task" or "Any")
            return Array.Empty<CodeAction>();

        var name = match.Groups["name"].Value;
        var replacement = match.Groups["indent"].Value +
                          name + ": " + inferredType + " = " + expression;
        var edit = new TextEdit
        {
            Range = CreateRange(lineStart, lineEnd),
            NewText = replacement
        };

        return new[]
        {
            new CodeAction
            {
                Title = $"Add inferred type annotation: {name}: {inferredType}",
                Kind = CodeActionKind.QuickFix,
                Edit = new WorkspaceEdit
                {
                    Changes = new Dictionary<string, TextEdit[]>
                    {
                        [uri.ToString()] = new[] { edit }
                    }
                }
            }
        };
    }

    public Location? GetDefinition(LspPosition position)
    {
        if (!TryGetWord(position, out var word, out _))
            return null;

        var symbol = Resolve(word, GetOffset(position));
        return symbol is null ? null : new Location
        {
            Uri = uri,
            Range = CreateRange(symbol.DeclarationOffset, symbol.DeclarationOffset + symbol.Name.Length)
        };
    }

    public Location[] GetReferences(LspPosition position, bool includeDeclaration)
    {
        if (!TryGetWord(position, out var word, out _))
            return Array.Empty<Location>();

        var declaration = Resolve(word, GetOffset(position));
        if (declaration is null)
            return Array.Empty<Location>();

        var results = new List<Location>();
        foreach (Match match in Regex.Matches(masked,
                     @"(?<![A-Za-z0-9_])" + Regex.Escape(word) + @"(?![A-Za-z0-9_])"))
        {
            if (!includeDeclaration && match.Index == declaration.DeclarationOffset)
                continue;

            results.Add(new Location
            {
                Uri = uri,
                Range = CreateRange(match.Index, match.Index + match.Length)
            });
        }

        return results.ToArray();
    }

    public SignatureHelp? GetSignatureHelp(LspPosition position)
    {
        var offset = GetOffset(position);
        var open = FindOpenParenthesis(offset);
        if (open < 0)
            return null;

        var nameEnd = open;
        while (nameEnd > 0 && char.IsWhiteSpace(masked[nameEnd - 1]))
            nameEnd--;

        var nameStart = nameEnd;
        while (nameStart > 0 && IsIdentifierCharacter(masked[nameStart - 1]))
            nameStart--;

        if (nameStart == nameEnd)
            return null;

        var name = masked[nameStart..nameEnd];
        var symbol = Resolve(name, offset);
        Builtins.TryGetValue(name, out var builtin);

        if (symbol?.Kind == SharpThonSymbolKind.Function || builtin is not null)
        {
            var signature = symbol?.Signature ?? builtin!.Signature;
            var parameters = symbol?.Parameters ?? ParseBuiltinParameters(signature);
            var activeParameter = CountTopLevelCommas(open + 1, offset);

            return new SignatureHelp
            {
                ActiveSignature = 0,
                ActiveParameter = parameters.Count == 0 ? 0 : Math.Min(activeParameter, parameters.Count - 1),
                Signatures = new[]
                {
                    new SignatureInformation
                    {
                        Label = signature,
                        Documentation = new MarkupContent
                        {
                            Kind = MarkupKind.Markdown,
                            Value = symbol is not null
                                ? "SharpThon function. Return type: " + symbol.ReturnType
                                : builtin!.Description + "\n\nReturn type: " + builtin.ReturnType
                        },
                        Parameters = parameters.Select(parameter =>
                            new ParameterInformation
                            {
                                Label = parameter.Name + ": " + parameter.Type
                            }).ToArray()
                    }
                }
            };
        }

        IReadOnlyList<DotNetMemberEntry> overloads = Array.Empty<DotNetMemberEntry>();
        Type? declaringType = null;
        var staticOnly = false;
        var receiverMatch = Regex.Match(
            masked[..nameStart],
            @"(?<receiver>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\.\s*$");

        if (receiverMatch.Success)
        {
            var receiver = receiverMatch.Groups["receiver"].Value;
            var library = ResolveRequiredLibrary(receiver);
            if (library is not null)
            {
                var member = GetLibraryCompletions(library, receiver)
                    .FirstOrDefault(item => item.Label == name);
                if (member is null || member.Kind != CompletionItemKind.Method)
                    return null;

                var label = member.Detail ?? member.Label + "()";
                var parameters = ParseSignatureParameterLabels(label);
                return BuildExternalSignatureHelp(
                    label,
                    "SharpThon require library: " + library,
                    parameters,
                    open,
                    offset);
            }

            declaringType = ResolveDotNetType(receiver);
        }
        else
        {
            foreach (var typeName in GetUsingStaticTypeNames())
            {
                var candidateType = DotNetMetadataIndex.ResolveType(typeName, GetImportedNamespaces());
                if (candidateType is null)
                    continue;

                var candidateOverloads = DotNetMetadataIndex.GetMethodOverloads(
                    candidateType,
                    name,
                    staticOnly: true);
                if (candidateOverloads.Count == 0)
                    continue;

                declaringType = candidateType;
                overloads = candidateOverloads;
                staticOnly = true;
                break;
            }
        }

        if (declaringType is not null && overloads.Count == 0)
            overloads = DotNetMetadataIndex.GetMethodOverloads(declaringType, name, staticOnly);

        if (overloads.Count == 0)
            return null;

        var signatureInfos = overloads.Select(item =>
        {
            var openParen = item.Signature.IndexOf('(');
            var closeParen = item.Signature.LastIndexOf(')');
            var parameterText = openParen >= 0 && closeParen > openParen
                ? item.Signature[(openParen + 1)..closeParen]
                : string.Empty;
            var parameterLabels = ParseSignatureParameterLabels(parameterText);

            return new SignatureInformation
            {
                Label = item.Signature,
                Documentation = new MarkupContent
                {
                    Kind = MarkupKind.Markdown,
                    Value = "Public .NET API member declared by " + item.Detail
                },
                Parameters = parameterLabels.Select(label =>
                    new ParameterInformation { Label = label }).ToArray()
            };
        }).ToArray();

        var firstParameters = signatureInfos[0].Parameters ?? Array.Empty<ParameterInformation>();

        return new SignatureHelp
        {
            ActiveSignature = 0,
            ActiveParameter = firstParameters.Length == 0
                ? 0
                : Math.Min(CountTopLevelCommas(open + 1, offset), firstParameters.Length - 1),
            Signatures = signatureInfos
        };
    }

    private SignatureHelp BuildExternalSignatureHelp(
        string signature,
        string documentation,
        IReadOnlyList<string> parameters,
        int open,
        int offset)
    {
        return new SignatureHelp
        {
            ActiveSignature = 0,
            ActiveParameter = parameters.Count == 0
                ? 0
                : Math.Min(CountTopLevelCommas(open + 1, offset), parameters.Count - 1),
            Signatures = new[]
            {
                new SignatureInformation
                {
                    Label = signature,
                    Documentation = new MarkupContent
                    {
                        Kind = MarkupKind.Markdown,
                        Value = documentation
                    },
                    Parameters = parameters.Select(label =>
                        new ParameterInformation { Label = label }).ToArray()
                }
            }
        };
    }

    private static IReadOnlyList<string> ParseSignatureParameterLabels(string signature)
    {
        var start = signature.IndexOf('(');
        var end = signature.LastIndexOf(')');
        var value = start >= 0 && end > start
            ? signature[(start + 1)..end]
            : signature;
        return SplitTopLevel(value, ',')
            .Select(parameter => parameter.Trim())
            .Where(parameter => parameter.Length > 0)
            .ToArray();
    }

    public DocumentHighlight[] GetDocumentHighlights(LspPosition position)
    {
        if (!TryGetWord(position, out var word, out _))
            return Array.Empty<DocumentHighlight>();

        var symbol = Resolve(word, GetOffset(position));
        if (symbol is null)
            return Array.Empty<DocumentHighlight>();

        if (symbols.Count(item => item.Name == word) != 1)
            return Array.Empty<DocumentHighlight>();

        return GetReferences(position, includeDeclaration: true)
            .Select(location => new DocumentHighlight
            {
                Range = location.Range,
                Kind = DocumentHighlightKind.Text
            })
            .ToArray();
    }

    public WorkspaceEdit? GetRenameEdit(LspPosition position, string newName)
    {
        if (!Regex.IsMatch(
                newName,
                @"^[A-Za-z_][A-Za-z0-9_]*$",
                RegexOptions.CultureInvariant) ||
            Keywords.Contains(newName, StringComparer.Ordinal) ||
            BuiltinTypes.Contains(newName, StringComparer.Ordinal))
        {
            return null;
        }

        if (!TryGetWord(position, out var oldName, out _))
            return null;

        var symbol = Resolve(oldName, GetOffset(position));
        if (symbol is null ||
            symbol.Kind is not (SharpThonSymbolKind.Function or
                SharpThonSymbolKind.Class or SharpThonSymbolKind.Interface))
        {
            return null;
        }

        // Do not guess when this identifier is declared more than once.
        // Local-variable and parameter rename are deliberately disabled until
        // their lexical scope model is complete.
        if (symbols.Count(item => item.Name == oldName) != 1)
            return null;

        var references = GetReferences(position, includeDeclaration: true);
        if (references.Length == 0)
            return null;

        return new WorkspaceEdit
        {
            Changes = new Dictionary<string, TextEdit[]>
            {
                [uri.ToString()] = references
                    .Select(location => new TextEdit
                    {
                        Range = location.Range,
                        NewText = newName
                    })
                    .ToArray()
            }
        };
    }

    private void IndexDeclarations()
    {
        var lines = source.Split('\n');
        var maskedLines = masked.Split('\n');
        var offset = 0;

        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var rawLine = lines[lineNumber];
            var codeLine = maskedLines[lineNumber];
            var function = FunctionDeclaration.Match(codeLine);

            if (function.Success)
            {
                var open = codeLine.IndexOf('(', function.Groups["name"].Index + function.Groups["name"].Length);
                var close = open < 0 ? -1 : FindMatchingDelimiter(masked, offset + open, '(', ')');

                if (close >= 0)
                {
                    var name = function.Groups["name"].Value;
                    var parameters = ParseParameters(source[(offset + open + 1)..close]);
                    var lineEnd = masked.IndexOf('\n', close + 1);
                    if (lineEnd < 0)
                        lineEnd = masked.Length;

                    var returnMatch = Regex.Match(masked[(close + 1)..lineEnd],
                        @"^\s*->\s*(?<type>[A-Za-z_]\w*(?:\s*<[^>]+>)?(?:\?)?(?:\s*\|\s*[A-Za-z_]\w*(?:\s*<[^>]+>)?(?:\?)?)*)");
                    var returnType = returnMatch.Success
                        ? NormalizeType(returnMatch.Groups["type"].Value)
                        : "dynamic";

                    var signature = $"def {name}({string.Join(", ", parameters.Select(FormatParameter))})";
                    if (returnMatch.Success)
                        signature += $" -> {returnType}";

                    symbols.Add(new SharpThonSymbol(
                        name, SharpThonSymbolKind.Function, returnType, signature,
                        offset + function.Groups["name"].Index, parameters));

                    var searchFrom = offset + open + 1;
                    foreach (var parameter in parameters)
                    {
                        var parameterOffset = masked.IndexOf(parameter.Name, searchFrom,
                            Math.Max(0, close - searchFrom), StringComparison.Ordinal);
                        if (parameterOffset >= 0)
                        {
                            symbols.Add(new SharpThonSymbol(
                                parameter.Name, SharpThonSymbolKind.Parameter, parameter.Type,
                                $"{parameter.Name}: {parameter.Type}", parameterOffset, new[] { parameter }));
                            searchFrom = parameterOffset + parameter.Name.Length;
                        }
                    }
                }
            }
            else
            {
                var type = TypeDeclaration.Match(codeLine);
                if (type.Success)
                {
                    var name = type.Groups["name"].Value;
                    var kind = type.Groups["kind"].Value == "class"
                        ? SharpThonSymbolKind.Class
                        : SharpThonSymbolKind.Interface;
                    symbols.Add(new SharpThonSymbol(
                        name, kind, name, $"{type.Groups["kind"].Value} {name}",
                        offset + type.Groups["name"].Index, Array.Empty<SharpThonParameter>()));
                }
                else
                {
                    var variable = VariableDeclaration.Match(codeLine);
                    if (variable.Success)
                    {
                        var name = variable.Groups["name"].Value;
                        var declaredType = variable.Groups["type"].Success
                            ? NormalizeType(variable.Groups["type"].Value)
                            : null;
                        var equalIndex = codeLine.IndexOf('=', variable.Index + variable.Length - 1);
                        var value = equalIndex >= 0 ? rawLine[(equalIndex + 1)..].Trim() : string.Empty;
                        var inferredType = declaredType ?? InferType(value);

                        symbols.Add(new SharpThonSymbol(
                            name, SharpThonSymbolKind.Variable, inferredType, $"{name}: {inferredType}",
                            offset + variable.Groups["name"].Index, Array.Empty<SharpThonParameter>()));
                    }
                }
            }

            offset += rawLine.Length + 1;
        }
    }

    private SharpThonSymbol? Resolve(string name, int offset)
    {
        var matching = symbols.Where(symbol => symbol.Name == name).ToArray();
        if (matching.Length == 0)
            return null;

        return matching.OrderByDescending(symbol => symbol.DeclarationOffset <= offset)
            .ThenByDescending(symbol => symbol.DeclarationOffset)
            .First();
    }

    private bool TryGetWord(LspPosition position, out string word, out LspRange range)
    {
        var offset = GetOffset(position);
        var start = offset;
        var end = offset;

        if (start == masked.Length && start > 0 && IsIdentifierCharacter(masked[start - 1]))
            start--;
        else if (start < masked.Length && !IsIdentifierCharacter(masked[start]) &&
                 start > 0 && IsIdentifierCharacter(masked[start - 1]))
            start--;

        while (start > 0 && IsIdentifierCharacter(masked[start - 1]))
            start--;
        while (end < masked.Length && IsIdentifierCharacter(masked[end]))
            end++;

        if (start == end || start >= masked.Length || !IsIdentifierCharacter(masked[start]))
        {
            word = string.Empty;
            range = new LspRange();
            return false;
        }

        word = masked[start..end];
        range = CreateRange(start, end);
        return true;
    }

    private int GetOffset(LspPosition position)
    {
        var targetLine = Math.Max(0, position.Line);
        var offset = 0;
        var line = 0;

        while (line < targetLine && offset < source.Length)
        {
            var nextLine = source.IndexOf('\n', offset);
            if (nextLine < 0)
                return source.Length;
            offset = nextLine + 1;
            line++;
        }

        return Math.Min(source.Length, offset + Math.Max(0, position.Character));
    }

    private LspRange CreateRange(int start, int end) => new()
    {
        Start = GetPosition(start),
        End = GetPosition(end)
    };

    private LspPosition GetPosition(int offset)
    {
        var safeOffset = Math.Clamp(offset, 0, source.Length);
        var line = 0;
        var lineStart = 0;

        for (var index = 0; index < safeOffset; index++)
        {
            if (source[index] == '\n')
            {
                line++;
                lineStart = index + 1;
            }
        }

        return new LspPosition { Line = line, Character = safeOffset - lineStart };
    }

    private int FindOpenParenthesis(int offset)
    {
        var depth = 0;
        for (var index = Math.Min(offset, masked.Length) - 1; index >= 0; index--)
        {
            if (masked[index] == ')')
                depth++;
            else if (masked[index] == '(')
            {
                if (depth == 0)
                    return index;
                depth--;
            }
        }
        return -1;
    }

    private int CountTopLevelCommas(int start, int end)
    {
        var round = 0;
        var square = 0;
        var curly = 0;
        var count = 0;

        for (var index = start; index < Math.Min(end, masked.Length); index++)
        {
            switch (masked[index])
            {
                case '(':
                    round++;
                    break;
                case ')':
                    round = Math.Max(0, round - 1);
                    break;
                case '[':
                    square++;
                    break;
                case ']':
                    square = Math.Max(0, square - 1);
                    break;
                case '{':
                    curly++;
                    break;
                case '}':
                    curly = Math.Max(0, curly - 1);
                    break;
                case ',' when round == 0 && square == 0 && curly == 0:
                    count++;
                    break;
            }
        }

        return count;
    }

    private static int FindMatchingDelimiter(string text, int start, char opening, char closing)
    {
        var depth = 0;
        for (var index = start; index < text.Length; index++)
        {
            if (text[index] == opening)
                depth++;
            else if (text[index] == closing && --depth == 0)
                return index;
        }
        return -1;
    }

    private IReadOnlyList<SharpThonParameter> ParseParameters(string value)
    {
        var parameters = new List<SharpThonParameter>();
        foreach (var part in SplitTopLevel(value, ','))
        {
            var match = ParameterDeclaration.Match(part.Trim());
            if (!match.Success)
                continue;

            var defaultValue = match.Groups["default"].Success
                ? match.Groups["default"].Value.Trim()
                : null;
            var type = match.Groups["type"].Success
                ? NormalizeType(match.Groups["type"].Value)
                : defaultValue is not null ? InferType(defaultValue) : "dynamic";

            parameters.Add(new SharpThonParameter(match.Groups["name"].Value, type, defaultValue));
        }
        return parameters;
    }

    private static IReadOnlyList<SharpThonParameter> ParseBuiltinParameters(string signature)
    {
        var open = signature.IndexOf('(');
        var close = signature.LastIndexOf(')');
        if (open < 0 || close <= open)
            return Array.Empty<SharpThonParameter>();

        return SplitTopLevel(signature[(open + 1)..close], ',')
            .Select(item => new SharpThonParameter(item.Trim(), "dynamic", null))
            .Where(item => item.Name.Length > 0)
            .ToArray();
    }

    private static IEnumerable<string> SplitTopLevel(string text, char separator)
    {
        var start = 0;
        var round = 0;
        var square = 0;
        var curly = 0;
        var angle = 0;

        for (var index = 0; index < text.Length; index++)
        {
            switch (text[index])
            {
                case '(':
                    round++;
                    break;
                case ')':
                    round = Math.Max(0, round - 1);
                    break;
                case '[':
                    square++;
                    break;
                case ']':
                    square = Math.Max(0, square - 1);
                    break;
                case '{':
                    curly++;
                    break;
                case '}':
                    curly = Math.Max(0, curly - 1);
                    break;
                case '<':
                    angle++;
                    break;
                case '>':
                    angle = Math.Max(0, angle - 1);
                    break;
            }

            if (text[index] != separator || round + square + curly + angle != 0)
                continue;

            yield return text[start..index];
            start = index + 1;
        }

        yield return text[start..];
    }

    private static string FormatParameter(SharpThonParameter parameter) =>
        parameter.DefaultValue is null
            ? $"{parameter.Name}: {parameter.Type}"
            : $"{parameter.Name}: {parameter.Type} = {parameter.DefaultValue}";

    private static string NormalizeType(string value) =>
        Regex.Replace(value.Trim(), @"\s+", string.Empty);

    private string InferType(string value)
    {
        value = value.Trim().TrimEnd(';');
        var awaited = value.StartsWith("await ", StringComparison.Ordinal);
        if (awaited)
            value = value[6..].TrimStart();

        if (value.Length >= 2 &&
            ((value.StartsWith('"') && value.EndsWith('"')) ||
             (value.StartsWith('\'') && value.EndsWith('\''))))
            return "str";
        if (value is "true" or "false")
            return "bool";
        if (Regex.IsMatch(value, @"^-?\d+$"))
            return "int";
        if (Regex.IsMatch(value, @"^-?\d+\.\d+(?:[eE][+-]?\d+)?[fFdD]?$"))
            return value.EndsWith("f", StringComparison.OrdinalIgnoreCase) ? "float" : "double";
        if (value is "null" or "None")
            return "Any";
        if (value.StartsWith("[", StringComparison.Ordinal))
            return "list";
        if (value.StartsWith("{", StringComparison.Ordinal))
            return "dict";
        if (value.Contains("=>", StringComparison.Ordinal) || value.StartsWith("lambda ", StringComparison.Ordinal))
            return "function";

        var memberCall = Regex.Match(
            value,
            @"^(?<receiver>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\.(?<member>[A-Za-z_]\w*)\s*\(");
        if (memberCall.Success)
        {
            var receiver = memberCall.Groups["receiver"].Value;
            var memberName = memberCall.Groups["member"].Value;
            var library = ResolveRequiredLibrary(receiver);
            if (library is not null)
            {
                var member = GetLibraryCompletions(library, receiver)
                    .FirstOrDefault(item => item.Label == memberName);
                var returnType = member is null ? null : GetLeadingSignatureType(member.Detail);
                if (returnType is not null)
                    return NormalizeExternalType(returnType);
            }

            var dotNetType = ResolveDotNetType(receiver);
            if (dotNetType is not null)
            {
                var method = DotNetMetadataIndex.GetMethodOverloads(dotNetType, memberName)
                    .FirstOrDefault();
                var returnType = method is null ? null : GetLeadingSignatureType(method.Signature);
                if (returnType is not null)
                    return NormalizeExternalType(returnType);
            }
        }

        var call = Regex.Match(value, @"^(?<name>[A-Za-z_]\w*)\s*\(");
        if (call.Success)
        {
            var name = call.Groups["name"].Value;
            var function = symbols.FirstOrDefault(symbol =>
                symbol.Name == name &&
                symbol.Kind == SharpThonSymbolKind.Function);
            if (function is not null)
                return awaited
                    ? function.ReturnType
                    : IsAsyncDeclaration(function.DeclarationOffset) ? "Task" : function.ReturnType;

            if (Builtins.TryGetValue(name, out var builtin))
                return builtin.ReturnType;

            foreach (var typeName in GetUsingStaticTypeNames())
            {
                var staticType = DotNetMetadataIndex.ResolveType(typeName, GetImportedNamespaces());
                if (staticType is null)
                    continue;

                var method = DotNetMetadataIndex.GetMethodOverloads(staticType, name, staticOnly: true)
                    .FirstOrDefault();
                var returnType = method is null ? null : GetLeadingSignatureType(method.Signature);
                if (returnType is not null)
                    return NormalizeExternalType(returnType);
            }
        }

        var constructor = Regex.Match(value, @"^(?:new\s+)?(?<name>[A-Za-z_]\w*)\s*\(");
        if (constructor.Success)
        {
            var name = constructor.Groups["name"].Value;
            if (symbols.Any(symbol =>
                    symbol.Name == name &&
                    symbol.Kind == SharpThonSymbolKind.Class))
                return name;

            if (ResolveDotNetType(name) is { } dotNetClass)
                return DotNetMetadataIndex.FormatType(dotNetClass);
        }

        return "dynamic";
    }

    private static string? GetLeadingSignatureType(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
            return null;

        var index = signature.IndexOf(' ');
        return index <= 0 ? null : signature[..index];
    }

    private static string NormalizeExternalType(string type) =>
        type switch
        {
            "string" => "str",
            "object" => "Any",
            "void" => "None",
            "Boolean" => "bool",
            "Int32" => "int",
            "Double" => "double",
            "Single" => "float",
            _ => type
        };

    private static Hover CreateHover(LspRange range, string value) => new()
    {
        Range = range,
        Contents = new MarkupContent { Kind = MarkupKind.Markdown, Value = value }
    };

    private static string MaskCommentsAndStrings(string text)
    {
        var chars = text.ToCharArray();
        var inComment = false;
        var quote = '\0';
        var triple = false;
        var escaped = false;

        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];

            if (inComment)
            {
                if (current == '\n')
                    inComment = false;
                else
                    chars[index] = ' ';
                continue;
            }

            if (quote != '\0')
            {
                if (current == '\n')
                {
                    if (!triple)
                    {
                        quote = '\0';
                        escaped = false;
                    }
                    continue;
                }

                if (triple && index + 2 < text.Length &&
                    text[index] == quote && text[index + 1] == quote && text[index + 2] == quote)
                {
                    chars[index] = chars[index + 1] = chars[index + 2] = ' ';
                    index += 2;
                    quote = '\0';
                    triple = false;
                    continue;
                }

                chars[index] = ' ';
                if (!triple && !escaped && current == quote)
                    quote = '\0';
                if (!triple && !escaped && current == '\\')
                    escaped = true;
                else
                    escaped = false;
                continue;
            }

            if (current is '"' or '\'')
            {
                quote = current;
                triple = index + 2 < text.Length &&
                         text[index + 1] == current && text[index + 2] == current;
                chars[index] = ' ';
                if (triple)
                {
                    chars[index + 1] = chars[index + 2] = ' ';
                    index += 2;
                }
                continue;
            }

            if (current == '#' || (current == '/' && index + 1 < text.Length && text[index + 1] == '/'))
            {
                inComment = true;
                chars[index] = ' ';
                if (current == '/')
                {
                    chars[index + 1] = ' ';
                    index++;
                }
            }
        }

        return new string(chars);
    }


    public static readonly string[] SemanticTokenTypes =
    {
        "class", "interface", "function", "parameter", "variable", "type", "keyword", "number"
    };

    public static readonly string[] SemanticTokenModifiers =
    {
        "declaration", "defaultLibrary", "async"
    };

    public DocumentSymbol[] GetDocumentSymbols()
    {
        var result = new List<DocumentSymbol>();

        foreach (var symbol in symbols.Where(item => item.Kind != SharpThonSymbolKind.Parameter))
        {
            var startOffset = symbol.DeclarationOffset;
            var lineStartIndex = startOffset == 0 ? -1 : source.LastIndexOf('\n', startOffset - 1);
            var lineStart = lineStartIndex + 1;
            var lineEnd = source.IndexOf('\n', startOffset);
            if (lineEnd < 0)
                lineEnd = source.Length;

            var kind = symbol.Kind switch
            {
                SharpThonSymbolKind.Function => SymbolKind.Function,
                SharpThonSymbolKind.Class => SymbolKind.Class,
                SharpThonSymbolKind.Interface => SymbolKind.Interface,
                _ => SymbolKind.Variable
            };

            result.Add(new DocumentSymbol
            {
                Name = symbol.Name,
                Detail = symbol.Signature,
                Kind = kind,
                Range = new LspRange
                {
                    Start = GetPosition(lineStart),
                    End = GetPosition(Math.Max(lineEnd, startOffset + symbol.Name.Length))
                },
                SelectionRange = CreateRange(startOffset, startOffset + symbol.Name.Length),
                Children = Array.Empty<DocumentSymbol>()
            });
        }

        return result
            .OrderBy(item => item.Range.Start.Line)
            .ThenBy(item => item.Range.Start.Character)
            .ToArray();
    }

    public int[] GetSemanticTokenData()
    {
        var builtInTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Any", "any", "bool", "byte", "char", "decimal", "dict", "double",
            "dynamic", "float", "int", "list", "long", "object", "set", "short",
            "str", "string", "tuple", "uint", "ulong", "void", "None"
        };

        var builtInFunctions = new HashSet<string>(
            Builtins.Keys,
            StringComparer.Ordinal);

        var keywordIndex = Array.IndexOf(SemanticTokenTypes, "keyword");
        var typeIndex = Array.IndexOf(SemanticTokenTypes, "type");
        var numberIndex = Array.IndexOf(SemanticTokenTypes, "number");

        var candidates = new List<(int Offset, int Length, int Type, int Modifiers)>();

        foreach (Match match in Regex.Matches(
                     masked,
                     @"[A-Za-z_][A-Za-z0-9_]*|\b\d+(?:\.\d+)?\b"))
        {
            var text = match.Value;
            if (char.IsDigit(text[0]))
            {
                candidates.Add((match.Index, match.Length, numberIndex, 0));
                continue;
            }

            var declaration = symbols.FirstOrDefault(
                symbol => symbol.DeclarationOffset == match.Index);

            if (declaration is not null)
            {
                var declarationType = GetSemanticTypeIndex(declaration.Kind);
                var modifiers = 1; // declaration
                if (declaration.Kind == SharpThonSymbolKind.Function &&
                    IsAsyncDeclaration(match.Index))
                {
                    modifiers |= 1 << 2;
                }

                candidates.Add((match.Index, match.Length, declarationType, modifiers));
                continue;
            }

            if (Keywords.Contains(text, StringComparer.Ordinal))
            {
                var modifiers = text == "async" ? 1 << 2 : 0;
                candidates.Add((match.Index, match.Length, keywordIndex, modifiers));
                continue;
            }

            if (builtInTypes.Contains(text))
            {
                candidates.Add((match.Index, match.Length, typeIndex, 1 << 1));
                continue;
            }

            if (builtInFunctions.Contains(text))
            {
                candidates.Add((
                    match.Index,
                    match.Length,
                    Array.IndexOf(SemanticTokenTypes, "function"),
                    1 << 1));
                continue;
            }

            var resolved = symbols
                .Where(symbol => symbol.Name == text)
                .OrderByDescending(symbol => symbol.DeclarationOffset <= match.Index)
                .ThenByDescending(symbol => symbol.DeclarationOffset)
                .FirstOrDefault();

            if (resolved is not null)
            {
                candidates.Add((
                    match.Index,
                    match.Length,
                    GetSemanticTypeIndex(resolved.Kind),
                    0));
            }
        }

        candidates.Sort((left, right) => left.Offset.CompareTo(right.Offset));

        var data = new List<int>(candidates.Count * 5);
        var previousLine = 0;
        var previousCharacter = 0;

        foreach (var candidate in candidates)
        {
            var position = GetPosition(candidate.Offset);
            var deltaLine = position.Line - previousLine;
            var deltaCharacter = deltaLine == 0
                ? position.Character - previousCharacter
                : position.Character;

            data.Add(deltaLine);
            data.Add(deltaCharacter);
            data.Add(candidate.Length);
            data.Add(candidate.Type);
            data.Add(candidate.Modifiers);

            previousLine = position.Line;
            previousCharacter = position.Character;
        }

        return data.ToArray();
    }

    private string? GetImportedModuleDocstring(string moduleName)
    {
        if (!uri.IsFile)
            return null;

        try
        {
            var modulePath = ResolveModuleFile(moduleName);
            if (modulePath is null)
                return null;

            return ExtractLeadingDocstring(File.ReadAllText(modulePath));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExtractLeadingDocstring(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var first = Array.FindIndex(lines, line =>
        {
            var trimmed = line.Trim();
            return trimmed.Length > 0 &&
                   !trimmed.StartsWith("#", StringComparison.Ordinal) &&
                   !trimmed.StartsWith("//", StringComparison.Ordinal);
        });
        if (first < 0)
            return null;

        var openingLine = lines[first].Trim();
        var delimiter = openingLine.StartsWith("\"\"\"", StringComparison.Ordinal)
            ? "\"\"\""
            : openingLine.StartsWith("'''", StringComparison.Ordinal) ? "'''" : null;
        if (delimiter is null)
            return null;

        var content = openingLine[3..];
        var close = content.IndexOf(delimiter, StringComparison.Ordinal);
        if (close >= 0)
            return content[..close].Trim();

        var parts = new List<string>();
        if (content.Length > 0)
            parts.Add(content);

        for (var index = first + 1; index < lines.Length; index++)
        {
            close = lines[index].IndexOf(delimiter, StringComparison.Ordinal);
            if (close >= 0)
            {
                parts.Add(lines[index][..close]);
                return string.Join("\n", parts).Trim();
            }

            parts.Add(lines[index]);
        }

        return string.Join("\n", parts).Trim();
    }

    private string? GetDeclarationDocstring(int declarationOffset)
    {
        var declarationEnd = source.IndexOf('\n', declarationOffset);
        if (declarationEnd < 0)
            return null;

        var cursor = declarationEnd + 1;
        while (cursor < source.Length)
        {
            var lineEnd = source.IndexOf('\n', cursor);
            if (lineEnd < 0)
                lineEnd = source.Length;

            var line = source[cursor..lineEnd].Trim();
            if (line.Length == 0 || line == "{" ||
                line.StartsWith("#", StringComparison.Ordinal) ||
                line.StartsWith("//", StringComparison.Ordinal))
            {
                cursor = lineEnd + 1;
                continue;
            }

            var delimiter = line.StartsWith("\"\"\"", StringComparison.Ordinal)
                ? "\"\"\""
                : line.StartsWith("'''", StringComparison.Ordinal) ? "'''" : null;
            if (delimiter is null)
                return null;

            var content = line[3..];
            var close = content.IndexOf(delimiter, StringComparison.Ordinal);
            if (close >= 0)
                return content[..close].Trim();

            var parts = new List<string>();
            if (content.Length > 0)
                parts.Add(content);

            cursor = lineEnd + 1;
            while (cursor < source.Length)
            {
                lineEnd = source.IndexOf('\n', cursor);
                if (lineEnd < 0)
                    lineEnd = source.Length;

                line = source[cursor..lineEnd];
                close = line.IndexOf(delimiter, StringComparison.Ordinal);
                if (close >= 0)
                {
                    parts.Add(line[..close]);
                    return string.Join("\n", parts).Trim();
                }

                parts.Add(line);
                cursor = lineEnd + 1;
            }

            return string.Join("\n", parts).Trim();
        }

        return null;
    }

    private static int GetSemanticTypeIndex(SharpThonSymbolKind kind) =>
        kind switch
        {
            SharpThonSymbolKind.Function => Array.IndexOf(SemanticTokenTypes, "function"),
            SharpThonSymbolKind.Class => Array.IndexOf(SemanticTokenTypes, "class"),
            SharpThonSymbolKind.Interface => Array.IndexOf(SemanticTokenTypes, "interface"),
            SharpThonSymbolKind.Parameter => Array.IndexOf(SemanticTokenTypes, "parameter"),
            _ => Array.IndexOf(SemanticTokenTypes, "variable")
        };

    private bool IsAsyncDeclaration(int offset)
    {
        var lineStartIndex = offset == 0 ? -1 : masked.LastIndexOf('\n', offset - 1);
        var lineStart = lineStartIndex + 1;
        return Regex.IsMatch(
            masked[lineStart..offset],
            @"\basync\s+def\s*$",
            RegexOptions.CultureInvariant);
    }

    private static bool IsIdentifierCharacter(char value) =>
        char.IsLetterOrDigit(value) || value == '_';
}

internal enum SharpThonSymbolKind { Function, Class, Interface, Variable, Parameter }

internal sealed record SharpThonParameter(string Name, string Type, string? DefaultValue);

internal sealed record SharpThonSymbol(
    string Name,
    SharpThonSymbolKind Kind,
    string ReturnType,
    string Signature,
    int DeclarationOffset,
    IReadOnlyList<SharpThonParameter> Parameters);

internal sealed record BuiltinFunction(string Signature, string ReturnType, string Description);
