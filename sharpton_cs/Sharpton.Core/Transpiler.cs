using System;
using System.Text.RegularExpressions;
using System.Text;
using Sprache;

namespace Sharpton.Core;

public sealed class SharpThonImportException : Exception
{
    public SharpThonImportException(
        string sourceFile,
        int lineNumber,
        string moduleFileName)
        : base($"Imported module '{moduleFileName}' not found.")
    {
        SourceFile = sourceFile;
        LineNumber = lineNumber;
        ImportName = moduleFileName;
    }

    public SharpThonImportException(
        string sourceFile,
        int lineNumber,
        string packageName,
        bool isPackage)
        : base($"Package '{packageName}' does not have an index.spy file")
    {
        SourceFile = sourceFile;
        LineNumber = lineNumber;
        ImportName = packageName;
    }

    public string SourceFile { get; }
    public int LineNumber { get; }
    public string ImportName { get; }
}

public sealed class SharpThonLibraryException : Exception
{
    public SharpThonLibraryException(
        string sourceFile,
        int lineNumber,
        string libraryName)
        : base($"Required library '{libraryName}' is not available.")
    {
        SourceFile = sourceFile;
        LineNumber = lineNumber;
        LibraryName = libraryName;
    }

    public string SourceFile { get; }
    public int LineNumber { get; }
    public string LibraryName { get; }
}

public sealed class SharpThonCircularImportException : Exception
{
    public SharpThonCircularImportException(
        string sourceFile,
        int lineNumber,
        IReadOnlyList<string> cycle)
        : base("Circular import detected.")
    {
        SourceFile = sourceFile;
        LineNumber = lineNumber;
        Cycle = cycle;
    }

    public string SourceFile { get; }
    public int LineNumber { get; }
    public IReadOnlyList<string> Cycle { get; }
}

public class Transpiler
{
    private string? currentClass;
    private string? currentInterface;
    private int currentTypeBraceDepth;
    private int sourceBraceDepth;
    private string? currentSourceFile;

    // Prevents circular imports:
    // A -> B -> A
    private readonly HashSet<string> visitedModules = new();

    // Keeps track of modules currently being expanded.
    private readonly HashSet<string> modulesInProgress = new();

    // Ordered DFS path for the modules currently being expanded. A HashSet
    // can detect a back edge, while this list lets us report the full cycle.
    private readonly List<string> importPath = new();

    private readonly HashSet<string> _userDefinedFunctions = new(StringComparer.Ordinal);

    // Python-style compatibility libraries requested by the source file.
    // Names are rewritten to internal C# facade classes and emitted once per
    // top-level transpilation.
    private readonly HashSet<string> requiredLibraries =
        new(StringComparer.Ordinal);

    // True when the source uses one or more core Python-like built-in functions.
    private bool usesBuiltins;

    // In-memory module cache. The key is the normalized physical module path.
    // Cached modules are reused by subsequent TranspileFile calls while the
    // source file metadata is unchanged. This is especially useful for long-
    // lived hosts such as the future LSP server.
    private readonly Dictionary<string, ModuleCacheEntry> moduleCache =
        new(StringComparer.Ordinal);

    private sealed class ModuleCacheEntry
    {
        public required string ClassName { get; init; }
        public required string Body { get; init; }

        // The cached result includes the module itself and every nested module
        // that was embedded in its generated body. A cache hit is valid only
        // while all of those source files keep the same metadata.
        public required Dictionary<string, ModuleFileStamp> SourceFiles { get; init; }
    }

    private sealed class ModuleFileStamp
    {
        public required DateTime LastWriteTimeUtc { get; init; }
        public required long Length { get; init; }
    }

    public string TranspileFile(string filepath)
    {
        currentSourceFile = Path.GetFullPath(filepath);
        InitializeImportTracking(filepath);

        var spCode = File.ReadAllText(filepath);
        var (processedCode, moduleBodies) = ProcessImports(
            spCode,
            allowUsingStatements: true,
            sourceFile: filepath
        );

        currentSourceFile = Path.GetFullPath(filepath);
        var mainCode = Transpile(processedCode);

        if (moduleBodies.Count == 0)
        {
            var onlyMain = new StringBuilder(mainCode);
            AppendRuntimeHelpers(onlyMain, mainCode);
            AppendRequiredLibraryBodies(onlyMain);
            return onlyMain.ToString();
        }

        var lines = mainCode.Split('\n');
        var usingLines = new List<string>();
        var nonUsingLines = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if ((trimmed.StartsWith("using ", StringComparison.Ordinal) ||
             trimmed.StartsWith("global using ", StringComparison.Ordinal)))
                usingLines.Add(line);
            else
                nonUsingLines.Add(line);
        }

        // C# global using directives must precede every ordinary using.
        usingLines = usingLines
            .OrderBy(line => line.TrimStart().StartsWith("global using ", StringComparison.Ordinal) ? 0 : 1)
            .ToList();

        // Remove the generated top-level main() call if one exists.
        nonUsingLines = nonUsingLines
            .Where(line => !Regex.IsMatch(line.Trim(), @"^main\(\);\s*$"))
            .ToList();

        var split = SplitTopLevelProgramCode(nonUsingLines);

        // A user-defined `main` is kept as a normal member.
        // Otherwise we create a synthetic main() containing top-level statements.
        bool hasUserMain = split.MemberLines.Any(line =>
            Regex.IsMatch(
                line.Trim(),
                @"^(?:(?:public|private|protected|static|async)\s+)*(?:void|Task(?:<[^>]+>)?)\s+main\s*\("
            ));

        bool userMainIsAsync = split.MemberLines.Any(line =>
            Regex.IsMatch(
                line.Trim(),
                @"\basync\b.*\bTask\b.*\bmain\s*\("
            ));

        bool mainIsAsync = hasUserMain
            ? userMainIsAsync
            : split.MainLines.Any(line =>
                Regex.IsMatch(line, @"\bawait\b"));

        var result = new StringBuilder();
        result.AppendLine(string.Join("\n", usingLines));

        // Entry point for top-level SharpThon statements.
        result.AppendLine(mainIsAsync
            ? "SharpThonProgram.main().GetAwaiter().GetResult();"
            : "SharpThonProgram.main();");
        result.AppendLine("public static class SharpThonProgram");
        result.AppendLine("{");

        if (!hasUserMain)
        {
            result.AppendLine(mainIsAsync
                ? "public static async Task main()"
                : "public static void main()");
            result.AppendLine("{");
            result.AppendLine(string.Join("\n", split.MainLines));
            result.AppendLine("}");
        }

        foreach (var memberLine in split.MemberLines)
        {
            var line = memberLine;
            if (Regex.IsMatch(
                    line.Trim(),
                    @"^(?:(?:public|private|protected)\s+)?static\s+(?:(?:async)\s+)?(?:void|Task(?:<[^>]+>)?)\s+main\s*\("))
            {
                line = Regex.Replace(
                    line,
                    @"^(\s*)(?:(?:public|private|protected)\s+)?static\s+",
                    "$1public static "
                );
            }

            result.AppendLine(line);
        }

        result.AppendLine("}");
        // 4. modules
        if (moduleBodies.Count > 0)
        {
            result.AppendLine("\n// --- Imported Modules ---\n");
            result.AppendLine(string.Join("\n\n", moduleBodies));
        }

        result.AppendLine();
        var emittedModuleCode = mainCode + "\n" + string.Join("\n", moduleBodies);
        AppendRuntimeHelpers(result, emittedModuleCode);
        AppendRequiredLibraryBodies(result);

        return result.ToString();
    }

    public (string Code, List<int> SourceLineNumbers) TranspileFileWithMapping(string filepath)
    {
        currentSourceFile = Path.GetFullPath(filepath);
        InitializeImportTracking(filepath);

        var spCode = File.ReadAllText(filepath);
        var (processedCode, moduleBodies) = ProcessImports(
            spCode,
            allowUsingStatements: true,
            sourceFile: filepath
        );

        currentSourceFile = Path.GetFullPath(filepath);
        var result = TranspileWithMapping(processedCode);
        var mainCode = result.Code;
        var sourceLineNumbers = result.SourceLineNumbers;

        if (moduleBodies.Count == 0)
        {
            var noModuleCode = new List<string>(mainCode.Split('\n'));
            var noModuleSources = new List<int>(sourceLineNumbers);

            AppendRuntimeHelperLines(
                noModuleCode,
                noModuleSources,
                mainCode
            );

            AppendRequiredLibraryLines(noModuleCode, noModuleSources);
            return (string.Join("\n", noModuleCode), noModuleSources);
        }

        var usingPairs = new List<(string Line, int Source)>();
        var nonUsingPairs = new List<(string Line, int Source)>();

        var lines = mainCode.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if ((trimmed.StartsWith("using ", StringComparison.Ordinal) ||
             trimmed.StartsWith("global using ", StringComparison.Ordinal)))
                usingPairs.Add((line, sourceLineNumbers[i]));
            else if (!Regex.IsMatch(trimmed, @"^main\(\);\s*$"))
                nonUsingPairs.Add((line, sourceLineNumbers[i]));
        }

        // Keep global using directives ahead of normal using directives while
        // retaining their original source-line mapping.
        usingPairs = usingPairs
            .OrderBy(pair => pair.Line.TrimStart().StartsWith("global using ", StringComparison.Ordinal) ? 0 : 1)
            .ToList();

        var pairSplit = SplitTopLevelProgramCodeWithMapping(nonUsingPairs);
        bool hasUserMain = pairSplit.MemberLines.Any(pair =>
            Regex.IsMatch(
                pair.Line.Trim(),
                @"^(?:(?:public|private|protected|static|async)\s+)*(?:void|Task(?:<[^>]+>)?)\s+main\s*\("
            ));

        bool userMainIsAsync = pairSplit.MemberLines.Any(pair =>
            Regex.IsMatch(
                pair.Line.Trim(),
                @"\basync\b.*\bTask\b.*\bmain\s*\("
            ));

        bool mainIsAsync = hasUserMain
            ? userMainIsAsync
            : pairSplit.MainLines.Any(pair =>
                Regex.IsMatch(pair.Line, @"\bawait\b"));

        var newCode = new List<string>();
        var newSourceLines = new List<int>();

        newCode.AddRange(usingPairs.Select(x => x.Line));
        newSourceLines.AddRange(usingPairs.Select(x => x.Source));

        newCode.Add(mainIsAsync
            ? "SharpThonProgram.main().GetAwaiter().GetResult();"
            : "SharpThonProgram.main();");
        newSourceLines.Add(1);
        newCode.Add("public static class SharpThonProgram");
        newSourceLines.Add(1);
        newCode.Add("{");
        newSourceLines.Add(1);

        if (!hasUserMain)
        {
            newCode.Add(mainIsAsync
                ? "public static async Task main()"
                : "public static void main()");
            newSourceLines.Add(1);
            newCode.Add("{");
            newSourceLines.Add(1);
            newCode.AddRange(pairSplit.MainLines.Select(x => x.Line));
            newSourceLines.AddRange(pairSplit.MainLines.Select(x => x.Source));
            newCode.Add("}");
            newSourceLines.Add(1);
        }

        foreach (var pair in pairSplit.MemberLines)
        {
            var line = pair.Line;
            if (Regex.IsMatch(
                    line.Trim(),
                    @"^(?:(?:public|private|protected)\s+)?static\s+(?:(?:async)\s+)?(?:void|Task(?:<[^>]+>)?)\s+main\s*\("))
            {
                line = Regex.Replace(
                    line,
                    @"^(\s*)(?:(?:public|private|protected)\s+)?static\s+",
                    "$1public static "
                );
            }

            newCode.Add(line);
            newSourceLines.Add(pair.Source);
        }

        newCode.Add("}");
        newSourceLines.Add(1);

        // modules
        if (moduleBodies.Count > 0)
        {
            newCode.Add("");
            newSourceLines.Add(1);
            newCode.Add("// --- Imported Modules ---");
            newSourceLines.Add(1);
            newCode.AddRange(moduleBodies);
            // For simplicity, set module lines to 1
            for (int i = 0; i < moduleBodies.Count; i++)
                newSourceLines.Add(1);
        }

        var emittedModuleCode = mainCode + "\n" + string.Join("\n", moduleBodies);
        AppendRuntimeHelperLines(
            newCode,
            newSourceLines,
            emittedModuleCode
        );

        AppendRequiredLibraryLines(newCode, newSourceLines);

        return (string.Join("\n", newCode), newSourceLines);
    }


    private string ProcessRequiredLibraries(string spCode)
    {
        var lines = spCode.Split('\n');
        var sanitizedLines = SanitizeComments(spCode).Split('\n');
        var output = new List<string>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var trimmed = sanitizedLines[lineIndex].Trim();
            var match = RequiredImportRegex.Match(trimmed);

            if (!match.Success)
            {
                output.Add(line);
                continue;
            }

            var items = match.Groups[1].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var parsedItems = new List<(string Name, string ReferenceName)>();
            var allKnown = true;

            foreach (var rawItem in items)
            {
                var aliasMatch = Regex.Match(
                    rawItem,
                    @"^(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*)$"
                );

                var name = aliasMatch.Success
                    ? aliasMatch.Groups["name"].Value
                    : rawItem;
                var referenceName = aliasMatch.Success
                    ? aliasMatch.Groups["alias"].Value
                    : name;

                if (!SharpThonLibraries.IsSupported(name))
                {
                    allKnown = false;
                    break;
                }

                parsedItems.Add((name, referenceName));
            }

            if (!allKnown)
            {
                var unsupportedLibrary = items
                    .Select(rawItem =>
                    {
                        var aliasMatch = Regex.Match(
                            rawItem,
                            @"^(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+as\s+[A-Za-z_][A-Za-z0-9_]*$"
                        );
                        return aliasMatch.Success
                            ? aliasMatch.Groups["name"].Value
                            : rawItem;
                    })
                    .First(name => !SharpThonLibraries.IsSupported(name));

                throw new SharpThonLibraryException(
                    currentSourceFile ?? "",
                    lineIndex + 1,
                    unsupportedLibrary
                );
            }

            foreach (var item in parsedItems)
            {
                required.Add(SharpThonLibraries.NormalizeName(item.Name));
                aliases[item.ReferenceName] = SharpThonLibraries.NormalizeName(item.Name);
            }

            // `require` lines are consumed, but the line itself must remain as
            // an empty placeholder so source-line numbers stay aligned with the
            // original file (used by the CLI error mapper and the LSP).
            var requireCommentIndex = FindCommentStart(line);

            output.Add(requireCommentIndex >= 0
                ? line[requireCommentIndex..]
                : "");
        }

        foreach (var name in required)
            requiredLibraries.Add(name);

        var processed = string.Join("\n", output);

        foreach (var (referenceName, libraryName) in aliases)
        {
            processed = ReplaceOutsideStringsAndComments(
                processed,
                $@"\b{Regex.Escape(referenceName)}\.",
                $"{SharpThonLibraries.GetClassName(libraryName)}."
            );
        }

        // Common Python idiom: re.match(...).group().
        // The Python expression is safe when the match is known to succeed;
        // use C#'s null-forgiving operator here to avoid a nullable warning
        // without changing the runtime null behavior for other expressions.
        processed = ReplaceOutsideStringsAndComments(
            processed,
            @"(\bSharpThonRe\.match\((?:[^()]|\([^()]*\))*\))\.group\(",
            "$1!.group("
        );

        return processed;
    }

    private static readonly Dictionary<string, string> BuiltInFunctions =
        new(StringComparer.Ordinal)
        {
            ["len"] = "len",
            ["type"] = "type",
            ["str"] = "str",
            ["int"] = "Int",
            ["float"] = "Float",
            ["bool"] = "Bool",
            ["range"] = "range",
            ["enumerate"] = "enumerate",
            ["zip"] = "zip",
            ["sorted"] = "sorted",
            ["reversed"] = "reversed",
            ["min"] = "min",
            ["max"] = "max",
            ["sum"] = "sum",
            ["any"] = "any",
            ["all"] = "all",
            ["map"] = "map",
            ["filter"] = "filter",
            ["list"] = "list",
            ["tuple"] = "tuple",
            ["dict"] = "dict",
            ["set"] = "set"
        };

    private static readonly Dictionary<string, string> PythonMethodAliases =
        new(StringComparer.Ordinal)
        {
            // Strings
            ["upper"] = "ToUpper",
            ["lower"] = "ToLower",
            ["strip"] = "Trim",
            ["lstrip"] = "TrimStart",
            ["rstrip"] = "TrimEnd",
            ["startswith"] = "StartsWith",
            ["endswith"] = "EndsWith",
            ["find"] = "IndexOf",
            ["rfind"] = "LastIndexOf",
            ["index"] = "IndexOf",
            ["split"] = "Split",
            ["replace"] = "Replace",
            ["format"] = "Format",

            // Lists / collections
            ["append"] = "Add",
            ["extend"] = "AddRange",
            ["insert"] = "Insert",
            ["remove"] = "Remove",
            ["sort"] = "Sort",
            ["reverse"] = "Reverse",
            ["clear"] = "Clear"
        };

    private static bool ContainsBuiltInCalls(string code)
    {
        foreach (var line in code.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("public def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("private def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("protected def ", StringComparison.Ordinal) ||
                trimmed.StartsWith("static def ", StringComparison.Ordinal))
                continue;

            // `set(value) { ... }` is a property accessor, not a builtin call.
            if (Regex.IsMatch(trimmed, @"^set\s*\(\s*value\s*\)\s*\{"))
                continue;

            foreach (var name in BuiltInFunctions.Keys)
            {
                if (Regex.IsMatch(line, $@"(?<![A-Za-z0-9_\.]){Regex.Escape(name)}\s*\("))
                    return true;
            }
        }

        return false;
    }

    private static string RewriteBuiltInCalls(string code)
    {
        foreach (var name in BuiltInFunctions.Keys)
        {
            code = Regex.Replace(
                code,
                $@"(?<![A-Za-z0-9_\.]){Regex.Escape(name)}(?=\s*\()",
                match =>
                {
                    if (IsInsideString(code, match.Index))
                        return match.Value;

                    var lineStart = code.LastIndexOf('\n', Math.Max(0, match.Index - 1));
                    var lineText = code[(lineStart + 1)..];
                    var trimmedLineText = lineText.TrimStart();

                    // `set(value) {` is a property accessor, not a builtin call.
                    if (Regex.IsMatch(trimmedLineText, @"^set\s*\(\s*value\s*\)\s*\{"))
                        return match.Value;

                    var prefix = code[..match.Index].TrimEnd();
                    if (prefix.EndsWith("def", StringComparison.Ordinal))
                        return match.Value;

                    return $"SharpThonBuiltins.{BuiltInFunctions[name]}";
                }
            );
        }

        return code;
    }

    private static string GetSharpThonBuiltinsBody() => """
public static class SharpThonBuiltins
{
    public static int len(object? value)
    {
        if (value is null)
            throw new System.ArgumentException("object of type 'NoneType' has no len()");
        if (value is string text) return text.Length;
        if (value is System.Collections.ICollection collection) return collection.Count;
        if (value is System.Array array) return array.Length;
        if (value is System.Collections.IEnumerable enumerable)
            return enumerable.Cast<object?>().Count();
        throw new System.ArgumentException("object has no len()");
    }

    public static string type(object? value) => value switch
    {
        null => "<class 'NoneType'>",
        bool => "<class 'bool'>",
        byte or sbyte or short or ushort or int or uint or long or ulong => "<class 'int'>",
        float or double or decimal => "<class 'float'>",
        string => "<class 'str'>",
        SharpThonTuple => "<class 'tuple'>",
        System.Collections.IDictionary => "<class 'dict'>",
        System.Collections.Generic.ISet<object?> => "<class 'set'>",
        System.Collections.IEnumerable => "<class 'list'>",
        _ => $"<class '{value.GetType().Name}'>"
    };

    public static string str(object? value) => FormatValue(value);

    private static string FormatValue(object? value)
    {
        if (value is null) return "None";
        if (value is string text) return text;
        if (value is bool b) return b ? "True" : "False";
        if (value is System.Collections.IDictionary dictionary)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (System.Collections.DictionaryEntry entry in dictionary)
                parts.Add($"{FormatValue(entry.Key)}: {FormatValue(entry.Value)}");
            return "{" + string.Join(", ", parts) + "}";
        }
        if (value is System.Collections.IEnumerable enumerable && value is not byte[])
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var item in enumerable) parts.Add(FormatValue(item));
            return "[" + string.Join(", ", parts) + "]";
        }
        return value.ToString() ?? "None";
    }

    public static int Int(object? value)
    {
        if (value is null) return 0;
        if (value is bool b) return b ? 1 : 0;
        if (value is string text)
            return System.Int32.Parse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
        return System.Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static double Float(object? value)
    {
        if (value is null) return 0.0;
        if (value is bool b) return b ? 1.0 : 0.0;
        if (value is string text)
            return System.Double.Parse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        return System.Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static bool Bool(object? value)
    {
        if (value is null) return false;
        if (value is string text) return text.Length > 0;
        if (value is System.Collections.ICollection collection) return collection.Count > 0;
        if (value is System.Collections.IEnumerable enumerable) return enumerable.Cast<object?>().Any();
        return value switch
        {
            bool b => b,
            byte x => x != 0,
            sbyte x => x != 0,
            short x => x != 0,
            ushort x => x != 0,
            int x => x != 0,
            uint x => x != 0,
            long x => x != 0,
            ulong x => x != 0,
            float x => x != 0 && !float.IsNaN(x),
            double x => x != 0 && !double.IsNaN(x),
            decimal x => x != 0,
            _ => true
        };
    }

    public static System.Collections.Generic.List<int> range(long stop) => RangeCore(0, stop, 1);
    public static System.Collections.Generic.List<int> range(long start, long stop) => RangeCore(start, stop, 1);
    public static System.Collections.Generic.List<int> range(long start, long stop, long step) => RangeCore(start, stop, step);

    private static System.Collections.Generic.List<int> RangeCore(long start, long stop, long step)
    {
        if (step == 0) throw new System.ArgumentException("range() arg 3 must not be zero");
        var result = new System.Collections.Generic.List<int>();
        if (step > 0)
        {
            for (var value = start; value < stop; value += step)
            {
                result.Add(checked((int)value));
                if (value > long.MaxValue - step) break;
            }
        }
        else
        {
            for (var value = start; value > stop; value += step)
            {
                result.Add(checked((int)value));
                if (value < long.MinValue - step) break;
            }
        }
        return result;
    }

    public static System.Collections.Generic.List<SharpThonTuple> enumerate(object? iterable, long start = 0)
    {
        EnsureEnumerable(iterable, nameof(enumerate));
        var result = new System.Collections.Generic.List<SharpThonTuple>();
        var index = start;
        foreach (var item in (System.Collections.IEnumerable)iterable!)
            result.Add(new SharpThonTuple(index++, item));
        return result;
    }

    public static System.Collections.Generic.List<SharpThonTuple> zip(params object?[] iterables)
    {
        if (iterables.Length == 0) return new System.Collections.Generic.List<SharpThonTuple>();
        var enumerators = iterables.Select(x =>
        {
            EnsureEnumerable(x, nameof(zip));
            return ((System.Collections.IEnumerable)x!).GetEnumerator();
        }).ToArray();
        var result = new System.Collections.Generic.List<SharpThonTuple>();
        try
        {
            while (enumerators.All(e => e.MoveNext()))
                result.Add(new SharpThonTuple(enumerators.Select(e => e.Current).ToArray()));
        }
        finally
        {
            foreach (var enumerator in enumerators) (enumerator as IDisposable)?.Dispose();
        }
        return result;
    }

    public static List<T> sorted<T>(IEnumerable<T> iterable, bool reverse = false)
    {
        var result = iterable.ToList();
        result.Sort(Comparer<T>.Default);
        if (reverse) result.Reverse();
        return result;
    }

    public static List<T> reversed<T>(IEnumerable<T> iterable)
    {
        var result = iterable.ToList();
        result.Reverse();
        return result;
    }

    public static dynamic min(dynamic values)
    {
        EnsureEnumerable(values, nameof(min));
        var items = ((System.Collections.IEnumerable)values).Cast<object?>().ToList();
        if (items.Count == 0) throw new System.InvalidOperationException("min() arg is an empty sequence");
        return items.Aggregate((a, b) => Compare(a, b) <= 0 ? a : b)!;
    }

    public static dynamic min(object? first, object? second, params object?[] rest)
    {
        dynamic result = Compare(first, second) <= 0 ? first : second;
        foreach (var item in rest)
            if (Compare(item, result) < 0) result = item;
        return result!;
    }

    public static dynamic max(dynamic values)
    {
        EnsureEnumerable(values, nameof(max));
        var items = ((System.Collections.IEnumerable)values).Cast<object?>().ToList();
        if (items.Count == 0) throw new System.InvalidOperationException("max() arg is an empty sequence");
        return items.Aggregate((a, b) => Compare(a, b) >= 0 ? a : b)!;
    }

    public static dynamic max(object? first, object? second, params object?[] rest)
    {
        dynamic result = Compare(first, second) >= 0 ? first : second;
        foreach (var item in rest)
            if (Compare(item, result) > 0) result = item;
        return result!;
    }

    public static dynamic sum(dynamic values, object? start = null)
    {
        EnsureEnumerable(values, nameof(sum));
        dynamic total = start ?? 0;
        // `item` is statically typed as object, so it must be converted to
        // dynamic before `+=` can bind against the runtime type of `total`.
        foreach (var item in (System.Collections.IEnumerable)values) total += (dynamic)item!;
        return total;
    }

    public static bool any(dynamic values)
    {
        EnsureEnumerable(values, nameof(any));
        foreach (var item in (System.Collections.IEnumerable)values) if (Bool(item)) return true;
        return false;
    }

    public static bool all(dynamic values)
    {
        EnsureEnumerable(values, nameof(all));
        foreach (var item in (System.Collections.IEnumerable)values) if (!Bool(item)) return false;
        return true;
    }

    public static List<dynamic> map(Delegate function, params object?[] iterables)
    {
        if (iterables.Length == 0) return new List<dynamic>();
        var enums = iterables.Select(x =>
        {
            EnsureEnumerable(x, nameof(map));
            return ((System.Collections.IEnumerable)x!).GetEnumerator();
        }).ToArray();
        var result = new List<dynamic>();
        try
        {
            while (enums.All(e => e.MoveNext()))
                result.Add(function.DynamicInvoke(enums.Select(e => e.Current).ToArray()));
        }
        finally
        {
            foreach (var enumerator in enums) (enumerator as IDisposable)?.Dispose();
        }
        return result;
    }

    public static List<dynamic> filter(Delegate function, object? iterable)
    {
        EnsureEnumerable(iterable, nameof(filter));
        var result = new List<dynamic>();
        foreach (var item in (System.Collections.IEnumerable)iterable!)
            if (Bool(function.DynamicInvoke(item))) result.Add(item);
        return result;
    }

    public static List<dynamic> list(object? iterable = null)
    {
        if (iterable is null) return new List<dynamic>();
        if (iterable is string text) return text.Select(c => (dynamic)c.ToString()).ToList();
        EnsureEnumerable(iterable, nameof(list));
        return ((System.Collections.IEnumerable)iterable!).Cast<object?>().Select(x => (dynamic)x!).ToList();
    }

    public static Dictionary<object, object?> dict(object? iterable = null)
    {
        var result = new Dictionary<object, object?>();
        if (iterable is null) return result;
        if (iterable is System.Collections.IDictionary dictionary)
        {
            foreach (System.Collections.DictionaryEntry entry in dictionary) result[entry.Key] = entry.Value;
            return result;
        }
        EnsureEnumerable(iterable, nameof(dict));
        foreach (var item in (System.Collections.IEnumerable)iterable!)
        {
            var pair = item as SharpThonTuple;
            if (pair == null || pair.Count != 2)
                throw new System.ArgumentException("dictionary update sequence element has length other than 2");
            result[pair[0]!] = pair[1];
        }
        return result;
    }

    public static HashSet<object?> set(object? iterable = null)
    {
        if (iterable is null) return new HashSet<object?>();
        EnsureEnumerable(iterable, nameof(set));
        return new HashSet<object?>(((System.Collections.IEnumerable)iterable!).Cast<object?>());
    }

    public static SharpThonTuple tuple(object? iterable = null)
    {
        if (iterable is null) return new SharpThonTuple();
        if (iterable is SharpThonTuple existing) return existing;
        if (iterable is string text) return new SharpThonTuple(text.Select(c => (object)c.ToString()).ToArray());
        EnsureEnumerable(iterable, nameof(tuple));
        return new SharpThonTuple(((System.Collections.IEnumerable)iterable!).Cast<object?>().ToArray());
    }

    private static void EnsureEnumerable(object? value, string function)
    {
        if (value is not System.Collections.IEnumerable)
            throw new System.ArgumentException($"{function}() argument must be iterable");
    }

    private static int Compare(object? left, object? right)
    {
        if (left is null && right is null) return 0;
        if (left is null) return -1;
        if (right is null) return 1;
        if (left is System.IComparable comparable) return comparable.CompareTo(right);
        return string.CompareOrdinal(str(left), str(right));
    }
}

""";

    private void AppendRuntimeHelpers(StringBuilder builder, string generatedCode)
    {
        if (!NeedsSharpThonRuntime(generatedCode) &&
            !usesBuiltins &&
            !NeedsSharpThonTuple(generatedCode))
            return;

        if (NeedsSharpThonRuntime(generatedCode))
        {
            builder.AppendLine(GetSharpThonRuntimeBody());
            builder.AppendLine();
        }

        if (usesBuiltins)
        {
            builder.AppendLine(GetSharpThonBuiltinsBody());
            builder.AppendLine();
        }

        // Runtime and built-in compatibility code both depend on SharpThonTuple.
        if (NeedsSharpThonTuple(generatedCode) ||
            usesBuiltins)
        {
            builder.AppendLine(GetSharpThonTupleBody());
        }
    }

    private void AppendRuntimeHelperLines(
        List<string> output,
        List<int> sourceLines,
        string generatedCode)
    {
        var builder = new StringBuilder();
        AppendRuntimeHelpers(builder, generatedCode);
        foreach (var line in builder.ToString().Split('\n'))
        {
            output.Add(line);
            sourceLines.Add(1);
        }
    }

    private static bool NeedsSharpThonRuntime(string generatedCode) =>
        generatedCode.Contains("SharpThonRuntime.", StringComparison.Ordinal);

    private static bool NeedsSharpThonTuple(string generatedCode) =>
        generatedCode.Contains("SharpThonTuple", StringComparison.Ordinal);

    private static string GetSharpThonRuntimeBody() => """
public static class SharpThonRuntime
{
    public static string Format(object? value)
    {        if (value is null) return "None";
        if (value is string text) return text;
        if (value is bool b) return b ? "True" : "False";
        if (value.GetType().Name == "SharpThonTuple") return value.ToString() ?? "None";
        if (value is System.Collections.Generic.ISet<object?> set)
        {
            if (set.Count == 0) return "set()";
            return "{" + string.Join(", ", set.Select(Format)) + "}";
        }

        if (value is System.Collections.IDictionary dictionary)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (System.Collections.DictionaryEntry entry in dictionary)
                parts.Add("\"" + Format(entry.Key) + "\": " + Format(entry.Value));
            return "{" + string.Join(", ", parts) + "}";
        }

        if (value is System.Collections.IEnumerable enumerable && value is not byte[])
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var item in enumerable) parts.Add(Format(item));
            return "[" + string.Join(", ", parts) + "]";
        }

        return value.ToString() ?? "None";
    }

    public static string FormatArgs(params object?[] values)
    {
        if (values.Length == 0) return "";
        return string.Join(" ", values.Select(Format));
    }

    // Python-style iteration:
    //   - dictionaries yield their keys
    //   - strings yield characters as strings
    //   - every other sequence enumerates its items
    public static System.Collections.Generic.IEnumerable<T> Iterate<T>(
        System.Collections.Generic.IEnumerable<T> source) => source;

    public static System.Collections.Generic.IEnumerable<string> Iterate(
        string source) => source.Select(c => c.ToString());

    public static System.Collections.Generic.IEnumerable<K> Iterate<K, V>(
        System.Collections.Generic.Dictionary<K, V> source)
        where K : notnull => source.Keys;

    public static System.Collections.Generic.IEnumerable<object?> Iterate(
        System.Collections.IDictionary source)
    {
        foreach (var key in source.Keys)
            yield return key;
    }

    public static System.Collections.Generic.IEnumerable<object?> Iterate(
        System.Collections.IEnumerable source)
    {
        foreach (var item in source)
            yield return item;
    }

    // Python `in` / `not in`.
    public static bool Contains(object? container, object? item)
    {
        if (container is null) return false;

        if (container is string text)
            return text.Contains(item?.ToString() ?? "", System.StringComparison.Ordinal);

        if (container is System.Collections.IDictionary dictionary)
            return dictionary.Contains(item!);

        if (container is System.Collections.IEnumerable enumerable)
        {
            foreach (var value in enumerable)
                if (object.Equals(value, item)) return true;
        }

        return false;
    }
}
""";

    private static string GetSharpThonTupleBody() => """
public sealed class SharpThonTuple : System.Collections.Generic.IReadOnlyList<object?>
{
    private readonly object?[] _items;
    public SharpThonTuple(params object?[] items) => _items = items ?? System.Array.Empty<object?>();
    public object? this[int index] => _items[index];
    public int Count => _items.Length;
    public System.Collections.Generic.IEnumerator<object?> GetEnumerator() => ((System.Collections.Generic.IEnumerable<object?>)_items).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _items.GetEnumerator();
    public override string ToString() =>
        "(" + string.Join(", ", _items.Select(FormatValue)) +
        (_items.Length == 1 ? "," : "") + ")";

    private static string FormatValue(object? value)
    {
        if (value is null) return "None";
        if (value is string text) return text;
        if (value is bool b) return b ? "True" : "False";
        return value.ToString() ?? "None";
    }
}
""";

    private void AppendRequiredLibraryBodies(StringBuilder builder)
    {
        var lines = new List<string>();
        var sourceLines = new List<int>();
        AppendRequiredLibraryLines(lines, sourceLines);
        if (lines.Count == 0)
            return;

        builder.AppendLine();
        builder.AppendLine("// --- Required Libraries ---");
        builder.AppendLine(string.Join("\n", lines));
    }

    private void AppendRequiredLibraryLines(
        List<string> output,
        List<int> sourceLines)
    {
        foreach (var library in SharpThonLibraries.Order)
        {
            if (!requiredLibraries.Contains(library))
                continue;

            var body = SharpThonLibraries.GetBody(library);
            foreach (var line in body.Split('\n'))
            {
                output.Add(line);
                sourceLines.Add(1);
            }

            output.Add("");
            sourceLines.Add(1);
        }
    }

    private static readonly Regex RequiredImportRegex =
        new(
            @"^require\s+((?:[A-Za-z_][A-Za-z0-9_]*(?:\s+as\s+[A-Za-z_][A-Za-z0-9_]*)?)(?:\s*,\s*(?:[A-Za-z_][A-Za-z0-9_]*(?:\s+as\s+[A-Za-z_][A-Za-z0-9_]*)?))*)$",
            RegexOptions.Multiline
        );

    // IMPORTS

    private void InitializeImportTracking(string filepath)
    {
        visitedModules.Clear();
        modulesInProgress.Clear();
        importPath.Clear();
        requiredLibraries.Clear();
        usesBuiltins = false;
        currentClass = null;
        currentInterface = null;
        currentTypeBraceDepth = -1;
        sourceBraceDepth = 0;

        // The entry file must be part of the DFS path as well. Otherwise
        // a.spy -> b.spy -> a.spy would not be detected until too late.
        var rootPath = Path.GetFullPath(filepath);
        modulesInProgress.Add(rootPath);
        importPath.Add(rootPath);
    }

    private sealed class ImportSpec
    {
        public required string Path { get; init; }
        public string? Alias { get; init; }
    }

    private sealed class FromImportSpec
    {
        public required string Name { get; init; }
        public string? Alias { get; init; }
    }

    private sealed class FromImportBinding
    {
        public required string LocalName { get; init; }
        public required string QualifiedName { get; init; }
    }

    private (string processedCode, List<string> moduleBodies)
        ProcessImports(
            string spCode,
            bool allowUsingStatements,
            string sourceFile)
    {
        var moduleBodies = new List<string>();
        var sanitizedCode = SanitizeComments(spCode);
        var moduleMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var moduleReferenceMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var moduleUsingMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        var generatedClassByModulePath = new Dictionary<string, string>(StringComparer.Ordinal);
        var fromImportBindings = new List<FromImportBinding>();

        // Imports are resolved relative to the file that contains the import.
        // This is important for nested modules: moduleA/index.spy should resolve
        // ../utils/math from moduleA/, not from the entry file's directory.
        var importingDirectory =
            Path.GetDirectoryName(Path.GetFullPath(sourceFile))!;

        string EnsureModuleLoaded(
            string moduleName,
            string? alias,
            int matchIndex)
        {
            var isRelative = IsRelativeImport(moduleName);
            var moduleReferenceName =
                alias ?? GetModuleReferenceName(moduleName);

            var modulePath = ResolveModulePath(
                importingDirectory,
                moduleName,
                out var isPackage
            );

            if (!File.Exists(modulePath))
            {
                var importErrorLineNumber =
                    spCode[..matchIndex].Count(c => c == '\n') + 1;

                if (isPackage)
                {
                    throw new SharpThonImportException(
                        sourceFile,
                        importErrorLineNumber,
                        moduleName,
                        isPackage: true
                    );
                }

                throw new SharpThonImportException(
                    sourceFile,
                    importErrorLineNumber,
                    moduleName + (isRelative ? "" : ".spy")
                );
            }

            string uniqueClassName;

            // Reuse one generated class for the same physical module.
            if (generatedClassByModulePath.TryGetValue(
                    modulePath,
                    out var existingClassName))
            {
                uniqueClassName = existingClassName;
            }
            else
            {
                uniqueClassName = ToPascalCase(moduleReferenceName);

                var collisionIndex = 2;
                var candidate = uniqueClassName;
                while (generatedClassByModulePath.Values.Contains(
                    candidate,
                    StringComparer.Ordinal))
                {
                    candidate = ToPascalCase(
                        $"{moduleReferenceName}_{collisionIndex++}"
                    );
                }

                uniqueClassName = candidate;
                generatedClassByModulePath[modulePath] = uniqueClassName;
            }

            moduleMap[moduleName] = uniqueClassName;
            moduleReferenceMap[moduleName] = moduleReferenceName;
            moduleUsingMap[moduleName] = alias == null;

            var lineNumber =
                spCode[..matchIndex].Count(c => c == '\n') + 1;

            if (modulesInProgress.Contains(modulePath))
            {
                var cycleStart = importPath.IndexOf(modulePath);
                var cycle = importPath
                    .Skip(cycleStart)
                    .Append(modulePath)
                    .Select(path => Path.GetFileName(path)!)
                    .ToList();

                throw new SharpThonCircularImportException(
                    sourceFile,
                    lineNumber,
                    cycle
                );
            }

            if (!visitedModules.Contains(modulePath))
            {
                var visitedBeforeModule = new HashSet<string>(visitedModules);
                visitedModules.Add(modulePath);

                // Reuse a previously transpiled module when the module and
                // all nested modules embedded in its cached body are unchanged.
                // Circular-import checks intentionally happen before this
                // lookup so caching can never hide a cycle.
                if (moduleCache.TryGetValue(modulePath, out var cached) &&
                    IsModuleCacheValid(cached) &&
                    !generatedClassByModulePath.Values.Contains(
                        cached.ClassName,
                        StringComparer.Ordinal
                    ))
                {
                    uniqueClassName = cached.ClassName;
                    moduleMap[moduleName] = uniqueClassName;
                    moduleReferenceMap[moduleName] = moduleReferenceName;
                    moduleUsingMap[moduleName] = alias == null;

                    // The cached body may contain nested module classes too.
                    // Mark every source file represented by that body as
                    // visited so a later direct import cannot emit duplicates.
                    foreach (var cachedPath in cached.SourceFiles.Keys)
                        visitedModules.Add(cachedPath);

                    if (!string.IsNullOrWhiteSpace(cached.Body))
                        moduleBodies.Add(cached.Body);

                    return uniqueClassName;
                }

                modulesInProgress.Add(modulePath);
                importPath.Add(modulePath);

                try
                {
                    var body = TranspileModule(modulePath, uniqueClassName);

                    var cachedSourceFiles = new Dictionary<string, ModuleFileStamp>(
                        StringComparer.Ordinal
                    );

                    foreach (var cachedPath in visitedModules.Except(visitedBeforeModule))
                    {
                        if (!File.Exists(cachedPath))
                            continue;

                        var info = new FileInfo(cachedPath);
                        cachedSourceFiles[cachedPath] = new ModuleFileStamp
                        {
                            LastWriteTimeUtc = info.LastWriteTimeUtc,
                            Length = info.Length
                        };
                    }

                    moduleCache[modulePath] = new ModuleCacheEntry
                    {
                        ClassName = uniqueClassName,
                        Body = body,
                        SourceFiles = cachedSourceFiles
                    };

                    if (!string.IsNullOrWhiteSpace(body))
                        moduleBodies.Add(body);
                }
                finally
                {
                    importPath.RemoveAt(importPath.Count - 1);
                    modulesInProgress.Remove(modulePath);
                }
            }

            return uniqueClassName;
        }

        foreach (Match match in ModuleImportRegex.Matches(sanitizedCode))
        {
            var importList = ParseImportList(match.Groups[1].Value);

            foreach (var import in importList)
            {
                EnsureModuleLoaded(
                    import.Path,
                    import.Alias,
                    match.Index
                );
            }
        }

        // Process `from module import name[, name2]` forms.
        foreach (Match match in FromImportRegex.Matches(sanitizedCode))
        {
            var moduleName = match.Groups["path"].Value;
            var importedNames = ParseFromImportNames(
                match.Groups["names"].Value
            );

            var className = EnsureModuleLoaded(
                moduleName,
                alias: null,
                match.Index
            );

            foreach (var imported in importedNames)
            {
                var localName = imported.Alias ?? imported.Name;
                fromImportBindings.Add(new FromImportBinding
                {
                    LocalName = localName,
                    QualifiedName = $"{className}.{imported.Name}"
                });
            }
        }

        // Convert import lines to using static when no alias was supplied.
        // Aliased imports intentionally do not generate using-static directives;
        // references such as `math.add(...)` are rewritten to the generated class.
        var lines = spCode.Split('\n');
        var newLines = new List<string>();
        var emittedUsings = new HashSet<string>(StringComparer.Ordinal);

        var sanitizedLines = sanitizedCode.Split('\n');

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var trimmed = sanitizedLines[lineIndex].Trim();
            var commentIndex = FindCommentStart(line);
            var comment = commentIndex >= 0
                ? line[commentIndex..]
                : "";

            var fromMatch = FromImportRegex.Match(trimmed);
            if (fromMatch.Success)
            {
                // Keep a placeholder so generated line numbers remain aligned
                // with the original .spy source file. Preserve a trailing
                // comment when there is one.
                newLines.Add(comment);
                continue;
            }

            var match = ModuleImportRegex.Match(trimmed);

            if (match.Success)
            {
                var importList = ParseImportList(match.Groups[1].Value);
                bool allFound = true;
                var classNames = new List<string>();

                foreach (var import in importList)
                {
                    if (moduleMap.TryGetValue(import.Path, out var className))
                        classNames.Add(className);
                    else
                    {
                        allFound = false;
                        break;
                    }
                }

                if (allFound)
                {
                    // Multiple imports can resolve to the same generated class.
                    // C# accepts duplicate using directives but emits CS0105, so
                    // keep each generated `using static` directive only once.
                    // All directives that came from one source line are emitted
                    // on that same line to preserve source-line mapping.
                    var usingParts = new List<string>();

                    if (allowUsingStatements)
                    {
                        for (int i = 0; i < importList.Count; i++)
                        {
                            var import = importList[i];

                            if (moduleUsingMap.TryGetValue(import.Path, out var useUsing) &&
                                useUsing &&
                                emittedUsings.Add(classNames[i]))
                            {
                                usingParts.Add($"using static {classNames[i]};");
                            }
                        }
                    }

                    // Every import was consumed, including aliased imports.
                    var generated = string.Join(" ", usingParts);

                    if (comment.Length > 0)
                    {
                        generated = generated.Length > 0
                            ? generated + " " + comment
                            : comment;
                    }

                    newLines.Add(generated);
                    continue;
                }
            }

            newLines.Add(line);
        }

        var processedCode = string.Join("\n", newLines);

        // Replace module references by generated class names.
        // For aliases this becomes:
        //   import "./utils/math" as math
        //   math.add(...)
        // =>
        //   Math.add(...)
        foreach (var (moduleName, className) in moduleMap)
        {
            var referenceName = moduleReferenceMap[moduleName];
            processedCode = ReplaceOutsideStringsAndComments(
                processedCode,
                $@"\b{Regex.Escape(referenceName)}\.",
                $"{className}."
            );
        }

        // Rewrite selected symbols from `from x import y` into explicit
        // module-member references. We target call expressions so local
        // variable names and declarations are not accidentally rewritten.
        foreach (var binding in fromImportBindings)
        {
            processedCode = ReplaceOutsideStringsAndComments(
                processedCode,
                $@"(?<![A-Za-z0-9_\.]){Regex.Escape(binding.LocalName)}(?=\s*\()",
                binding.QualifiedName
            );
        }

        return (processedCode, moduleBodies);
    }

    private static List<ImportSpec> ParseImportList(string importList)
    {
        var result = new List<ImportSpec>();

        foreach (var rawItem in SplitTopLevelImportList(importList))
        {
            var item = rawItem.Trim();
            if (item.Length == 0)
                continue;

            var aliasMatch = Regex.Match(
                item,
                @"^(?<path>""[^""]+""|[A-Za-z0-9_.\\/\-]+)\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*)$"
            );

            if (aliasMatch.Success)
            {
                result.Add(new ImportSpec
                {
                    Path = aliasMatch.Groups["path"].Value,
                    Alias = aliasMatch.Groups["alias"].Value
                });
                continue;
            }

            result.Add(new ImportSpec
            {
                Path = item,
                Alias = null
            });
        }

        return result;
    }

    private static List<FromImportSpec> ParseFromImportNames(string value)
    {
        var result = new List<FromImportSpec>();

        foreach (var rawItem in SplitTopLevelImportList(value))
        {
            var item = rawItem.Trim();
            if (item.Length == 0)
                continue;

            var aliasMatch = Regex.Match(
                item,
                @"^(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*)$"
            );

            if (aliasMatch.Success)
            {
                result.Add(new FromImportSpec
                {
                    Name = aliasMatch.Groups["name"].Value,
                    Alias = aliasMatch.Groups["alias"].Value
                });
                continue;
            }

            result.Add(new FromImportSpec
            {
                Name = item,
                Alias = null
            });
        }

        return result;
    }

    private static IEnumerable<string> SplitTopLevelImportList(string value)
    {
        var items = new List<string>();
        var start = 0;
        bool inQuotes = false;

        for (int i = 0; i < value.Length; i++)
        {
            var ch = value[i];

            if (ch == '"')
                inQuotes = !inQuotes;
            else if (ch == ',' && !inQuotes)
            {
                items.Add(value.Substring(start, i - start));
                start = i + 1;
            }
        }

        items.Add(value[start..]);
        return items;
    }

    private static bool IsRelativeImport(string moduleName)
    {
        var path = NormalizeImportPath(moduleName);
        return path.StartsWith("./", StringComparison.Ordinal) ||
               path.StartsWith("../", StringComparison.Ordinal) ||
               path.StartsWith(".\\", StringComparison.Ordinal) ||
               path.StartsWith("..\\", StringComparison.Ordinal);
    }

    private static string NormalizeImportPath(string moduleName)
    {
        var path = UnquoteImportPath(moduleName).Trim();

        // Support dotted relative paths: `.utils.math` and `..utils.math`.
        if (path.StartsWith("..", StringComparison.Ordinal) &&
            path.Length > 2 &&
            path[2] != '.' && path[2] != '/' && path[2] != '\\')
        {
            var hasSpyExtension = path.EndsWith(
                ".spy", StringComparison.OrdinalIgnoreCase);
            var dottedPart = hasSpyExtension
                ? path[2..^4]
                : path[2..];

            path = "../" + dottedPart.Replace('.', '/');
            if (hasSpyExtension)
                path += ".spy";
        }
        else if (path.StartsWith(".", StringComparison.Ordinal) &&
                 path.Length > 1 &&
                 path[1] != '.' && path[1] != '/' && path[1] != '\\')
        {
            var hasSpyExtension = path.EndsWith(
                ".spy", StringComparison.OrdinalIgnoreCase);
            var dottedPart = hasSpyExtension
                ? path[1..^4]
                : path[1..];

            path = "./" + dottedPart.Replace('.', '/');
            if (hasSpyExtension)
                path += ".spy";
        }

        return path.Replace('\\', '/');
    }

    private static string UnquoteImportPath(string moduleName)
    {
        var value = moduleName.Trim();
        if (value.Length >= 2 &&
            value[0] == '"' &&
            value[^1] == '"')
        {
            return value[1..^1];
        }

        return value;
    }

    private static string GetModuleReferenceName(string moduleName)
    {
        var path = NormalizeImportPath(moduleName).TrimEnd('/');

        // For path-based imports, use the final file/directory name as the
        // default module reference. Example: `import "utils/math"` -> `math`.
        if (path.Contains('/', StringComparison.Ordinal))
        {
            var fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".spy", StringComparison.OrdinalIgnoreCase))
                fileName = fileName[..^4];
            return fileName;
        }

        if (path.EndsWith(".spy", StringComparison.OrdinalIgnoreCase))
            return path[..^4];

        return path;
    }

    private static string ResolveModulePath(
        string importingDirectory,
        string moduleName,
        out bool isPackage)
    {
        isPackage = false;

        var normalizedPath = NormalizeImportPath(moduleName);

        if (IsRelativeImport(moduleName) || normalizedPath.Contains('/', StringComparison.Ordinal))
        {
            var relativePath = normalizedPath
                .Replace('/', Path.DirectorySeparatorChar);

            var candidate = Path.GetFullPath(
                Path.Combine(importingDirectory, relativePath)
            );

            if (Directory.Exists(candidate))
            {
                isPackage = true;
                return Path.Combine(candidate, "index.spy");
            }

            if (File.Exists(candidate))
                return candidate;

            if (!candidate.EndsWith(".spy", StringComparison.OrdinalIgnoreCase))
                return candidate + ".spy";

            return candidate;
        }

        var moduleParts = normalizedPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var packagePath = Path.GetFullPath(
            Path.Combine(importingDirectory, Path.Combine(moduleParts))
        );

        if (Directory.Exists(packagePath))
        {
            isPackage = true;
            return Path.Combine(packagePath, "index.spy");
        }

        return Path.GetFullPath(
            Path.Combine(
                importingDirectory,
                Path.Combine(moduleParts) + ".spy"
            )
        );
    }

    private sealed class ProgramCodeSplit
    {
        public List<string> MemberLines { get; } = new();
        public List<string> MainLines { get; } = new();
    }

    private sealed class ProgramCodeSplitWithMapping
    {
        public List<(string Line, int Source)> MemberLines { get; } = new();
        public List<(string Line, int Source)> MainLines { get; } = new();
    }

    private static ProgramCodeSplit SplitTopLevelProgramCode(IEnumerable<string> sourceLines)
    {
        var split = new ProgramCodeSplit();
        var lines = sourceLines.ToList();

        int depth = 0;
        bool inMemberBlock = false;
        int memberStartDepth = 0;
        var memberKinds = new Regex(
            @"^(?:(?:public|private|protected|static|abstract|sealed|partial|async)\s+)*(?:class|interface)\b|^(?:(?:public|private|protected|static|async)\s+)*def\s+|^(?:(?:public|private|protected|static|async)\s+)+[A-Za-z_][A-Za-z0-9_<>,\[\]\? ]*\s+[A-Za-z_][A-Za-z0-9_]*\s*\(",
            RegexOptions.Compiled
        );

        var pendingAttributes = new List<string>();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            // Keep attribute lines attached to the member that follows them.
            if (depth == 0 && !inMemberBlock && IsAttributeLine(trimmed))
            {
                pendingAttributes.Add(line);
                continue;
            }

            if (depth == 0 && !inMemberBlock && memberKinds.IsMatch(trimmed))
            {
                inMemberBlock = true;
                memberStartDepth = depth;

                foreach (var attribute in pendingAttributes)
                    split.MemberLines.Add(attribute);

                pendingAttributes.Clear();
                split.MemberLines.Add(line);
            }
            else if (pendingAttributes.Count > 0)
            {
                foreach (var attribute in pendingAttributes)
                    split.MainLines.Add(attribute);

                pendingAttributes.Clear();

                if (inMemberBlock)
                    split.MemberLines.Add(line);
                else
                    split.MainLines.Add(line);
            }
            else if (inMemberBlock)
            {
                split.MemberLines.Add(line);
            }
            else
            {
                split.MainLines.Add(line);
            }

            depth += CountBraces(line, '{') - CountBraces(line, '}');

            if (inMemberBlock && depth <= memberStartDepth)
                inMemberBlock = false;
        }

        foreach (var attribute in pendingAttributes)
            split.MainLines.Add(attribute);

        return split;
    }

    private static ProgramCodeSplitWithMapping SplitTopLevelProgramCodeWithMapping(
        IEnumerable<(string Line, int Source)> sourceLines)
    {
        var split = new ProgramCodeSplitWithMapping();
        int depth = 0;
        bool inMemberBlock = false;
        int memberStartDepth = 0;

        var memberKinds = new Regex(
            @"^(?:(?:public|private|protected|static|abstract|sealed|partial|async)\s+)*(?:class|interface)\b|^(?:(?:public|private|protected|static|async)\s+)*def\s+|^(?:(?:public|private|protected|static|async)\s+)+[A-Za-z_][A-Za-z0-9_<>,\[\]\? ]*\s+[A-Za-z_][A-Za-z0-9_]*\s*\(",
            RegexOptions.Compiled
        );

        var pendingAttributes = new List<(string Line, int Source)>();

        foreach (var pair in sourceLines)
        {
            var trimmed = pair.Line.Trim();

            // Keep attribute lines attached to the member that follows them.
            if (depth == 0 && !inMemberBlock && IsAttributeLine(trimmed))
            {
                pendingAttributes.Add(pair);
                continue;
            }

            if (depth == 0 && !inMemberBlock && memberKinds.IsMatch(trimmed))
            {
                inMemberBlock = true;
                memberStartDepth = depth;

                foreach (var attribute in pendingAttributes)
                    split.MemberLines.Add(attribute);

                pendingAttributes.Clear();
                split.MemberLines.Add(pair);
            }
            else if (pendingAttributes.Count > 0)
            {
                foreach (var attribute in pendingAttributes)
                    split.MainLines.Add(attribute);

                pendingAttributes.Clear();

                if (inMemberBlock)
                    split.MemberLines.Add(pair);
                else
                    split.MainLines.Add(pair);
            }
            else if (inMemberBlock)
            {
                split.MemberLines.Add(pair);
            }
            else
            {
                split.MainLines.Add(pair);
            }

            depth += CountBraces(pair.Line, '{') - CountBraces(pair.Line, '}');

            if (inMemberBlock && depth <= memberStartDepth)
                inMemberBlock = false;
        }

        foreach (var attribute in pendingAttributes)
            split.MainLines.Add(attribute);

        return split;
    }

    private static bool IsModuleCacheValid(ModuleCacheEntry entry)
    {
        if (entry.SourceFiles.Count == 0)
            return false;

        foreach (var (path, stamp) in entry.SourceFiles)
        {
            if (!File.Exists(path))
                return false;

            var info = new FileInfo(path);
            if (info.LastWriteTimeUtc != stamp.LastWriteTimeUtc ||
                info.Length != stamp.Length)
            {
                return false;
            }
        }

        return true;
    }

    private string TranspileModule(string modulePath, string className)
    {
        currentSourceFile = Path.GetFullPath(modulePath);
        var spCode = File.ReadAllText(modulePath);
        var (processedCode, nestedModules) = ProcessImports(
            spCode,
            allowUsingStatements: false,
            sourceFile: modulePath
        );

        var body = Transpile(processedCode);
        body = MakeModuleMembersPublic(body);

        // Remove ever line using from body
        var lines = body.Split('\n');
        var filteredLines = lines.Where(line =>
            !(line.TrimStart().StartsWith("using ", StringComparison.Ordinal) ||
             line.TrimStart().StartsWith("global using ", StringComparison.Ordinal))
        ).ToList();
        body = string.Join("\n", filteredLines);

        var result = $"public static class {className}\n{{\n{body}\n}}";

        if (nestedModules.Count > 0)
        {
            result += "\n\n" + string.Join("\n\n", nestedModules);
        }

        return result;
    }

    private static string MakeModuleMembersPublic(
        string transpiled)
    {
        /*
         * static void foo()
         * static object foo()
         * static int foo()
         *
         * become:
         *
         * public static void foo()
         * public static object foo()
         * public static int foo()
         */
        return Regex.Replace(
            transpiled,
            @"^(\s*)static\s+",
            "$1public static ",
            RegexOptions.Multiline
        );
    }

    private static string ToPascalCase(string snakeCase)
    {
        return string.Concat(
            snakeCase
                .Replace('.', '_')
                .Split('_')
                .Select(part =>
                    part.Length > 0
                        ? char.ToUpper(part[0]) + part[1..]
                        : "")
        );
    }

    private static readonly Regex ModuleImportRegex =
        new(
            @"^import\s+((?:""[^""]+""|[A-Za-z0-9_.\\/\-]+)(?:\s+as\s+[A-Za-z_][A-Za-z0-9_]*)?(?:\s*,\s*(?:""[^""]+""|[A-Za-z0-9_.\\/\-]+)(?:\s+as\s+[A-Za-z_][A-Za-z0-9_]*)?)*)[ \t]*$",
            RegexOptions.Multiline
        );

    private static readonly Regex FromImportRegex =
        new(
            @"^from\s+(?<path>""[^""]+""|[A-Za-z0-9_.\\/\-]+)\s+import\s+(?<names>.+?)[ \t]*$",
            RegexOptions.Multiline
        );

    // MAIN TRANSPILER

    public string Transpile(string spCode)
    {
        var result = TranspileCore(spCode);
        return result.Code;
    }

    // MAPPING TRANSPILER

    public TranspileResult TranspileWithMapping(string spCode)
    {
        var result = TranspileCore(spCode);
        return new TranspileResult(
            result.Code,
            result.SourceLineNumbers
        );
    }

    public void ValidateImports(string spCode, string sourceFile)
    {
        currentSourceFile = Path.GetFullPath(sourceFile);
        InitializeImportTracking(sourceFile);
        var processedCode = ProcessRequiredLibraries(spCode);
        ProcessImports(
            processedCode,
            allowUsingStatements: true,
            sourceFile: sourceFile
        );
    }

    // CORE TRANSPILATION + SYMBOL TABLE

    private (string Code, List<int> SourceLineNumbers) TranspileCore(string spCode)
    {
        // `require` is handled at the transpiler level so it also works when
        // a nested .spy module depends on a built-in compatibility library.
        spCode = ProcessRequiredLibraries(spCode);
        spCode = PrepareSource(spCode);
        spCode = FixFloatLiterals(spCode);

        // Translate Python-style indentation blocks into braces. This is the
        // only transform that may add lines, so it also returns a source-line
        // map used for diagnostics.
        var (indentationNormalizedCode, inputLineMap) =
            NormalizeIndentation(spCode);
        spCode = indentationNormalizedCode;

        usesBuiltins = usesBuiltins || ContainsBuiltInCalls(spCode);
        spCode = RewriteBuiltInCalls(spCode);

        _userDefinedFunctions.Clear();
        currentClass = null;
        currentInterface = null;
        currentTypeBraceDepth = -1;
        sourceBraceDepth = 0;

        // Class declarations may appear after their use, so collect them
        // before transpiling individual lines.
        var declaredClasses = GetDeclaredClasses(spCode);
        var declaredClassBases = GetDeclaredClassBases(
            spCode,
            declaredClasses
        );

        var results = new List<string>();
        var sourceLineNumbers = new List<int>();
        var sourceLines = spCode.Split('\n');
        var classFields = CollectClassFields(sourceLines);

        int SourceLineAt(int index) =>
            index >= 0 && index < inputLineMap.Count
                ? inputLineMap[index]
                : index + 1;

        // Parent-constructor call support:
        //
        //   def Dog(name: str) {
        //       Animal(name)          ->  public Dog(string name) : base(name) {
        //
        // C# only allows a base constructor call in the declaration header, so
        // the first statement of a subclass constructor is moved there.
        bool awaitingBaseCall = false;
        string? currentConstructorBaseClass = null;
        List<string>? constructorHeaderList = null;
        int constructorHeaderIndex = -1;

        // State for collecting class/interface blocks to move to the end
        bool inClassBlock = false;
        int classBlockDepth = 0;
        List<string>? currentClassBlockLines = null;
        List<int>? currentClassBlockSourceLines = null;
        var classBlocks = new List<(List<string> Lines, List<int> SourceLines)>();

        // Helper to add output to the correct list (top-level or class block)
        void AddOutput(string outputLine, int sourceLine)
        {
            if (inClassBlock)
            {
                currentClassBlockLines!.Add(outputLine);
                currentClassBlockSourceLines!.Add(sourceLine);
            }
            else
            {
                results.Add(outputLine);
                sourceLineNumbers.Add(sourceLine);
            }
        }

        // Helper to update class block depth and finalize block when closed
        void UpdateClassBlockDepth(string sourceLine)
        {
            if (!inClassBlock)
                return;

            classBlockDepth += CountBraces(sourceLine, '{') - CountBraces(sourceLine, '}');

            if (classBlockDepth <= 0)
            {
                // Finalize the block
                classBlocks.Add((currentClassBlockLines!, currentClassBlockSourceLines!));
                inClassBlock = false;
                currentClassBlockLines = null;
                currentClassBlockSourceLines = null;
            }
        }

        void ReplaceConstructorHeader(string arguments)
        {
            var list = constructorHeaderList;

            if (list is null ||
                constructorHeaderIndex < 0 ||
                constructorHeaderIndex >= list.Count)
                return;

            var header = list[constructorHeaderIndex];
            var braceIndex = header.LastIndexOf(" {", StringComparison.Ordinal);

            if (braceIndex < 0)
                return;

            list[constructorHeaderIndex] =
                header[..braceIndex] +
                $" : base({arguments}) {{" +
                header[(braceIndex + 2)..];
        }

        // SharpThon variable symbol table.
        // Each block gets its own scope.
        // Lookup walks from the innermost scope to outer scopes.
        var variableScopes = new Stack<HashSet<string>>();
        variableScopes.Push(
            new HashSet<string>(StringComparer.Ordinal)
        );

        // Attribute lines that precede a top-level class/interface are moved
        // together with that type when class hoisting runs.
        var pendingAttributes = new List<(string Line, int SourceLine)>();

        for (
            int lineNumber = 0;
            lineNumber < sourceLines.Length;
            lineNumber++
        )
        {
            var line = sourceLines[lineNumber];

            var (code, comment) = SplitSharpThonComment(line);

            code = code.Trim();

            if (!inClassBlock && IsAttributeLine(code))
            {
                pendingAttributes.Add((code, SourceLineAt(lineNumber)));
                continue;
            }

            if (!inClassBlock && IsTypeDeclaration(code))
            {
                inClassBlock = true;
                currentClassBlockLines = new List<string>();
                currentClassBlockSourceLines = new List<int>();

                foreach (var attribute in pendingAttributes)
                {
                    currentClassBlockLines.Add(attribute.Line);
                    currentClassBlockSourceLines.Add(attribute.SourceLine);
                }

                pendingAttributes.Clear();

                classBlockDepth = 0; // will be updated after processing this line
            }
            else if (!inClassBlock && pendingAttributes.Count > 0)
            {
                // The attribute did not belong to a type (for example it
                // decorates a function). Emit it in its original position.
                foreach (var attribute in pendingAttributes)
                    AddOutput(attribute.Line, attribute.SourceLine);

                pendingAttributes.Clear();
            }

            if (IsMultilineDictionaryStart(code))
            {
                code = CollectMultilineDictionary(
                    code,
                    sourceLines,
                    ref lineNumber
                );
            }
            else if (IsMultilineListStart(code))
            {
                code = CollectMultilineList(
                    code,
                    sourceLines,
                    ref lineNumber
                );
            }

            if (IsFunctionDeclaration(code))
            {
                var funcName = ExtractFunctionName(code);
                if (funcName != null)
                    _userDefinedFunctions.Add(funcName);
            }
            else
            {
                code = ApplyPythonStyleNameConversion(
                    code,
                    _userDefinedFunctions
                );
            }

            // Block-style async syntax
            //
            // go {
            //     command
            // }
            //
            // await go {
            //     command
            // }
            //
            // Old syntax is still handled by the normal parser:
            //
            // go command
            // await go command

            if (
                code == "go {" ||
                code == "await go {"
            )
            {
                bool isAwait =
                    code == "await go {";

                // For normal `go`, run in background.
                //
                // For `await go`, we intentionally block until the
                // Task completes because the current SharpThon
                // function model is synchronous.
                //
                // Later, when async def is supported, this can become:
                //
                // await Task.Run(() => {
                //
                // Use an async lambda so await expressions inside the block
                // are valid; Task.Run still returns Task for both sync and
                // async bodies.
                string wrapper = "Task.Run(async () => {";

                AddOutput(wrapper, SourceLineAt(lineNumber));
                UpdateClassBlockDepth(code); // opening brace of go block

                // The go block has its own variable scope.
                variableScopes.Push(
                    new HashSet<string>(
                        StringComparer.Ordinal
                    )
                );

                // We already consumed the opening `{`
                // from `go {`.
                int blockDepth = 1;

                lineNumber++;

                while (
                    lineNumber < sourceLines.Length
                )
                {
                    var blockLine = sourceLines[lineNumber];

                    var (blockCode, blockComment) =
                        SplitSharpThonComment(blockLine);

                    blockCode = blockCode.Trim();

                    // Empty line

                    if (string.IsNullOrEmpty(blockCode))
                    {
                AddOutput("", SourceLineAt(lineNumber));
                        UpdateClassBlockDepth(blockCode); // no braces, but still call

                        lineNumber++;
                        continue;
                    }

                    // Count braces BEFORE parsing the line.

                    int opens =
                        CountBraces(
                            blockCode,
                            '{'
                        );

                    UpdateCurrentType(blockCode);

                    if (IsFunctionDeclaration(blockCode))
                    {
                        var funcName = ExtractFunctionName(blockCode);
                        if (funcName != null)
                            _userDefinedFunctions.Add(funcName);
                    }
                    else
                    {
                        blockCode = ApplyPythonStyleNameConversion(
                            blockCode,
                            _userDefinedFunctions
                        );
                    }

                    int closes =
                        CountBraces(
                            blockCode,
                            '}'
                        );

                    // If we are at the outermost level and this line is
                    // the closing brace of the go block, stop here.
                    //
                    // Do NOT send this `}` to the SharpThon parser.

                    if (
                        blockDepth == 1 &&
                        blockCode == "}"
                    )
                    {
                        // Decrement class block depth for the closing brace
                        UpdateClassBlockDepth(blockCode);
                        break;
                    }

                    // Handle variable scopes before parsing.

                    CloseVariableScopes(
                        variableScopes,
                        blockCode
                    );

                    try
                    {
                        var innerResult =
                            SharpThonParser.Line.Parse(
                                blockCode
                            );

                        // Interface methods are declarations and must not have a body.
                        if (currentInterface != null && IsInterfaceMethodDeclaration(blockCode))
                        {
                            innerResult =
                                SharpThonParser.InterfaceMethodDecl.Parse(blockCode);
                        }

                        // Constructor handling

                        innerResult = NormalizeConstructor(
                            blockCode,
                            innerResult,
                            currentClass
                        );

                        // Ensure class methods are public by default unless an explicit access modifier was provided.
                        if (
                            currentClass != null &&
                            currentInterface == null &&
                            IsFunctionDeclaration(blockCode) &&
                            !HasExplicitAccessModifier(blockCode)
                        )
                        {
                            var funcName = ExtractFunctionName(blockCode);
                            if (funcName != currentClass) // not a constructor
                            {
                                if (!Regex.IsMatch(innerResult.Trim(), @"^(public|private|protected|internal)\b"))
                                {
                                    innerResult = Regex.Replace(
                                        innerResult,
                                        @"^(?<indent>\s*)(?<prefix>(?:static\s+)?)",
                                        "${indent}public ${prefix}"
                                    );
                                }
                            }
                        }

                        // Function return type inference

                        if (
                            IsFunctionDeclaration(
                                blockCode
                            ) &&
                            currentInterface == null
                        )
                        {
                            var inferredType =
                                InferFunctionReturnType(
                                    sourceLines,
                                    lineNumber
                                );

                            innerResult =
                                ReplaceInferredFunctionReturnType(
                                    innerResult,
                                    inferredType
                                );
                        }

                        // Async function return type wrapping

                        innerResult = WrapAsyncFunction(
                            blockCode,
                            innerResult,
                            currentInterface,
                            IsAsyncGeneratorFunction(sourceLines, lineNumber)
                        );

                        // Variable declaration / assignment handling

                        innerResult =
                            NormalizeVariableStatement(
                                blockCode,
                                innerResult,
                                variableScopes
                            );

                        // Object construction

                        innerResult =
                            AddImplicitConstructorKeyword(
                                blockCode,
                                innerResult,
                                declaredClasses
                            );

                        // Preserve inline comments

                        if (
                            !string.IsNullOrEmpty(
                                blockComment
                            )
                        )
                        {
                            innerResult +=
                                " " + blockComment;
                        }

                        if (!IsConstructorDeclaration(blockCode, currentClass) &&
                            !IsAttributeLine(blockCode))
                        {
                            innerResult = ApplyImplicitNew(
                                innerResult,
                                declaredClasses
                            );
                        }

                        AddOutput(innerResult, SourceLineAt(lineNumber));
                        UpdateClassBlockDepth(blockCode);

                        // Open variable scopes after processing `{`.

                        OpenVariableScopes(
                            variableScopes,
                            blockCode,
                            innerResult
                        );
                    }
                    catch (Sprache.ParseException)
                    {
                        // Keep fallback behavior consistent
                        // with normal transpilation.
                        var blockFallback =
                            IsFunctionDeclaration(blockCode) ||
                            IsTypeDeclaration(blockCode) ||
                            IsAttributeLine(blockCode)
                                ? blockCode
                                : ApplyImplicitNew(
                                    blockCode,
                                    declaredClasses
                                );

                        AddOutput(blockFallback, SourceLineAt(lineNumber));
                        UpdateClassBlockDepth(blockCode);

                        OpenVariableScopes(
                            variableScopes,
                            blockCode,
                            blockCode
                        );
                    }

                    // Update block depth AFTER processing the current line.

                    blockDepth += opens;
                    blockDepth -= closes;

                    lineNumber++;
                }

                // The closing `}` of the go block is currently sitting
                // at sourceLines[lineNumber].
                //
                // Consume it and emit the closing C# Task.Run syntax.

                if (
                    lineNumber < sourceLines.Length &&
                    sourceLines[lineNumber]
                        .Trim()
                        .StartsWith("}")
                )
                {
                    if (isAwait)
                    {
                        // Since current SharpThon functions are synchronous,
                        // wait for the Task to complete.
                        AddOutput(
                            "}).GetAwaiter().GetResult();",
                            SourceLineAt(lineNumber)
                        );
                    }
                    else
                    {
                        AddOutput("});", SourceLineAt(lineNumber));
                    }
                }

                // Remove the scope belonging to the go block.
                if (variableScopes.Count > 1)
                {
                    variableScopes.Pop();
                }

                // `continue` is important because the closing `}`
                // of the go block must not go through the normal parser.
                continue;
            }

            // Normal empty line

            if (string.IsNullOrEmpty(code))
            {
                AddOutput("", SourceLineAt(lineNumber));
                UpdateClassBlockDepth(code);

                continue;
            }

            // A parent-constructor call is only valid as the first statement
            // of a subclass constructor. Move it to the C# base-initializer
            // position before parsing the line.
            if (awaitingBaseCall)
            {
                if (TryExtractBaseCall(
                        code,
                        currentConstructorBaseClass,
                        out var baseArguments))
                {
                    ReplaceConstructorHeader(baseArguments);
                    awaitingBaseCall = false;
                    continue;
                }

                awaitingBaseCall = false;
            }

            // Close scopes before resolving the current line.
            //
            // This allows both:
            //
            // }
            //
            // and:
            //
            // } else {
            //
            // to behave correctly.

            CloseVariableScopes(
                variableScopes,
                code
            );

            // Class / interface declaration tracking
            UpdateCurrentType(code);

            var isConstructorDeclaration =
                IsConstructorDeclaration(code, currentClass);

            try
            {
                var result =
                    SharpThonParser.Line.Parse(
                        code
                    );

                // Interface methods are declarations and must not have a body.
                if (currentInterface != null && IsInterfaceMethodDeclaration(code))
                {
                    result = SharpThonParser.InterfaceMethodDecl.Parse(code);
                }

                // Class methods are instance methods by default.
                // FunctionDecl emits `static` when no modifier is present
                // because top-level SharpThon functions are static. Inside a
                // class, remove that implicit static unless the source
                // explicitly requested `static def`.
                if (
                    currentClass != null &&
                    currentInterface == null &&
                    IsFunctionDeclaration(code) &&
                    !HasExplicitStaticModifier(code)
                )
                {
                    result = Regex.Replace(
                        result,
                        @"^static\s+",
                        ""
                    );
                }

                // Constructor handling

                result = NormalizeConstructor(
                    code,
                    result,
                    currentClass
                );

                // Ensure class methods are public by default unless an explicit access modifier was provided.
                if (
                    currentClass != null &&
                    currentInterface == null &&
                    IsFunctionDeclaration(code) &&
                    !HasExplicitAccessModifier(code)
                )
                {
                    var funcName = ExtractFunctionName(code);
                    if (funcName != currentClass) // not a constructor
                    {
                        if (!Regex.IsMatch(result.Trim(), @"^(public|private|protected|internal)\b"))
                        {
                            result = Regex.Replace(
                                result,
                                @"^(?<indent>\s*)(?<prefix>(?:static\s+)?)",
                                "${indent}public ${prefix}"
                            );
                        }
                    }
                }

                // Function return type inference

                if (
                    IsFunctionDeclaration(code) &&
                    currentInterface == null
                )
                {
                    var inferredType =
                        InferFunctionReturnType(
                            sourceLines,
                            lineNumber
                        );

                    result =
                        ReplaceInferredFunctionReturnType(
                            result,
                            inferredType
                        );
                }

                // Async function return type wrapping

                result = WrapAsyncFunction(
                    code,
                    result,
                    currentInterface,
                    IsAsyncGeneratorFunction(sourceLines, lineNumber)
                );

                // Variable declarations / assignments

                result =
                    NormalizeVariableStatement(
                        code,
                        result,
                        variableScopes
                    );

                // Object construction

                result =
                    AddImplicitConstructorKeyword(
                        code,
                        result,
                        declaredClasses
                    );

                // Class-level assignments such as `name = "Ali"` are fields,
                // not local variables. C# does not allow `var` fields, so
                // infer an explicit field type.
                result = NormalizeClassFieldInitializer(
                    result,
                    declaredClasses,
                    currentClass,
                    currentTypeBraceDepth,
                    sourceBraceDepth
                );

                // Assignments inside methods target an existing field instead
                // of silently creating a new local that shadows it.
                result = NormalizeFieldAssignment(
                    code,
                    result,
                    currentClass,
                    classFields,
                    currentTypeBraceDepth,
                    sourceBraceDepth
                );

                // Constructor calls inside larger expressions need `new` too,
                // not only direct assignments.
                if (!isConstructorDeclaration && !IsAttributeLine(code))
                    result = ApplyImplicitNew(result, declaredClasses);

                // Preserve inline comments

                if (
                    !string.IsNullOrEmpty(comment)
                )
                {
                    result +=
                        " " + comment;
                }

                AddOutput(result, SourceLineAt(lineNumber));
                UpdateClassBlockDepth(code);

                if (isConstructorDeclaration)
                {
                    constructorHeaderList = inClassBlock
                        ? currentClassBlockLines
                        : results;
                    constructorHeaderIndex =
                        constructorHeaderList!.Count - 1;

                    currentConstructorBaseClass =
                        currentClass is not null &&
                        declaredClassBases.TryGetValue(
                            currentClass,
                            out var baseClassName)
                            ? baseClassName
                            : null;

                    awaitingBaseCall =
                        currentConstructorBaseClass is not null;
                }

                // Open a scope after processing the line containing `{`.

                OpenVariableScopes(
                    variableScopes,
                    code,
                    result
                );
            }
            catch (Sprache.ParseException)
            {
                // Keep the source line as fallback.
                var fallback = IsFunctionDeclaration(code) ||
                               IsTypeDeclaration(code) ||
                               IsAttributeLine(code)
                    ? code
                    : ApplyImplicitNew(code, declaredClasses);

                AddOutput(fallback, SourceLineAt(lineNumber));
                UpdateClassBlockDepth(code);

                // Keep scope tracking alive even when the parser
                // doesn't understand this particular line yet.
                OpenVariableScopes(
                    variableScopes,
                    code,
                    code
                );
            }

            UpdateSourceBraceDepth(code);
        }

        // An attribute at end-of-file has no declaration to attach to; keep it
        // in the output instead of dropping it silently.
        foreach (var attribute in pendingAttributes)
            AddOutput(attribute.Line, attribute.SourceLine);

        pendingAttributes.Clear();

        // Combine top-level results with collected class blocks
        var combinedResults = new List<string>(results);
        var combinedSourceLineNumbers = new List<int>(sourceLineNumbers);

        foreach (var block in classBlocks)
        {
            combinedResults.AddRange(block.Lines);
            combinedSourceLineNumbers.AddRange(block.SourceLines);
        }

        // Format final C# output using combined lists
        var formatted =
            FormatResults(
                combinedResults,
                combinedSourceLineNumbers
            );

        return (
            formatted.Code,
            formatted.SourceLineNumbers
        );
    }

    private static string NormalizeVariableStatement(
        string sourceCode,
        string transpiledCode,
        Stack<HashSet<string>> scopes)
    {
        var name = GetAssignmentName(sourceCode);

        // Assignments inside a property setter must target the backing field
        // (or another existing outer symbol), not introduce a local `var`.
        // C# supplies the setter's `value` parameter implicitly.
        if (IsPropertySetterAssignment(sourceCode) && name != null)
        {
            return transpiledCode.Replace(
                $"var {name} =",
                $"{name} =",
                StringComparison.Ordinal
            );
        }

        // Explicitly typed declarations always remain declarations:
        //   i: int = 0
        //   float value = 1.5
        if (HasExplicitType(sourceCode))
        {
            if (name != null)
                scopes.Peek().Add(name);

            return transpiledCode;
        }

        if (name == null)
            return transpiledCode;

        if (IsKnownVariable(scopes, name))
        {
            // Existing symbol => assignment, never `var` again.
            return transpiledCode.Replace(
                $"var {name} =",
                $"{name} =",
                StringComparison.Ordinal
            );
        }

        // New symbol => declaration in the current scope.
        scopes.Peek().Add(name);
        return transpiledCode;
    }

    private void UpdateCurrentType(string code)
    {
        var interfaceMatch = Regex.Match(
            code,
            @"^interface\s+([A-Za-z_][A-Za-z0-9_]*)\b"
        );

        if (interfaceMatch.Success)
        {
            currentInterface = interfaceMatch.Groups[1].Value;
            currentClass = null;
            currentTypeBraceDepth = sourceBraceDepth +
                CountBraces(code, '{') - CountBraces(code, '}');
            return;
        }

        var classMatch = Regex.Match(
            code,
            @"^class\s+([A-Za-z_][A-Za-z0-9_]*)\b"
        );

        if (classMatch.Success)
        {
            currentClass = classMatch.Groups[1].Value;
            currentInterface = null;
            currentTypeBraceDepth = sourceBraceDepth +
                CountBraces(code, '{') - CountBraces(code, '}');
        }
    }

    private void UpdateSourceBraceDepth(string code)
    {
        sourceBraceDepth += CountBraces(code, '{');
        sourceBraceDepth -= CountBraces(code, '}');

        if (currentTypeBraceDepth >= 0 &&
            sourceBraceDepth < currentTypeBraceDepth)
        {
            currentClass = null;
            currentInterface = null;
            currentTypeBraceDepth = -1;
        }
    }

    private static bool IsInterfaceMethodDeclaration(string code)
    {
        return Regex.IsMatch(
            code,
            @"^(?:(?:public|private|protected)\s+)?(?:async\s+)?def\s+[A-Za-z_][A-Za-z0-9_]*\s*\("
        );
    }

    private static bool HasExplicitStaticModifier(string code)
    {
        var match = Regex.Match(
            code,
            @"^((?:(?:public|private|protected|static|async)\s+)*)def\b"
        );

        return match.Success &&
               Regex.IsMatch(match.Groups[1].Value, @"\bstatic\b");
    }

    private static HashSet<string> GetDeclaredClasses(string source)
    {
        return Regex.Matches(
                source,
                @"(?m)^\s*class\s+([A-Za-z_][A-Za-z0-9_]*)\b"
            )
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static Dictionary<string, string> GetDeclaredClassBases(
        string source,
        HashSet<string> declaredClasses)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
                     source,
                     @"(?m)^\s*class\s+([A-Za-z_][A-Za-z0-9_]*)\s*:\s*([^\{]+)\{"))
        {
            var className = match.Groups[1].Value;

            var firstBase = match.Groups[2].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .FirstOrDefault();

            if (firstBase is not null &&
                firstBase != className &&
                declaredClasses.Contains(firstBase))
            {
                result[className] = firstBase;
            }
        }

        return result;
    }

    private static bool IsConstructorDeclaration(
        string code,
        string? currentClass)
    {
        if (currentClass is null ||
            IsAsyncFunctionDeclaration(code) ||
            !IsFunctionDeclaration(code))
            return false;

        var functionName = ExtractFunctionName(code);

        if (functionName != currentClass &&
            functionName != "__init__")
            return false;

        var explicitReturn = Regex.Match(
            StripTrailingComment(code),
            @"->\s*(?<type>[A-Za-z_][A-Za-z0-9_]*)"
        );

        return !explicitReturn.Success ||
               explicitReturn.Groups["type"].Value is "None" or "null" or "void";
    }

    private static bool TryExtractBaseCall(
        string code,
        string? baseClass,
        out string arguments)
    {
        arguments = "";

        if (baseClass is null)
            return false;

        var text = StripTrailingComment(code).Trim().TrimEnd(';');

        // Python-style parent initializer:
        //   super().__init__(name)
        var superCall = Regex.Match(
            text,
            @"^super\s*\(\s*\)\s*\.\s*__init__\s*\((?<arguments>.*)\)$"
        );

        if (superCall.Success)
        {
            arguments = superCall.Groups["arguments"].Value.Trim();
            return true;
        }

        var match = Regex.Match(
            text,
            @"^(?:this\.)?" +
            $@"(?:{Regex.Escape(baseClass)}|base)\s*" +
            @"\((?<arguments>.*)\)$"
        );

        if (!match.Success)
            return false;

        arguments = match.Groups["arguments"].Value.Trim();
        return true;
    }

    // Adds `new` to class constructor calls used inside larger expressions:
    //
    //   Write(Config().value)  ->  Write(new Config().value)
    //
    // Declarations (`def`/`class`), base constructor calls, and existing
    // `new X(...)` expressions are left untouched by the caller.
    private static string ApplyImplicitNew(
        string code,
        HashSet<string> declaredClasses)
    {
        if (declaredClasses.Count == 0)
            return code;

        var result = new StringBuilder(code.Length);
        int i = 0;

        while (i < code.Length)
        {
            var c = code[i];

            if (c == '"' || c == '\'')
            {
                CopyString(code, ref i, result);
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < code.Length && code[i + 1] == '/'))
            {
                CopyToEndOfLine(code, ref i, result);
                continue;
            }

            if (c == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                CopyBlockComment(code, ref i, result);
                continue;
            }

            if (!char.IsLetter(c) && c != '_')
            {
                result.Append(c);
                i++;
                continue;
            }

            var start = i;
            i++;

            while (i < code.Length &&
                   (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
            {
                i++;
            }

            var name = code[start..i];
            var cursor = i;

            while (cursor < code.Length && char.IsWhiteSpace(code[cursor]))
                cursor++;

            var isConstructorCall =
                declaredClasses.Contains(name) &&
                cursor < code.Length &&
                code[cursor] == '(' &&
                !IsPrecededByNew(code, start) &&
                !IsMemberAccessAt(code, start);

            if (isConstructorCall)
            {
                result.Append("new ").Append(name);
                i = cursor;
                continue;
            }

            result.Append(name);
        }

        return result.ToString();
    }

    private static bool IsPrecededByNew(string code, int index)
    {
        var cursor = index - 1;

        while (cursor >= 0 && char.IsWhiteSpace(code[cursor]))
            cursor--;

        var end = cursor;

        while (cursor >= 0 &&
               (char.IsLetterOrDigit(code[cursor]) || code[cursor] == '_'))
        {
            cursor--;
        }

        var previousWord = code[(cursor + 1)..(end + 1)];
        return previousWord == "new";
    }

    private static bool IsMemberAccessAt(string code, int index)
    {
        var cursor = index - 1;

        while (cursor >= 0 && char.IsWhiteSpace(code[cursor]))
            cursor--;

        return cursor >= 0 && code[cursor] == '.';
    }

    private static string AddImplicitConstructorKeyword(
        string sourceCode,
        string transpiledCode,
        HashSet<string> declaredClasses)
    {
        var match = Regex.Match(
            sourceCode,
            @"^(?:(?:public|private|protected)\s+)?[A-Za-z_][A-Za-z0-9_]*(?:\s*:\s*[A-Za-z_][A-Za-z0-9_]*)?\s*=\s*([A-Za-z_][A-Za-z0-9_]*)\s*\("
        );

        if (!match.Success || !declaredClasses.Contains(match.Groups[1].Value))
            return transpiledCode;

        var constructorCall = match.Groups[1].Value;

        return Regex.Replace(
            transpiledCode,
            $@"(=\s*)(?!new\s+){Regex.Escape(constructorCall)}\s*\(",
            $"$1new {constructorCall}(",
            RegexOptions.None,
            TimeSpan.FromSeconds(1)
        );
    }

    // A constructor is written like a method whose name equals the class:
    //
    //   class User {
    //       def User(name: str) { ... }
    //   }
    //
    // FunctionDecl has no way to know it is a constructor, so it initially
    // emits a normal method (`static object User(...)`). Convert it to a real
    // C# constructor by removing the return type. An explicit non-void return
    // type is left untouched.
    // async def foo() -> int   =>   async Task<int> foo()
    // async def foo()          =>   async Task foo()
    private static string WrapAsyncFunction(
        string sourceCode,
        string transpiledCode,
        string? currentInterface,
        bool isAsyncGenerator)
    {
        if (currentInterface is not null ||
            !IsAsyncFunctionDeclaration(sourceCode))
            return transpiledCode;

        var match = Regex.Match(
            transpiledCode,
            @"^(?<indent>\s*)" +
            @"(?<modifiers>(?:(?:public|private|protected|static)\s+)*)" +
            @"(?<type>[A-Za-z_][A-Za-z0-9_<>,\[\]\?\.]*)\s+" +
            @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\("
        );

        if (!match.Success)
            return transpiledCode;

        var type = match.Groups["type"].Value;

        var asyncType = isAsyncGenerator
            ? $"IAsyncEnumerable<{(type == "void" ? "dynamic" : type)}>"
            : type switch
            {
                "void" => "Task",
                "Task" => "Task",
                _ when type.StartsWith("Task<", StringComparison.Ordinal) => type,
                _ => $"Task<{type}>"
            };

        var suffixStart =
            match.Groups["type"].Index +
            match.Groups["type"].Length;

        var rest = transpiledCode[suffixStart..].TrimStart();

        return
            $"{match.Groups["indent"].Value}" +
            $"{match.Groups["modifiers"].Value}" +
            $"async {asyncType} {rest}";
    }

    private static bool IsAsyncGeneratorFunction(
        string[] sourceLines,
        int declarationLine)
    {
        if (declarationLine < 0 ||
            declarationLine >= sourceLines.Length ||
            !IsAsyncFunctionDeclaration(sourceLines[declarationLine]))
            return false;

        var bodyDepth = 0;
        var bodyStarted = false;

        for (var lineNumber = declarationLine;
             lineNumber < sourceLines.Length;
             lineNumber++)
        {
            var line = RemoveLineComment(sourceLines[lineNumber]);

            if (bodyStarted &&
                bodyDepth == 1 &&
                Regex.IsMatch(line, @"^\s*yield\s+.+$"))
                return true;

            bodyDepth += CountBraces(line, '{');
            bodyDepth -= CountBraces(line, '}');

            if (bodyDepth > 0)
                bodyStarted = true;
            else if (bodyStarted)
                break;
        }

        return false;
    }

    private static string NormalizeConstructor(
        string sourceCode,
        string transpiledCode,
        string? currentClass)
    {
        if (currentClass is null ||
            IsAsyncFunctionDeclaration(sourceCode))
            return transpiledCode;

        var sourceWithoutComment = StripTrailingComment(sourceCode);
        var explicitReturn = Regex.Match(
            sourceWithoutComment,
            @"->\s*(?<type>[A-Za-z_][A-Za-z0-9_]*)"
        );

        if (explicitReturn.Success &&
            explicitReturn.Groups["type"].Value is not ("None" or "null" or "void"))
        {
            return transpiledCode;
        }

        var match = Regex.Match(
            transpiledCode,
            @"^(?<indent>\s*)(?:(?<access>public|private|protected)\s+)?" +
            @"(?:static\s+)?(?:object|void|dynamic)\s+" +
            @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?<rest>\(.*)$"
        );

        if (!match.Success)
            return transpiledCode;

        var methodName = match.Groups["name"].Value;

        if (methodName != currentClass &&
            methodName != "__init__")
            return transpiledCode;

        var access = match.Groups["access"].Success
            ? match.Groups["access"].Value
            : "public";

        return
            $"{match.Groups["indent"].Value}" +
            $"{access} {currentClass}" +
            $"{match.Groups["rest"].Value}";
    }

    private static string NormalizeFieldAssignment(
        string sourceCode,
        string transpiledCode,
        string? currentClass,
        IReadOnlyDictionary<string, HashSet<string>> classFields,
        int currentTypeBraceDepth,
        int sourceBraceDepth)
    {
        if (currentClass is null ||
            currentTypeBraceDepth < 0 ||
            sourceBraceDepth <= currentTypeBraceDepth ||
            !classFields.TryGetValue(currentClass, out var fields))
            return transpiledCode;

        var name = GetAssignmentName(sourceCode);

        if (name is null || !fields.Contains(name))
            return transpiledCode;

        return transpiledCode.Replace(
            $"var {name} =",
            $"{name} =",
            StringComparison.Ordinal
        );
    }

    private static Dictionary<string, HashSet<string>> CollectClassFields(
        string[] sourceLines)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        string? currentClass = null;
        int classBodyDepth = -1;
        int depth = 0;

        foreach (var rawLine in sourceLines)
        {
            var (code, _) = SplitSharpThonComment(rawLine);
            code = code.Trim();

            var classMatch = Regex.Match(
                code,
                @"^class\s+([A-Za-z_][A-Za-z0-9_]*)"
            );

            if (classMatch.Success)
            {
                currentClass = classMatch.Groups[1].Value;
                classBodyDepth = depth + 1;
                result.TryAdd(currentClass, new HashSet<string>(StringComparer.Ordinal));
            }
            else if (currentClass is not null &&
                     depth == classBodyDepth &&
                     (code.Contains(':', StringComparison.Ordinal) ||
                      code.Contains('=', StringComparison.Ordinal)))
            {
                if (code.StartsWith("def ", StringComparison.Ordinal) ||
                    code.Contains("->", StringComparison.Ordinal) ||
                    code.StartsWith("class ", StringComparison.Ordinal) ||
                    code.StartsWith("interface ", StringComparison.Ordinal))
                {
                    // Not a field.
                }
                else
                {
                    var fieldMatch = Regex.Match(
                        code,
                        @"^(?:(?:public|private|protected|static|readonly|const)\s+)*" +
                        @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*" +
                        @"(?::\s*[^=;]+)?\s*(?:=.*)?$"
                    );

                    if (fieldMatch.Success &&
                        fieldMatch.Groups["name"].Value is not ("if" or "while" or "for" or "return" or "get" or "set"))
                    {
                        result[currentClass].Add(fieldMatch.Groups["name"].Value);
                    }
                }
            }

            depth += CountBraces(code, '{') - CountBraces(code, '}');

            if (currentClass is not null && depth < classBodyDepth)
            {
                currentClass = null;
                classBodyDepth = -1;
            }
        }

        return result;
    }

    private static string NormalizeClassFieldInitializer(
        string transpiledCode,
        HashSet<string> declaredClasses,
        string? currentClass,
        int currentTypeBraceDepth,
        int sourceBraceDepth)
    {
        if (currentClass is null ||
            currentTypeBraceDepth < 0 ||
            sourceBraceDepth != currentTypeBraceDepth)
            return transpiledCode;

        var implicitMatch = Regex.Match(
            transpiledCode,
            @"^(?<indent>\s*)" +
            @"(?<modifiers>(?:(?:public|private|protected|static|readonly|const)\s+)*)" +
            @"var\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<value>.*);\s*$"
        );

        if (implicitMatch.Success)
        {
            var value = implicitMatch.Groups["value"].Value.Trim();
            var type = InferFieldType(value, declaredClasses);
            var modifiers = implicitMatch.Groups["modifiers"].Value;

            // Fields declared without an access modifier are public, matching
            // the Python-like class model.
            if (!Regex.IsMatch(
                    modifiers,
                    @"\b(?:public|private|protected)\b"))
                modifiers = "public " + modifiers;

            return
                $"{implicitMatch.Groups["indent"].Value}{modifiers}{type} " +
                $"{implicitMatch.Groups["name"].Value} = " +
                $"{implicitMatch.Groups["value"].Value};";
        }

        // Explicitly typed field initializer:
        //   age: int = 16        -> public int age = 16;
        //   private age: int = 16 -> private int age = 16;
        var explicitMatch = Regex.Match(
            transpiledCode,
            @"^(?<indent>\s*)" +
            @"(?<modifiers>(?:(?:public|private|protected|static|readonly|const)\s+)*)" +
            @"(?<type>[A-Za-z_][A-Za-z0-9_<>,\[\]\?\. ]*)\s+" +
            @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*" +
            @"=(?![=>])\s*(?<value>.*);\s*$"
        );

        if (!explicitMatch.Success)
            return transpiledCode;

        var explicitModifiers = explicitMatch.Groups["modifiers"].Value;

        if (!Regex.IsMatch(
                explicitModifiers,
                @"\b(?:public|private|protected)\b"))
            explicitModifiers = "public " + explicitModifiers;

        return
            $"{explicitMatch.Groups["indent"].Value}{explicitModifiers}" +
            $"{explicitMatch.Groups["type"].Value} " +
            $"{explicitMatch.Groups["name"].Value} = " +
            $"{explicitMatch.Groups["value"].Value};";
    }

    private static string InferFieldType(
        string value,
        HashSet<string> declaredClasses)
    {
        value = value.Trim();

        var constructed = Regex.Match(
            value,
            @"^new\s+([A-Za-z_][A-Za-z0-9_.]*(?:\s*<[^{};]+>)?)"
        );

        if (constructed.Success)
            return constructed.Groups[1].Value.Trim();

        // Fields initialized through the implicit constructor syntax
        // (`field = Dog()`), in case this runs before the `new` insertion.
        var constructor = Regex.Match(
            value,
            @"^([A-Za-z_][A-Za-z0-9_]*)\s*\("
        );

        if (constructor.Success &&
            declaredClasses.Contains(constructor.Groups[1].Value))
            return constructor.Groups[1].Value;

        if (value.Length >= 2 &&
            value.StartsWith("\"") &&
            value.EndsWith("\""))
            return "string";

        if (value is "true" or "false")
            return "bool";

        if (Regex.IsMatch(value, @"^-?\d+$"))
            return "int";

        if (Regex.IsMatch(value, @"^-?\d+\.\d+[fF]?$"))
        {
            return value.EndsWith("f", StringComparison.OrdinalIgnoreCase)
                ? "float"
                : "double";
        }

        if (value == "null")
            return "object?";

        return "object";
    }

    private static bool IsPropertySetterAssignment(string code)
    {
        return Regex.IsMatch(
            code,
            @"^[A-Za-z_][A-Za-z0-9_]*\s*=\s*value\s*;?$"
        );
    }

    private static bool HasExplicitType(string code)
    {
        return Regex.IsMatch(
            code,
            @"^[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z_][A-Za-z0-9_]*\s*="
        ) || Regex.IsMatch(
            code,
            @"^(?:public|private|protected|const|readonly)\s+(?:[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z_][A-Za-z0-9_]*|[A-Za-z_][A-Za-z0-9_]*)\s*="
        ) || Regex.IsMatch(
            code,
            @"^(?:public|private|protected)\s+(?:const|readonly)\s+[A-Za-z_][A-Za-z0-9_]*\s*(?::\s*[A-Za-z_][A-Za-z0-9_]*)?\s*="
        ) || Regex.IsMatch(
            code,
            @"^(?:int|string|str|bool|float|double|long|object|Any)\s+[A-Za-z_][A-Za-z0-9_]*\s*="
        );
    }

    private static string? GetAssignmentName(string code)
    {
        var match = Regex.Match(
            code,
            @"^(?:(?:public|private|protected)\s+(?:const|readonly)\s+|(?:public|private|protected|const|readonly)\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z_][A-Za-z0-9_]*\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*="
        );

        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool IsKnownVariable(
        Stack<HashSet<string>> scopes,
        string name)
    {
        foreach (var scope in scopes)
        {
            if (scope.Contains(name))
                return true;
        }

        return false;
    }

    private static void CloseVariableScopes(
        Stack<HashSet<string>> scopes,
        string code)
    {
        var closingBraces = CountBraces(code, '}');

        for (int i = 0; i < closingBraces; i++)
        {
            // Keep the root scope alive.
            if (scopes.Count > 1)
                scopes.Pop();
        }
    }

    private static void OpenVariableScopes(
        Stack<HashSet<string>> scopes,
        string sourceCode,
        string transpiledCode)
    {
        var openingBraces = CountBraces(sourceCode, '{');
        var closingBraces = CountBraces(sourceCode, '}');
        var netOpeningScopes = Math.Max(0, openingBraces - closingBraces);

        for (int i = 0; i < netOpeningScopes; i++)
            scopes.Push(new HashSet<string>(StringComparer.Ordinal));

        if (netOpeningScopes == 0)
            return;

        // Function parameters are symbols in the newly opened function scope.
        RegisterFunctionParameters(sourceCode, scopes.Peek());

        // `for (i in ...)` introduces i in its new scope.
        var forMatch = Regex.Match(
            sourceCode,
            @"^for\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s+in\b"
        );

        if (forMatch.Success)
            scopes.Peek().Add(forMatch.Groups[1].Value);

        // catch/except variable is also local to the new scope.
        var catchMatch = Regex.Match(
            sourceCode,
            @"^(?:catch|except)\s*\(\s*[A-Za-z_][A-Za-z0-9_]*\s+as\s+([A-Za-z_][A-Za-z0-9_]*)"
        );

        if (catchMatch.Success)
            scopes.Peek().Add(catchMatch.Groups[1].Value);
    }

    private static void RegisterFunctionParameters(
        string code,
        HashSet<string> scope)
    {
        var match = Regex.Match(
            code,
            @"\bdef\s+[A-Za-z_][A-Za-z0-9_]*\s*\(([^)]*)\)"
        );

        if (!match.Success)
            return;

        foreach (var parameter in match.Groups[1].Value.Split(','))
        {
            var text = parameter.Trim();
            if (text.Length == 0)
                continue;

            var nameMatch = Regex.Match(
                text,
                @"(?:^|\s)([A-Za-z_][A-Za-z0-9_]*)\s*(?::|$)"
            );

            if (nameMatch.Success)
                scope.Add(nameMatch.Groups[1].Value);
            else
            {
                var plainName = Regex.Match(
                    text,
                    @"^[A-Za-z_][A-Za-z0-9_]*$"
                );

                if (plainName.Success)
                    scope.Add(plainName.Value);
            }
        }
    }

    private static int CountBraces(string text, char brace)
    {
        int count = 0;
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        foreach (var c in text)
        {
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            // C# char literals (for example '\"') must not be treated as the
            // start of a string; the old code only tracked double quotes and
            // mis-counted braces after a char literal.
            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == brace)
                count++;
        }

        return count;
    }

    private static string? ExtractFunctionName(string code)
    {
        var match = Regex.Match(
            code,
            @"\bdef\s+([A-Za-z_][A-Za-z0-9_]*)"
        );

        return match.Success
            ? match.Groups[1].Value
            : null;
    }

    private string ApplyPythonStyleNameConversion(
        string code,
        HashSet<string> userDefinedFunctions)
    {
        var regex = new Regex(
            @"(\.[ \t]*)([A-Za-z_][A-Za-z0-9_]*)([ \t]*\()"
        );

        return regex.Replace(code, match =>
        {
            if (IsInsideString(code, match.Index))
                return match.Value;

            var method = match.Groups[2].Value;
            var receiverStart = match.Index - 1;

            while (receiverStart >= 0 &&
                   (char.IsLetterOrDigit(code[receiverStart]) || code[receiverStart] == '_' || code[receiverStart] == '.'))
            {
                receiverStart--;
            }

            var receiver = code.Substring(
                receiverStart + 1,
                match.Index - (receiverStart + 1));

            // Built-in require libraries intentionally expose Python-style
            // snake_case members. Do not convert their method names to C#
            // PascalCase.
            if (IsRequiredLibraryReceiver(receiver))
                return match.Value;

            if (userDefinedFunctions.Contains(method))
                return match.Value;

            if (PythonMethodAliases.TryGetValue(method, out var alias))
            {
                return
                    match.Groups[1].Value +
                    alias +
                    match.Groups[3].Value;
            }

            if (!method.Contains('_'))
                return match.Value;

            return
                match.Groups[1].Value +
                ToPascalCase(method) +
                match.Groups[3].Value;
        });
    }

    private bool IsRequiredLibraryReceiver(string receiver)
    {
        var root = receiver.Split('.')[0];
        return requiredLibraries.Contains(root) ||
               requiredLibraries.Any(name =>
                   SharpThonLibraries.NormalizeName(name) == SharpThonLibraries.NormalizeName(root) ||
                   SharpThonLibraries.GetClassName(name) == root);
    }

    private static bool IsInsideString(string text, int index)
    {
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < index; i++)
        {
            char c = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
            }
        }

        return inString;
    }

    // True when `index` is inside a string literal, a line comment (# or //),
    // or a block comment. Used by source rewrites that must never touch the
    // contents of strings (for example a regex pattern containing `[A-Z]`).
    private static bool IsInsideStringOrComment(string text, int index)
    {
        bool inString = false;
        char quote = '\0';
        bool escaped = false;
        bool lineComment = false;
        bool blockComment = false;

        for (int i = 0; i < index; i++)
        {
            char c = text[i];

            if (lineComment)
            {
                if (c == '\n')
                    lineComment = false;
                continue;
            }

            if (blockComment)
            {
                if (c == '*' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    blockComment = false;
                    i++;
                }
                continue;
            }

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < text.Length && text[i + 1] == '/'))
            {
                lineComment = true;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                blockComment = true;
                i++;
            }
        }

        return inString || lineComment || blockComment;
    }

    private static string ReplaceOutsideStringsAndComments(
        string code,
        string pattern,
        string replacement)
    {
        var regex = new Regex(pattern);

        return regex.Replace(code, match =>
        {
            if (IsInsideStringOrComment(code, match.Index))
                return match.Value;

            return match.Result(replacement);
        });
    }

    // SOURCE PREPARATION

    private static string PrepareSource(string spCode)
    {
        // Join multi-line calls, collection literals, and parameter lists
        // before any other rewrite. Continuation lines become blank
        // placeholders so source-line numbers stay aligned.
        spCode = JoinMultilineContinuations(spCode);

        // Also accept the C-style form where `{` is written on the next line.
        spCode = JoinBlockHeaderBraceLines(spCode);

        // `else if` is accepted as an alias for `elif`.
        spCode = Regex.Replace(
            spCode,
            @"(?m)^(\s*)else\s+if\b",
            "$1elif"
        );

        // A property with a direct return is a get-only expression-bodied
        // property. Convert it before line-by-line parsing.
        //
        // Name -> str {             public string Name => name;
        //     return name       =>
        // }
        spCode = Regex.Replace(
            spCode,
            @"(?m)^(\s*)(?:(public|private|protected)\s+)?(?:(static)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*->\s*(int|str|bool|float|double|long|object|Any)\s*\{\s*\r?\n\s*return\s+([^\r\n]+?)\s*\r?\n\s*\}",
            match =>
            {
                var type = match.Groups[5].Value switch
                {
                    "str" => "string",
                    "Any" => "object",
                    var value => value
                };

                var access = match.Groups[2].Success
                    ? match.Groups[2].Value
                    : "public";
                var staticModifier = match.Groups[3].Success
                    ? "static "
                    : "";

                // Preserve the original line count. The removed lines become
                // blank placeholders so diagnostics keep pointing at the right
                // .spy line.
                var removedLines = match.Value.Count(c => c == '\n');

                return $"{match.Groups[1].Value}{access} {staticModifier}" +
                    $"{type} {match.Groups[4].Value} => " +
                    match.Groups[6].Value.Trim() +
                    new string('\n', removedLines);
            }
        );

        // The parser emits the opening brace for block declarations itself.
        // Normalize C-style blocks whose `{` is written on the next line so
        // that the standalone brace is not emitted a second time.
        //
        //   def add(x, y)       def add(x, y) {
        //   {                =>
        spCode = Regex.Replace(
            spCode,
            @"(?m)^(\s*(?:(?:public|private|protected|static)\s+)*def\s+[A-Za-z_][A-Za-z0-9_]*\s*\([^\r\n]*\)(?:\s*->\s*[A-Za-z_][A-Za-z0-9_]*)?)\s*\r?\n\s*\{\s*$",
            "$1 {\n"
        );

        // Support postfix function return types:
        //
        //     def foo() {
        //         return "text"
        //     } -> str
        //
        // Normalize this to the canonical syntax expected by FunctionDecl:
        //
        //     def foo() -> str {
        //         return "text"
        //     }
        //
        // This runs before line-by-line parsing.
        spCode = NormalizePostfixFunctionReturnTypes(spCode);

        // Write(...) -> Console.WriteLine(Format(...)) with proper handling of
        // nested calls, strings, and multiple arguments.
        spCode = NormalizeWriteCalls(spCode);

        // f"..." -> $"..." with string-aware scanning.
        spCode = NormalizeFStrings(spCode);

        // Normalize Python literals everywhere outside string literals.
        // This is required when literals appear inside function arguments,
        // where the line parser intentionally treats the argument list as an
        // expression instead of a standalone literal.
        spCode = NormalizePythonLiterals(spCode);

        // Python-style boolean/null operators.
        spCode = NormalizePythonOperators(spCode);

        // `async lambda ...:` may appear as a standalone value or as a
        // contextually typed argument. Convert it before line parsing so both
        // forms reach C# as native async lambdas.
        spCode = NormalizeAsyncLambdaExpressions(spCode);

        // Convert inline list literals such as bool([1, 2, 3]) and
        // zip([1, 2], [3, 4]) into explicit List<object?> instances.
        spCode = NormalizeInlineListLiterals(spCode);

        // Convert inline dictionary/set literals such as len({"a": 1}).
        spCode = NormalizeInlineDictionaryLiterals(spCode);

        // `new Dictionary<Uri, str>()` -> `new Dictionary<Uri, string>()`.
        spCode = NormalizeNewTypeAliases(spCode);

        return spCode;
    }

    // Joins expressions that span multiple physical lines into one logical
    // line. Continuation lines are replaced with empty placeholders so the
    // total line count is preserved.
    private static string JoinMultilineContinuations(string source)
    {
        var lines = source.Split('\n');
        var result = new List<string>(lines.Length);
        int i = 0;

        while (i < lines.Length)
        {
            var first = lines[i];
            var trimmedFirst = first.Trim();

            // A lone opening brace is a block opener (C-style syntax), not the
            // start of a multi-line expression. Never join it with its body.
            if (trimmedFirst == "{" ||
                trimmedFirst.StartsWith('}') ||
                trimmedFirst == "")
            {
                result.Add(first);
                i++;
                continue;
            }

            GetLineDepths(first, out var parenDepth, out var bracketDepth, out var braceDepth);
            var depth = parenDepth + bracketDepth + braceDepth;

            var isBlockHeader = IsBlockHeaderLine(first);

            if (depth <= 0 ||
                (isBlockHeader &&
                 parenDepth == 0 &&
                 bracketDepth == 0))
            {
                result.Add(first);
                i++;
                continue;
            }

            var joined = StripTrailingComment(first).TrimEnd();
            int j = i;

            while (depth > 0 && j + 1 < lines.Length)
            {
                j++;
                var next = lines[j];
                var nextCode = StripTrailingComment(next).Trim();

                if (nextCode.Length > 0)
                {
                    joined = joined.Length == 0
                        ? nextCode
                        : joined + " " + nextCode;
                }

                GetLineDepths(next, out parenDepth, out bracketDepth, out braceDepth);
                depth += parenDepth + bracketDepth + braceDepth;
            }

            result.Add(joined);

            for (int k = i + 1; k <= j; k++)
                result.Add("");

            i = j + 1;
        }

        return string.Join("\n", result);
    }

    private static string JoinBlockHeaderBraceLines(string source)
    {
        var lines = source.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var header = StripTrailingComment(lines[i]).TrimEnd();

            if (!IsBlockHeaderWithoutOpeningBrace(header))
                continue;

            var j = i + 1;

            while (j < lines.Length && lines[j].Trim().Length == 0)
                j++;

            if (j >= lines.Length || lines[j].Trim() != "{")
                continue;

            lines[i] = header + " {";
            lines[j] = "";
        }

        return string.Join("\n", lines);
    }

    private static bool IsBlockHeaderWithoutOpeningBrace(string header)
    {
        header = header.Trim();

        if (header.Length == 0 || header.EndsWith('{'))
            return false;

        if (Regex.IsMatch(
                header,
                @"^(?:(?:public|private|protected|static|async|readonly|const)\s+)*(?:if|elif|else(?:\s+if)?|while|for|def|class|interface|try|catch|except|finally|get|set|go)\b"))
            return true;

        if (Regex.IsMatch(header, @"^await\s+go\b"))
            return true;

        return Regex.IsMatch(
            header,
            @"^(?:(?:public|private|protected|static)\s+)*[A-Za-z_][A-Za-z0-9_]*\s*->\s*[^\{]+$");
    }

    private static void GetLineDepths(
        string line,
        out int parenDepth,
        out int bracketDepth,
        out int braceDepth)
    {
        parenDepth = 0;
        bracketDepth = 0;
        braceDepth = 0;

        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < line.Length && line[i + 1] == '/'))
            {
                break;
            }

            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                var end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                    break;
                i = end + 1;
                continue;
            }

            switch (c)
            {
                case '(': parenDepth++; break;
                case ')': parenDepth--; break;
                case '[': bracketDepth++; break;
                case ']': bracketDepth--; break;
                case '{': braceDepth++; break;
                case '}': braceDepth--; break;
            }
        }
    }

    private static bool IsBlockHeaderLine(string line)
    {
        var trimmed = StripTrailingComment(line).Trim();

        if (!trimmed.EndsWith('{'))
            return false;

        if (Regex.IsMatch(
                trimmed,
                @"^(?:(?:public|private|protected|static|async|readonly|const)\s+)*(?:if|elif|else(?:\s+if)?|while|for|def|class|interface|try|catch|except|finally|get|set|go)\b"))
            return true;

        if (Regex.IsMatch(trimmed, @"^await\s+go\b"))
            return true;

        // Properties: Name -> Type {
        return Regex.IsMatch(
            trimmed,
            @"^(?:(?:public|private|protected|static)\s+)*[A-Za-z_][A-Za-z0-9_]*\s*->\s*[^\{]+\{\s*$");
    }

    private static int FindCommentStart(string text)
    {
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '#')
                return i;

            if (c == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                    return i;

                if (text[i + 1] == '*')
                    return i;
            }
        }

        return -1;
    }

    private static string StripTrailingComment(string line)
    {
        var index = FindCommentStart(line);
        return index >= 0 ? line[..index] : line;
    }

    // Replaces comments with spaces while preserving string length and line
    // breaks. Used by the import scanners so `import x # note` still works and
    // match indices stay valid for source-line reporting.
    private static string SanitizeComments(string source)
    {
        var lines = source.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var index = FindCommentStart(lines[i]);

            if (index >= 0)
            {
                lines[i] =
                    lines[i][..index] +
                    new string(' ', lines[i].Length - index);
            }
        }

        return string.Join("\n", lines);
    }

    private static void CopyString(
        string source,
        ref int index,
        StringBuilder output)
    {
        var quote = source[index];
        output.Append(quote);
        index++;

        bool escaped = false;

        while (index < source.Length)
        {
            var c = source[index];
            output.Append(c);

            if (escaped)
            {
                escaped = false;
                index++;
                continue;
            }

            if (c == '\\')
            {
                escaped = true;
                index++;
                continue;
            }

            if (c == quote)
            {
                index++;
                return;
            }

            index++;
        }
    }

    private static void CopyToEndOfLine(
        string source,
        ref int index,
        StringBuilder output)
    {
        while (index < source.Length && source[index] != '\n')
        {
            output.Append(source[index]);
            index++;
        }
    }

    private static void CopyBlockComment(
        string source,
        ref int index,
        StringBuilder output)
    {
        if (index + 1 >= source.Length)
            return;

        output.Append("/*");
        index += 2;

        while (index < source.Length)
        {
            if (source[index] == '*' &&
                index + 1 < source.Length &&
                source[index + 1] == '/')
            {
                output.Append("*/");
                index += 2;
                return;
            }

            output.Append(source[index]);
            index++;
        }
    }

    private static int FindMatchingDelimiter(
        string text,
        int openIndex,
        char open,
        char close)
    {
        int depth = 0;
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = openIndex; i < text.Length; i++)
        {
            var c = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < text.Length && text[i + 1] == '/'))
            {
                while (i < text.Length && text[i] != '\n')
                    i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                    return -1;
                i = end + 1;
                continue;
            }

            if (c == open)
                depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static List<string> SplitTopLevelArguments(string arguments)
    {
        var result = new List<string>();

        foreach (var part in SplitTopLevelCommaSeparated(arguments))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
                result.Add(trimmed);
        }

        return result;
    }

    private static string NormalizeWriteCalls(string source)
    {
        var result = new StringBuilder(source.Length);
        int i = 0;

        while (i < source.Length)
        {
            var c = source[i];

            if (c == '"' || c == '\'')
            {
                CopyString(source, ref i, result);
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < source.Length && source[i + 1] == '/'))
            {
                CopyToEndOfLine(source, ref i, result);
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                CopyBlockComment(source, ref i, result);
                continue;
            }

            if (IsWriteCallAt(source, i, out var openParen))
            {
                var closeParen = FindMatchingDelimiter(
                    source,
                    openParen,
                    '(',
                    ')'
                );

                if (closeParen >= 0)
                {
                    var arguments = source.Substring(
                        openParen + 1,
                        closeParen - openParen - 1
                    );

                    var argumentList = SplitTopLevelArguments(arguments);

                    string replacement;

                    if (argumentList.Count == 0)
                    {
                        replacement = "Console.WriteLine()";
                    }
                    else if (argumentList.Count == 1)
                    {
                        replacement =
                            "Console.WriteLine(SharpThonRuntime.Format(" +
                            argumentList[0] +
                            "))";
                    }
                    else
                    {
                        replacement =
                            "Console.WriteLine(SharpThonRuntime.FormatArgs(" +
                            string.Join(", ", argumentList) +
                            "))";
                    }

                    result.Append(replacement);
                    i = closeParen + 1;
                    continue;
                }
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    private static bool IsWriteCallAt(string source, int index, out int openParen)
    {
        openParen = -1;

        if (index + 5 > source.Length ||
            !source.AsSpan(index, 5).SequenceEqual("Write"))
            return false;

        if (index > 0)
        {
            var previous = source[index - 1];

            if (char.IsLetterOrDigit(previous) ||
                previous == '_' ||
                previous == '.')
                return false;
        }

        // A user-defined function named Write is a declaration, not a call.
        var prefix = source[..index].TrimEnd();
        if (prefix.EndsWith("def", StringComparison.Ordinal))
            return false;

        var cursor = index + 5;

        while (cursor < source.Length && char.IsWhiteSpace(source[cursor]))
            cursor++;

        if (cursor >= source.Length || source[cursor] != '(')
            return false;

        openParen = cursor;
        return true;
    }

    private static string NormalizeFStrings(string source)
    {
        var result = new StringBuilder(source.Length);
        int i = 0;

        while (i < source.Length)
        {
            var c = source[i];

            if (c == '"' || c == '\'')
            {
                CopyString(source, ref i, result);
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < source.Length && source[i + 1] == '/'))
            {
                CopyToEndOfLine(source, ref i, result);
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                CopyBlockComment(source, ref i, result);
                continue;
            }

            var isFString =
                (c == 'f' || c == 'F') &&
                i + 1 < source.Length &&
                source[i + 1] == '"' &&
                (i == 0 || !(char.IsLetterOrDigit(source[i - 1]) || source[i - 1] == '_'));

            if (isFString)
            {
                result.Append('$');
                result.Append('"');

                int j = i + 2;
                bool escaped = false;

                while (j < source.Length)
                {
                    var ch = source[j];
                    result.Append(ch);

                    if (escaped)
                    {
                        escaped = false;
                        j++;
                        continue;
                    }

                    if (ch == '\\')
                    {
                        escaped = true;
                        j++;
                        continue;
                    }

                    if (ch == '"')
                    {
                        j++;
                        break;
                    }

                    j++;
                }

                i = j;
                continue;
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    private static string NormalizePythonInOperator(string source)
    {
        var lines = source.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            // `for item in items`, `async for item in items`, and `from x
            // import y` use `in` as syntax, not as the membership operator.
            if (trimmed.StartsWith("for ", StringComparison.Ordinal) ||
                trimmed.StartsWith("async for ", StringComparison.Ordinal) ||
                trimmed.StartsWith("from ", StringComparison.Ordinal) ||
                trimmed.StartsWith("import ", StringComparison.Ordinal) ||
                trimmed.StartsWith("require ", StringComparison.Ordinal))
                continue;

            var line = lines[i];
            var original = line;

            line = ReplaceMembershipOperator(
                line,
                @"(?<left>[A-Za-z_][A-Za-z0-9_.]*|""[^""]*""|-?\d+)" +
                @"[ \t]+not[ \t]+in[ \t]+" +
                @"(?<right>[A-Za-z_][A-Za-z0-9_.]*|\[[^\]]*\]|""[^""]*"")",
                negate: true
            );

            line = ReplaceMembershipOperator(
                line,
                @"(?<left>[A-Za-z_][A-Za-z0-9_.]*|""[^""]*""|-?\d+)" +
                @"[ \t]+in[ \t]+" +
                @"(?<right>[A-Za-z_][A-Za-z0-9_.]*|\[[^\]]*\]|""[^""]*"")",
                negate: false
            );

            if (line != original)
                lines[i] = line;
        }

        return string.Join("\n", lines);
    }

    private static string ReplaceMembershipOperator(
        string line,
        string pattern,
        bool negate)
    {
        var regex = new Regex(pattern);

        return regex.Replace(line, match =>
        {
            if (IsInsideStringOrComment(line, match.Index))
                return match.Value;

            var left = match.Groups["left"].Value;
            var right = match.Groups["right"].Value;

            var replacement =
                $"SharpThonRuntime.Contains({right}, {left})";

            return negate ? "!" + replacement : replacement;
        });
    }

    private static string NormalizePythonOperators(string source)
    {
        source = NormalizePythonInOperator(source);

        source = ReplaceOutsideStringsAndComments(
            source,
            @"\bis\s+not\s+null\b",
            "!= null"
        );

        source = ReplaceOutsideStringsAndComments(
            source,
            @"\bis\s+null\b",
            "== null"
        );

        source = ReplaceOutsideStringsAndComments(
            source,
            @"\band\b",
            "&&"
        );

        source = ReplaceOutsideStringsAndComments(
            source,
            @"\bor\b",
            "||"
        );

        source = ReplaceOutsideStringsAndComments(
            source,
            @"\bnot\b\s*",
            "!"
        );

        return source;
    }

    private static string NormalizeNewTypeAliases(string source)
    {
        var regex = new Regex(
            @"\bnew\s+([A-Za-z_][A-Za-z0-9_]*(?:\s*<[^;\r\n(){}]*>)?\??)"
        );

        return ReplaceOutsideStringsAndComments(
            source,
            regex,
            match =>
            {
                var type = match.Groups[1].Value;
                return "new " + MapSharpThonTypeAliases(type);
            }
        );
    }

    private static string MapSharpThonTypeAliases(string type)
    {
        return Regex.Replace(
            type,
            @"\b(str|Any|set|tuple)\b",
            match => match.Value switch
            {
                "str" => "string",
                "Any" => "object",
                "set" => "HashSet<object>",
                "tuple" => "SharpThonTuple",
                _ => match.Value
            }
        );
    }

    private static string NormalizeInlineDictionaryLiterals(string source)
    {
        var result = new StringBuilder(source.Length);
        int i = 0;

        while (i < source.Length)
        {
            var c = source[i];

            if (c == '"' || c == '\'')
            {
                CopyString(source, ref i, result);
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < source.Length && source[i + 1] == '/'))
            {
                CopyToEndOfLine(source, ref i, result);
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                CopyBlockComment(source, ref i, result);
                continue;
            }

            if (c == '[' && IsAttributeLineAt(source, i))
            {
                var lineEnd = source.IndexOf('\n', i);
                if (lineEnd < 0)
                    lineEnd = source.Length;

                result.Append(source[i..lineEnd]);
                i = lineEnd;
                continue;
            }

            if (c == '{' && IsValueLiteralStart(source, i))
            {
                var end = FindMatchingDelimiter(source, i, '{', '}');

                if (end >= 0)
                {
                    var content = source.Substring(i + 1, end - i - 1);
                    var replacement = BuildDictionaryOrSetExpression(content);

                    if (replacement is not null)
                    {
                        result.Append(replacement);
                        i = end + 1;
                        continue;
                    }
                }
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    private static bool IsAttributeLineAt(string source, int index)
    {
        var lineStart = source.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var prefix = source[lineStart..index];

        if (prefix.Trim().Length != 0)
            return false;

        var lineEnd = source.IndexOf('\n', index);
        if (lineEnd < 0)
            lineEnd = source.Length;

        var line = StripTrailingComment(source[index..lineEnd]).Trim();

        return line.StartsWith('[') &&
               line.EndsWith(']');
    }

    private static bool IsValueLiteralStart(string source, int index)
    {
        int cursor = index - 1;

        while (cursor >= 0 && char.IsWhiteSpace(source[cursor]))
            cursor--;

        if (cursor < 0)
            return false;

        var previous = source[cursor];

        if (previous == '(' ||
            previous == '[' ||
            previous == ',' ||
            previous == '=' ||
            previous == ':' ||
            previous == '?')
            return true;

        var prefix = source[..index].TrimEnd();

        return prefix.EndsWith("return", StringComparison.Ordinal) ||
               prefix.EndsWith("in", StringComparison.Ordinal);
    }

    private static string? BuildDictionaryOrSetExpression(string content)
    {
        content = content.Trim();

        if (content.Length == 0)
            return "new Dictionary<object, object>()";

        var items = SplitTopLevelCommaSeparated(content)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        if (items.Count == 0)
            return "new Dictionary<object, object>()";

        var entries = new List<(string Key, string Value)>();
        int colonCount = 0;

        foreach (var item in items)
        {
            var colon = FindTopLevelColon(item);

            if (colon < 0)
                continue;

            colonCount++;

            var key = item[..colon].Trim();
            var value = item[(colon + 1)..].Trim();

            if (key.Length == 0 || value.Length == 0)
                return null;

            entries.Add((key, value));
        }

        if (colonCount == 0)
        {
            var setItems = items.Select(NormalizeNestedLiteralValue);
            return $"new HashSet<object> {{ {string.Join(", ", setItems)} }}";
        }

        if (colonCount != items.Count)
            return null;

        var convertedEntries = entries.Select(entry =>
            $"[{NormalizeNestedLiteralValue(entry.Key)}] = " +
            $"{NormalizeNestedLiteralValue(entry.Value)}");

        return
            "new Dictionary<object, object> " +
            $"{{ {string.Join(", ", convertedEntries)} }}";
    }

    private static string NormalizeNestedLiteralValue(string value)
    {
        value = value.Trim();

        if (value.StartsWith('[') &&
            FindMatchingDelimiter(value, 0, '[', ']') == value.Length - 1)
        {
            return NormalizeInlineListLiteralsInLine(
                value,
                allowAttribute: false
            );
        }

        if (value.StartsWith('{') &&
            FindMatchingDelimiter(value, 0, '{', '}') == value.Length - 1)
        {
            var content = value[1..^1];
            var nested = BuildDictionaryOrSetExpression(content);

            if (nested is not null)
                return nested;
        }

        return NormalizeInlineListLiteralsInLine(
            value,
            allowAttribute: false
        );
    }

    private static int FindTopLevelColon(string text)
    {
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;

        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < text.Length && text[i + 1] == '/'))
                break;

            switch (c)
            {
                case '(': parenDepth++; break;
                case ')': parenDepth--; break;
                case '[': bracketDepth++; break;
                case ']': bracketDepth--; break;
                case '{': braceDepth++; break;
                case '}': braceDepth--; break;
                case ':':
                    if (parenDepth == 0 &&
                        bracketDepth == 0 &&
                        braceDepth == 0)
                        return i;
                    break;
            }
        }

        return -1;
    }

    private static string ReplaceOutsideStringsAndComments(
        string code,
        Regex regex,
        MatchEvaluator evaluator)
    {
        return regex.Replace(code, match =>
        {
            if (IsInsideStringOrComment(code, match.Index))
                return match.Value;

            return evaluator(match);
        });
    }

    private sealed class IndentationFrame
    {
        public required int Indent { get; init; }
        public bool IsClass { get; init; }
        public bool IsInterface { get; init; }

        // Interface method bodies are not emitted; their indented lines are
        // treated as part of the declaration and skipped.
        public bool SuppressOutput { get; init; }
    }

    // Translates Python-style indentation blocks into braces:
    //
    //   if score > 10:                if (score > 10) {
    //       Write("high")        ->       Write("high")
    //   else:                         }
    //       Write("low")                else {
    //                                   Write("low")
    //                               }
    //
    // Brace-based syntax keeps working exactly as before. The returned map
    // contains one original source line per generated line so diagnostics
    // still point at the .spy file.
        private static bool TryCollectMultilineFunctionHeader(
        string[] sourceLines,
        ref int lineIndex,
        out string header)
    {
        header = "";
        var firstLine = sourceLines[lineIndex];
        var trimmed = firstLine.Trim();

        if (!Regex.IsMatch(
                trimmed,
                @"^(?:(?:public|private|protected|static|async)\s+)*def\s+[A-Za-z_]\w*\s*\("))
            return false;

        var depth = CountHeaderParentheses(firstLine);
        if (depth <= 0)
            return false;

        var endLine = lineIndex;
        var parts = new List<string> { trimmed };
        while (depth > 0 && endLine + 1 < sourceLines.Length)
        {
            endLine++;
            var nextLine = sourceLines[endLine];
            parts.Add(nextLine.Trim());
            depth += CountHeaderParentheses(nextLine);
        }

        if (depth != 0)
            return false;

        lineIndex = endLine;
        header = new string(' ', GetIndentationWidth(firstLine)) + string.Join(" ", parts);
        return true;
    }

    private static int CountHeaderParentheses(string line)
    {
        var depth = 0;
        var quote = '\0';
        var escaped = false;

        for (var index = 0; index < line.Length; index++)
        {
            var current = line[index];
            if (quote != '\0')
            {
                if (escaped)
                    escaped = false;
                else if (current == '\\')
                    escaped = true;
                else if (current == quote)
                    quote = '\0';
                continue;
            }

            if (current is '"' or '\'')
            {
                quote = current;
                continue;
            }

            if (current == '#' ||
                (current == '/' && index + 1 < line.Length && line[index + 1] == '/'))
                break;

            if (current == '(')
                depth++;
            else if (current == ')')
                depth--;
        }

        return depth;
    }

private static (string Code, List<int> LineMap) NormalizeIndentation(
        string source)
    {
        var lines = source.Split('\n');
        var docstringLines = SharpThonDocstringScanner.FindDocstringLineNumbers(source);
        var output = new List<string>(lines.Length);
        var lineMap = new List<int>(lines.Length);
        var frames = new Stack<IndentationFrame>();
        var braceClassDepths = new Stack<int>();
        var braceDepth = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var sourceLine = i;
            var raw = lines[i];
            if (docstringLines.Contains(sourceLine))
            {
                output.Add("");
                lineMap.Add(sourceLine + 1);
                continue;
            }

            if (TryCollectMultilineFunctionHeader(lines, ref i, out var collectedHeader))
                raw = collectedHeader;

            var trimmed = raw.Trim();
            var indent = GetIndentationWidth(raw);

            // Pop classes whose closing brace was already consumed.
            while (braceClassDepths.Count > 0 &&
                   braceDepth < braceClassDepths.Peek())
            {
                braceClassDepths.Pop();
            }

            var insideBraceClass = braceClassDepths.Count > 0;

            // Interface method bodies are declarations only; skip their
            // indented content.
            if (frames.Count > 0 &&
                frames.Peek().SuppressOutput &&
                indent > frames.Peek().Indent)
            {
                continue;
            }

            // Blank lines and comments never close a block.
            if (trimmed.Length == 0 || IsCommentOnlyLine(trimmed))
            {
                output.Add(raw);
                lineMap.Add(sourceLine + 1);
                continue;
            }

            while (frames.Count > 0 && indent <= frames.Peek().Indent)
            {
                var frame = frames.Pop();

                if (frame.SuppressOutput)
                    continue;

                output.Add("}");
                lineMap.Add(sourceLine + 1);
            }

            if (TryBuildPythonicHeader(
                    trimmed,
                    frames,
                    insideBraceClass,
                    out var header,
                    out var isClass,
                    out var isInterface,
                    out var suppressBody,
                    out var inlineBody))
            {
                output.Add(new string(' ', indent) + header);
                lineMap.Add(sourceLine + 1);

                if (suppressBody)
                {
                    frames.Push(new IndentationFrame
                    {
                        Indent = indent,
                        SuppressOutput = true
                    });
                    continue;
                }

                if (inlineBody is not null)
                {
                    foreach (var statement in SplitInlineStatements(inlineBody))
                    {
                        output.Add(new string(' ', indent + 4) + statement);
                        lineMap.Add(sourceLine + 1);
                    }

                    output.Add("}");
                    lineMap.Add(sourceLine + 1);
                    continue;
                }

                frames.Push(new IndentationFrame
                {
                    Indent = indent,
                    IsClass = isClass,
                    IsInterface = isInterface
                });
                continue;
            }

            // Inside a class, `self`/`cls` map to C#'s implicit `this`
            // because the receiver parameter is removed from methods. This
            // also covers Pythonic methods written inside brace-style classes.
            var outputLine = insideBraceClass
                ? NormalizeBraceMethodSelfParameter(raw, insideClass: true)
                : raw;

            if (frames.Any(frame => frame.IsClass) || insideBraceClass)
                outputLine = ReplaceSelfReferences(outputLine);

            output.Add(outputLine);
            lineMap.Add(sourceLine + 1);

            GetLineDepths(raw, out _, out _, out var braceNet);
            braceDepth += braceNet;

            // A brace-style class opens a tracked class body.
            if (IsBraceClassDeclaration(raw) && braceNet > 0)
                braceClassDepths.Push(braceDepth);
        }

        while (frames.Count > 0)
        {
            var frame = frames.Pop();

            if (frame.SuppressOutput)
                continue;

            output.Add("}");
            lineMap.Add(Math.Max(1, lines.Length));
        }

        return (string.Join("\n", output), lineMap);
    }

    private static bool IsBraceClassDeclaration(string line)
    {
        var code = StripTrailingComment(line).Trim();

        if (!Regex.IsMatch(
                code,
                @"^(?:(?:public|private|protected|static|abstract|sealed|partial)\s+)*class\s+[A-Za-z_][A-Za-z0-9_]*"))
            return false;

        return CountBraces(code, '{') > CountBraces(code, '}');
    }

    private static string NormalizeBraceMethodSelfParameter(
        string line,
        bool insideClass)
    {
        if (!insideClass)
            return line;

        var commentIndex = FindCommentStart(line);
        var comment = commentIndex >= 0 ? line[commentIndex..] : "";
        var code = commentIndex >= 0 ? line[..commentIndex] : line;

        var defIndex = code.IndexOf("def ", StringComparison.Ordinal);
        if (defIndex < 0)
            return line;

        var open = code.IndexOf('(', defIndex);
        if (open < 0)
            return line;

        var close = FindMatchingDelimiter(code, open, '(', ')');
        if (close < 0)
            return line;

        var parameters = code[open..(close + 1)];
        var normalized = MaybeRemovePythonicSelfParameter(
            parameters,
            insideClass: true
        );

        if (normalized == parameters)
            return line;

        return
            code[..open] +
            normalized +
            code[(close + 1)..] +
            comment;
    }

    private static int GetIndentationWidth(string line)
    {
        int width = 0;

        foreach (var c in line)
        {
            if (c == ' ')
                width++;
            else if (c == '\t')
                width += 4;
            else
                break;
        }

        return width;
    }

    private static bool IsCommentOnlyLine(string trimmed)
    {
        return trimmed.StartsWith('#') ||
               trimmed.StartsWith("//", StringComparison.Ordinal) ||
               trimmed.StartsWith("/*", StringComparison.Ordinal) ||
               trimmed.StartsWith('*');
    }

    private static bool TryBuildPythonicHeader(
        string trimmedLine,
        Stack<IndentationFrame> frames,
        bool insideBraceClass,
        out string header,
        out bool isClass,
        out bool isInterface,
        out bool suppressBody,
        out string? inlineBody)
    {
        header = "";
        isClass = false;
        isInterface = false;
        suppressBody = false;
        inlineBody = null;

        // A brace-style block header such as `class Dog : Animal {` also
        // contains a top-level colon. Do not mistake its inheritance colon for
        // a Python-style suite colon.
        if (IsBlockHeaderLine(trimmedLine))
            return false;

        var commentIndex = FindCommentStart(trimmedLine);
        var comment = commentIndex >= 0
            ? trimmedLine[commentIndex..]
            : "";
        var code = commentIndex >= 0
            ? trimmedLine[..commentIndex]
            : trimmedLine;

        code = code.TrimEnd();

        // Find the suite colon at the top level. Colons inside parameter
        // lists, type hints, strings, lists, and dictionaries are ignored.
        var colonIndex = FindTopLevelColon(code);

        if (colonIndex < 0)
            return false;

        var headerCode = code[..colonIndex].TrimEnd();
        var inline = code[(colonIndex + 1)..].Trim();

        if (headerCode.Length == 0)
            return false;

        if (inline.Length > 0)
            inlineBody = inline;

        code = headerCode;

        var suffix = comment.Length > 0 ? " " + comment : "";

        var conditional = Regex.Match(
            code,
            @"^(?<keyword>if|elif|while)\s+(?<condition>.+)$"
        );

        if (conditional.Success)
        {
            var keyword = conditional.Groups["keyword"].Value;
            var condition = NormalizePythonicCondition(
                conditional.Groups["condition"].Value
            );

            header = $"{keyword} ({condition}) {{{suffix}";
            return true;
        }

        var elseIf = Regex.Match(
            code,
            @"^else\s+if\s+(?<condition>.+)$"
        );

        if (elseIf.Success)
        {
            var condition = NormalizePythonicCondition(
                elseIf.Groups["condition"].Value
            );

            header = $"elif ({condition}) {{{suffix}";
            return true;
        }

        if (code == "else")
        {
            header = $"else {{{suffix}";
            return true;
        }

        var asyncForLoop = Regex.Match(
            code,
            @"^async\s+for\s+(?<variable>[A-Za-z_][A-Za-z0-9_]*)\s+in\s+(?<expression>.+)$"
        );

        if (asyncForLoop.Success)
        {
            header =
                $"await foreach (var {asyncForLoop.Groups["variable"].Value} in " +
                $"{asyncForLoop.Groups["expression"].Value.Trim()}) {{{suffix}";
            return true;
        }

        var asyncWith = Regex.Match(
            code,
            @"^async\s+with\s+await\s+(?<expression>.+)\s+as\s+" +
            @"(?<variable>[A-Za-z_][A-Za-z0-9_]*)$"
        );

        if (asyncWith.Success)
        {
            header =
                $"await using (var {asyncWith.Groups["variable"].Value} = " +
                $"await {asyncWith.Groups["expression"].Value.Trim()}) {{{suffix}";
            return true;
        }

        var cStyleForLoop = Regex.Match(
            code,
            @"^for\s*\(\s*(?<variable>[A-Za-z_]\w*)\s*=\s*(?<initial>[^,;]+?)\s*[,;]\s*(?<condition>[^,;]+?)\s*[,;]\s*(?<increment>.+?)\s*\)$"
        );

        if (cStyleForLoop.Success)
        {
            header =
                $"for (int {cStyleForLoop.Groups["variable"].Value} = " +
                $"{cStyleForLoop.Groups["initial"].Value.Trim()}; " +
                $"{cStyleForLoop.Groups["condition"].Value.Trim()}; " +
                $"{cStyleForLoop.Groups["increment"].Value.Trim()}) {{{suffix}";
            return true;
        }

        var forLoop = Regex.Match(
            code,
            @"^for\s+(?<variable>[A-Za-z_][A-Za-z0-9_]*)\s+in\s+(?<expression>.+)$"
        );

        if (forLoop.Success)
        {
            header =
                $"for ({forLoop.Groups["variable"].Value} in " +
                $"{forLoop.Groups["expression"].Value.Trim()}) {{{suffix}";
            return true;
        }

        var function = Regex.Match(
            code,
            @"^(?<modifiers>(?:(?:public|private|protected|static|async)\s+)*)" +
            @"def\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*" +
            @"(?<parameters>\(.*\))\s*" +
            @"(?:->\s*(?<returnType>.+))?$"
        );

        if (function.Success)
        {
            var insideInterface =
                frames.Any(frame => frame.IsInterface);

            var insideClass =
                insideBraceClass ||
                insideInterface ||
                frames.Any(frame => frame.IsClass);

            var parameters = MaybeRemovePythonicSelfParameter(
                function.Groups["parameters"].Value,
                insideClass
            );

            var returnType = function.Groups["returnType"].Success
                ? $" -> {function.Groups["returnType"].Value.Trim()}"
                : "";

            // Interface methods are declarations. Emit them without a body
            // and ignore any indented `pass`/`...` lines.
            if (insideInterface)
            {
                header =
                    $"{function.Groups["modifiers"].Value}" +
                    $"def {function.Groups["name"].Value}{parameters}" +
                    $"{returnType}{suffix}";
                suppressBody = true;
                return true;
            }

            header =
                $"{function.Groups["modifiers"].Value}" +
                $"def {function.Groups["name"].Value}{parameters}" +
                $"{returnType} {{{suffix}";
            return true;
        }

        var classDecl = Regex.Match(
            code,
            @"^(?<modifiers>(?:(?:public|private|protected|static)\s+)*)" +
            @"(?<keyword>class|interface)\s+" +
            @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*" +
            @"(?<bases>\([^)]*\))?$"
        );

        if (classDecl.Success)
        {
            var bases = classDecl.Groups["bases"].Success
                ? classDecl.Groups["bases"].Value.Trim()[1..^1].Trim()
                : "";

            var inheritance = bases.Length > 0
                ? $" : {bases}"
                : "";

            header =
                $"{classDecl.Groups["modifiers"].Value}" +
                $"{classDecl.Groups["keyword"].Value} " +
                $"{classDecl.Groups["name"].Value}{inheritance} {{{suffix}";

            isClass = classDecl.Groups["keyword"].Value == "class";
            isInterface = classDecl.Groups["keyword"].Value == "interface";
            return true;
        }

        if (code == "try")
        {
            header = $"try {{{suffix}";
            return true;
        }

        var catchClause = Regex.Match(
            code,
            @"^(?:except|catch)\s*(?<specifier>.*)$"
        );

        if (catchClause.Success)
        {
            var specifier = catchClause.Groups["specifier"].Value.Trim();

            if (specifier.Length == 0)
            {
                header = $"catch {{{suffix}";
                return true;
            }

            var asMatch = Regex.Match(
                specifier,
                @"^(?<type>[A-Za-z_][A-Za-z0-9_.]*)\s+as\s+" +
                @"(?<name>[A-Za-z_][A-Za-z0-9_]*)$"
            );

            if (asMatch.Success)
            {
                header =
                    $"catch ({asMatch.Groups["type"].Value} as " +
                    $"{asMatch.Groups["name"].Value}) {{{suffix}";
                return true;
            }

            var pythonAsMatch = Regex.Match(
                specifier,
                @"^(?<type>[A-Za-z_][A-Za-z0-9_.]*)\s+" +
                @"(?<name>[A-Za-z_][A-Za-z0-9_]*)$"
            );

            if (pythonAsMatch.Success)
            {
                header =
                    $"catch ({pythonAsMatch.Groups["type"].Value} as " +
                    $"{pythonAsMatch.Groups["name"].Value}) {{{suffix}";
                return true;
            }

            if (Regex.IsMatch(specifier, @"^[A-Za-z_][A-Za-z0-9_.]*$"))
            {
                header = $"catch ({specifier}) {{{suffix}";
                return true;
            }

            return false;
        }

        if (code == "finally")
        {
            header = $"finally {{{suffix}";
            return true;
        }

        if (code == "get")
        {
            header = $"get {{{suffix}";
            return true;
        }

        var setAccessor = Regex.Match(
            code,
            @"^set\s*(?:\([^)]*\))?$"
        );

        if (setAccessor.Success)
        {
            header = $"set (value) {{{suffix}";
            return true;
        }

        if (code == "go")
        {
            header = $"go {{{suffix}";
            return true;
        }

        if (code == "await go")
        {
            header = $"await go {{{suffix}";
            return true;
        }

        // Property: Name -> Type:
        var property = Regex.Match(
            code,
            @"^(?<modifiers>(?:(?:public|private|protected|static)\s+)*)" +
            @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*->\s*(?<type>.+)$"
        );

        if (property.Success)
        {
            // Inline property bodies would need a get accessor; keep the
            // existing multi-line form for properties.
            if (inlineBody is not null)
                return false;

            header =
                $"{property.Groups["modifiers"].Value}" +
                $"{property.Groups["name"].Value} -> " +
                $"{property.Groups["type"].Value.Trim()} {{{suffix}";
            return true;
        }

        return false;
    }

    private static List<string> SplitInlineStatements(string body)
    {
        var result = new List<string>();
        var current = new StringBuilder();

        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        foreach (var c in body)
        {
            if (inString)
            {
                current.Append(c);

                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                current.Append(c);
                continue;
            }

            switch (c)
            {
                case '(': parenDepth++; break;
                case ')': parenDepth--; break;
                case '[': bracketDepth++; break;
                case ']': bracketDepth--; break;
                case '{': braceDepth++; break;
                case '}': braceDepth--; break;
                case ';':
                    if (parenDepth == 0 &&
                        bracketDepth == 0 &&
                        braceDepth == 0)
                    {
                        var statement = current.ToString().Trim();

                        if (statement.Length > 0)
                            result.Add(statement);

                        current.Clear();
                        continue;
                    }
                    break;
            }

            current.Append(c);
        }

        var last = current.ToString().Trim();

        if (last.Length > 0)
            result.Add(last);

        return result;
    }

    private static string NormalizePythonicCondition(string condition)
    {
        condition = condition.Trim();

        // The header template adds exactly one pair of parentheses. If the
        // source already wrote them, strip the outer pair first so we do not
        // generate `if ((condition))`.
        if (condition.StartsWith('(') &&
            FindMatchingDelimiter(condition, 0, '(', ')') == condition.Length - 1)
        {
            return condition[1..^1].Trim();
        }

        return condition;
    }

    private static string MaybeRemovePythonicSelfParameter(
        string parameters,
        bool insideClass)
    {
        if (!insideClass ||
            !parameters.StartsWith('(') ||
            !parameters.EndsWith(')'))
            return parameters;

        var inner = parameters[1..^1];
        var parts = SplitTopLevelCommaSeparated(inner);

        if (parts.Count == 0)
            return parameters;

        var first = parts[0].Trim();

        if (!Regex.IsMatch(first, @"^(?:self|cls)\s*(?::|$)"))
            return parameters;

        parts.RemoveAt(0);

        return "(" + string.Join(", ", parts) + ")";
    }

    private static string ReplaceSelfReferences(string line)
    {
        line = ReplaceOutsideStringsAndComments(
            line,
            @"\bself\b",
            "this"
        );

        line = ReplaceOutsideStringsAndComments(
            line,
            @"\bcls\b",
            "this"
        );

        return line;
    }

    private static string NormalizePostfixFunctionReturnTypes(string source)
    {
        var lines = source.Split('\n');
        var functionDeclarationIndex = -1;
        var functionBraceDepth = 0;
        var closedFunctionLineIndex = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var codeLine = RemoveLineComment(rawLine);

            // A postfix return type may be placed on the line immediately after
            // the closing brace. Check that before treating this line as the
            // beginning of another declaration.
            if (
                functionDeclarationIndex >= 0 &&
                closedFunctionLineIndex >= 0 &&
                i == closedFunctionLineIndex + 1)
            {
                if (TryExtractPostfixReturnType(
                        codeLine,
                        out var nextLineReturnType,
                        out _))
                {
                    AddReturnTypeToFunctionDeclaration(
                        lines,
                        functionDeclarationIndex,
                        nextLineReturnType
                    );

                    lines[i] = PreserveIndentationAsBlank(rawLine);
                    functionDeclarationIndex = -1;
                    functionBraceDepth = 0;
                    closedFunctionLineIndex = -1;
                    continue;
                }

                // There is no postfix return type, so the current line belongs
                // to the normal top-level stream and must be processed again by
                // the declaration detector below.
                functionDeclarationIndex = -1;
                functionBraceDepth = 0;
                closedFunctionLineIndex = -1;
            }

            if (functionDeclarationIndex < 0)
            {
                if (!Regex.IsMatch(
                        codeLine,
                        @"^\s*(?:(?:public|private|protected|static)\s+)*def\s+[A-Za-z_][A-Za-z0-9_]*\s*\("))
                {
                    continue;
                }

                var openingBraces = CountBraces(codeLine, '{');
                var closingBraces = CountBraces(codeLine, '}');

                if (openingBraces <= closingBraces)
                    continue;

                functionDeclarationIndex = i;
                functionBraceDepth = openingBraces - closingBraces;
                closedFunctionLineIndex = -1;
                continue;
            }

            functionBraceDepth +=
                CountBraces(codeLine, '{') -
                CountBraces(codeLine, '}');

            if (functionBraceDepth > 0)
                continue;

            var closeBraceIndex = codeLine.LastIndexOf('}');
            if (closeBraceIndex >= 0)
            {
                var suffix = codeLine[(closeBraceIndex + 1)..];

                if (TryExtractPostfixReturnType(
                        suffix,
                        out var returnType,
                        out var consumedLength))
                {
                    AddReturnTypeToFunctionDeclaration(
                        lines,
                        functionDeclarationIndex,
                        returnType
                    );

                    var rawSuffixStart = closeBraceIndex + 1;
                    var rawSuffixEnd = Math.Min(
                        rawLine.Length,
                        rawSuffixStart + consumedLength
                    );

                    lines[i] = rawLine.Remove(
                        rawSuffixStart,
                        rawSuffixEnd - rawSuffixStart
                    );

                    functionDeclarationIndex = -1;
                    functionBraceDepth = 0;
                    closedFunctionLineIndex = -1;
                    continue;
                }

                closedFunctionLineIndex = i;
            }
        }

        return string.Join("\n", lines);
    }

    private static bool TryExtractPostfixReturnType(
        string suffix,
        out string returnType,
        out int consumedLength)
    {
        returnType = "";
        consumedLength = 0;

        var match = Regex.Match(
            suffix,
            @"^\s*->\s*([A-Za-z_][A-Za-z0-9_]*(?:\s*<[^{}\r\n]*>)?)"
        );

        if (!match.Success)
            return false;

        returnType = match.Groups[1].Value.Trim();
        consumedLength = match.Length;
        return true;
    }

    private static void AddReturnTypeToFunctionDeclaration(
        string[] lines,
        int declarationIndex,
        string returnType)
    {
        var declaration = lines[declarationIndex];
        var openBraceIndex = declaration.IndexOf('{');

        if (openBraceIndex < 0)
            return;

        // Avoid duplicating an already-canonical return type.
        var header = declaration[..openBraceIndex];
        if (Regex.IsMatch(
                header,
                @"->\s*[A-Za-z_][A-Za-z0-9_]*(?:\s*<[^{}]*>)?"))
        {
            return;
        }

        lines[declarationIndex] =
            header.TrimEnd() +
            $" -> {returnType} " +
            declaration[openBraceIndex..];
    }

    private static string PreserveIndentationAsBlank(string rawLine)
    {
        var indentationLength = 0;

        while (
            indentationLength < rawLine.Length &&
            (rawLine[indentationLength] == ' ' ||
             rawLine[indentationLength] == '\t'))
        {
            indentationLength++;
        }

        return rawLine[..indentationLength];
    }

    private static string NormalizePythonLiterals(string source)
    {
        var result = new StringBuilder(source.Length);
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < source.Length; i++)
        {
            var c = source[i];

            if (inString)
            {
                result.Append(c);
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                result.Append(c);
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < source.Length &&
                       (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                    i++;

                var word = source[start..i];
                result.Append(word switch
                {
                    "True" => "true",
                    "False" => "false",
                    "None" => "null",
                    _ => word
                });
                i--;
                continue;
            }

            result.Append(c);
        }

        return result.ToString();
    }

    private static string NormalizeAsyncLambdaExpressions(string source)
    {
        var regex = new Regex(
            @"(?<![A-Za-z0-9_])async\s+lambda\s+" +
            @"(?<parameters>[A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*)\s*:"
        );
        var matches = regex.Matches(source);
        if (matches.Count == 0)
            return source;

        var builder = new StringBuilder(source.Length);
        var copiedThrough = 0;

        foreach (Match match in matches)
        {
            if (match.Index < copiedThrough ||
                IsInsideStringOrComment(source, match.Index))
                continue;

            var bodyStart = match.Index + match.Length;
            while (bodyStart < source.Length &&
                   char.IsWhiteSpace(source[bodyStart]) &&
                   source[bodyStart] != '\n')
            {
                bodyStart++;
            }

            var bodyEnd = FindAsyncLambdaBodyEnd(source, bodyStart);
            if (bodyEnd <= bodyStart)
                continue;

            builder.Append(source, copiedThrough, match.Index - copiedThrough);
            builder.Append("async (");
            builder.Append(match.Groups["parameters"].Value);
            builder.Append(") => ");
            builder.Append(NormalizeAsyncLambdaExpressions(
                source.Substring(bodyStart, bodyEnd - bodyStart)
            ));
            copiedThrough = bodyEnd;
        }

        if (copiedThrough == 0)
            return source;

        builder.Append(source, copiedThrough, source.Length - copiedThrough);
        return builder.ToString();
    }

    private static int FindAsyncLambdaBodyEnd(string source, int bodyStart)
    {
        var parenthesisDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inString = false;
        var escaped = false;
        var quote = '\0';

        for (var index = bodyStart; index < source.Length; index++)
        {
            var value = source[index];

            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (value == '\\')
                    escaped = true;
                else if (value == quote)
                    inString = false;
                continue;
            }

            if (value is '"' or '\'')
            {
                inString = true;
                quote = value;
                continue;
            }

            if (value == '#' ||
                (value == '/' &&
                 index + 1 < source.Length &&
                 source[index + 1] is '/' or '*'))
            {
                if (parenthesisDepth == 0 &&
                    bracketDepth == 0 &&
                    braceDepth == 0)
                    return index;
            }

            if (parenthesisDepth == 0 &&
                bracketDepth == 0 &&
                braceDepth == 0 &&
                value is ',' or ';' or '\n')
                return index;

            switch (value)
            {
                case '(': parenthesisDepth++; break;
                case ')':
                    if (parenthesisDepth == 0 &&
                        bracketDepth == 0 &&
                        braceDepth == 0)
                        return index;
                    parenthesisDepth--;
                    break;
                case '[': bracketDepth++; break;
                case ']':
                    if (bracketDepth == 0 &&
                        parenthesisDepth == 0 &&
                        braceDepth == 0)
                        return index;
                    bracketDepth--;
                    break;
                case '{': braceDepth++; break;
                case '}':
                    if (braceDepth == 0 &&
                        parenthesisDepth == 0 &&
                        bracketDepth == 0)
                        return index;
                    braceDepth--;
                    break;
            }
        }

        return source.Length;
    }

    private static string NormalizeInlineListLiterals(string source)
    {
        var lines = source.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = NormalizeInlineListLiteralsInLine(
                lines[i],
                allowAttribute: true
            );
        }

        return string.Join("\n", lines);
    }

    private static string NormalizeInlineListLiteralsInLine(
        string source,
        bool allowAttribute)
    {
        var result = new StringBuilder(source.Length);
        int i = 0;

        while (i < source.Length)
        {
            var c = source[i];

            if (c == '"' || c == '\'')
            {
                CopyString(source, ref i, result);
                continue;
            }

            if (c == '#' ||
                (c == '/' && i + 1 < source.Length && source[i + 1] == '/'))
            {
                CopyToEndOfLine(source, ref i, result);
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                CopyBlockComment(source, ref i, result);
                continue;
            }

            if (c == '[')
            {
                // Attribute lines are passed through untouched. They are not
                // list literals, even though they start with '['.
                if (allowAttribute && IsAttributeLine(source))
                {
                    result.Append(source[i..]);
                    break;
                }

                // A list used as a dictionary value must stay in its original
                // SharpThon form so Parser.DictionaryLiteral can consume it
                // recursively. If we normalize it first, the value becomes a
                // C# collection initializer that ValueLiteral does not parse as
                // a nested collection, which can make the whole dictionary fall
                // through to SetLiteral and produce malformed C#.
                if (IsIndexerBracket(source, i) ||
                    IsAfterDictionaryColon(source, i))
                {
                    result.Append(c);
                    i++;
                    continue;
                }

                int end = FindMatchingDelimiter(source, i, '[', ']');
                if (end < 0)
                {
                    result.Append(c);
                    i++;
                    continue;
                }

                var content = source[(i + 1)..end];
                var normalizedContent = NormalizeInlineListLiteralsInLine(
                    content,
                    allowAttribute: false
                );

                // Multi-line lists are normally joined before this stage.
                // Keep this guard for direct callers (for example the LSP).
                normalizedContent = Regex.Replace(
                    normalizedContent,
                    @"\s*\r?\n\s*",
                    " "
                ).Trim();

                // Preserve useful element types for untyped list literals. This is
                // important for LINQ: `numbers = [1, 2, 3]` must become a
                // `List<int>`, otherwise a lambda parameter is inferred as object
                // and expressions such as `x % 2` cannot compile. Mixed/unknown
                // lists intentionally remain `List<object?>`.
                var elementType = InferNormalizedListElementType(normalizedContent);

                result.Append("new List<")
                      .Append(elementType)
                      .Append("> { ")
                      .Append(normalizedContent)
                      .Append(" }");
                i = end + 1;
                continue;
            }

            result.Append(c);
            i++;
        }

        return result.ToString();
    }

    private static bool IsAttributeLine(string line)
    {
        var trimmed = StripTrailingComment(line).Trim();
        return trimmed.StartsWith('[') && trimmed.EndsWith(']');
    }

    private static bool IsAfterDictionaryColon(string source, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(source[i]))
                continue;

            return source[i] == ':';
        }

        return false;
    }

    private static string InferNormalizedListElementType(string content)
    {
        var items = SplitTopLevelCommaSeparated(content);

        if (items.Count == 0)
            return "object?";

        string? firstType = null;

        foreach (var raw in items)
        {
            var item = raw.Trim();
            if (item.Length == 0)
                continue;

            string type;

            if (Regex.IsMatch(item, @"^-?\d+$"))
                type = "int";
            else if (Regex.IsMatch(item, @"^-?\d+\.\d+(?:[fF])?$"))
                type = item.EndsWith("f", StringComparison.OrdinalIgnoreCase)
                    ? "float"
                    : "double";
            else if (item is "true" or "false")
                type = "bool";
            else if (item.StartsWith("\"") && item.EndsWith("\""))
                type = "string";
            else if (item.StartsWith("new List<", StringComparison.Ordinal))
                type = GetConstructedCollectionType(item, "new ");
            else if (item.StartsWith("new Dictionary<", StringComparison.Ordinal))
                type = GetConstructedCollectionType(item, "new ");
            else
                return "object?";

            if (firstType == null)
            {
                firstType = type;
                continue;
            }

            if (!string.Equals(firstType, type, StringComparison.Ordinal))
                return "object?";
        }

        return firstType ?? "object?";
    }

    private static string GetConstructedCollectionType(string value, string prefix)
    {
        value = value.Trim();

        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return "object?";

        // Keep the complete generic type, including nested arguments:
        //   new List<int>       -> List<int>
        //   new List<List<int>> -> List<List<int>>
        //   new Dictionary<string, int> -> Dictionary<string, int>
        var type = value[prefix.Length..].Trim();
        var braceIndex = type.IndexOf('{');
        if (braceIndex >= 0)
            type = type[..braceIndex].Trim();

        return type.EndsWith(">", StringComparison.Ordinal)
            ? type
            : "object?";
    }

    private static List<string> SplitTopLevelCommaSeparated(string content)
    {
        var result = new List<string>();
        var start = 0;
        var parenDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = 0; i < content.Length; i++)
        {
            var c = content[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '\"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            switch (c)
            {
                case '(': parenDepth++; break;
                case ')': parenDepth--; break;
                case '{': braceDepth++; break;
                case '}': braceDepth--; break;
                case '[': bracketDepth++; break;
                case ']': bracketDepth--; break;
                case ',':
                    if (parenDepth == 0 && braceDepth == 0 && bracketDepth == 0)
                    {
                        result.Add(content[start..i]);
                        start = i + 1;
                    }
                    break;
            }
        }

        result.Add(content[start..]);
        return result;
    }

    private static bool IsIndexerBracket(string source, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(source[i]))
                continue;

            var c = source[i];
            return char.IsLetterOrDigit(c) || c == '_' || c == ']' || c == ')';
        }

        return false;
    }

    private static int FindMatchingBracket(string source, int start, char open, char close)
    {
        int depth = 0;
        bool inString = false;
        char quote = '\0';
        bool escaped = false;

        for (int i = start; i < source.Length; i++)
        {
            var c = source[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == open)
                depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    // FUNCTION RETURN TYPE INFERENCE

    private static bool IsFunctionDeclaration(
        string code)
    {
        /*
         * Supports:
         *
         * def foo()
         * public def foo()
         * private def foo()
         * static def foo()
         *
         * and:
         *
         * def foo() -> int
         * public def foo() -> str
         */

        return Regex.IsMatch(
            code,
            @"^(?:(?:public|private|protected|static|async)\s+)*def\s+[A-Za-z_][A-Za-z0-9_]*\s*\("
        );
    }

    private static bool IsAsyncFunctionDeclaration(string code)
    {
        var match = Regex.Match(
            StripTrailingComment(code),
            @"^((?:(?:public|private|protected|static|async)\s+)*)def\b"
        );

        return match.Success &&
               Regex.IsMatch(match.Groups[1].Value, @"\basync\b");
    }

    private static string InferFunctionReturnType(
        string[] sourceLines,
        int declarationLine)
    {
        var declaration =
            sourceLines[declarationLine];

        /*
         * Explicit return type always wins.
         *
         * Example:
         *
         * def foo() -> int
         *
         * The parser has already generated int.
         */
        if (Regex.IsMatch(
                declaration,
                @"->\s*[A-Za-z_][A-Za-z0-9_]*"
            ))
        {
            return "";
        }

        if (IsAsyncGeneratorFunction(sourceLines, declarationLine))
            return "dynamic";

        /*
         * Find the function body.
         */
        int braceDepth = 0;
        bool bodyStarted = false;

        for (int i = declarationLine;
             i < sourceLines.Length;
             i++)
        {
            var line =
                RemoveLineComment(
                    sourceLines[i]
                );

            foreach (char c in line)
            {
                if (c == '{')
                {
                    braceDepth++;
                    bodyStarted = true;
                }
                else if (c == '}')
                {
                    braceDepth--;
                }
            }

            if (i == declarationLine &&
                !bodyStarted)
            {
                continue;
            }

            /*
             * Look for a return with an expression.
             *
             * return "hello"
             * return x
             * return x + y
             */
            if (Regex.IsMatch(
                    line,
                    @"\breturn\s+.+"
                ))
            {
                return "object";
            }

            /*
             * Function body finished.
             */
            if (bodyStarted && braceDepth <= 0)
                break;
        }

        /*
         * No explicit return expression:
         *
         * def foo() {
         *     Write("hello")
         * }
         *
         * => void
         */
        return "void";
    }

    private static string RemoveLineComment(
        string line)
    {
        // String-aware; a `//` or `#` inside a string is not a comment.
        return StripTrailingComment(line);
    }

    private static string ReplaceInferredFunctionReturnType(
    string transpiledDeclaration,
    string inferredType)
{
    // Empty means the function already has an explicit return type.
    if (string.IsNullOrEmpty(inferredType))
        return transpiledDeclaration;

    /*
     * Parser currently generates:
     *
     * static object foo()
     *
     * for functions without an explicit return type.
     *
     * Replace only the "object" return type.
     */
    var match = Regex.Match(
        transpiledDeclaration,
        @"^(\s*(?:(?:public|private|protected|static)\s+)*)object(\s+[A-Za-z_][A-Za-z0-9_]*\s*\()"
    );

    if (!match.Success)
        return transpiledDeclaration;

    var prefix = match.Groups[1].Value;
    var functionPart = match.Groups[2].Value;

    var suffixStart = match.Index + match.Length;
    var suffix = transpiledDeclaration.Substring(suffixStart);

    return prefix
        + inferredType
        + functionPart
        + suffix;
}

    // FORMATTING

    private static (
        string Code,
        List<int> SourceLineNumbers
    ) FormatResults(
        List<string> results,
        List<int> sourceLineNumbers)
    {
        var finalLines = new List<string>();
        var finalSourceLines = new List<int>();

        for (int i = 0;
             i < results.Count;
             i++)
        {
            var line = results[i];

            var trimmed = line.Trim();

            var codePart =
                trimmed.Contains("//")
                    ? trimmed.Split("//")[0].Trim()
                    : trimmed;

            // Attribute lines are complete on their own and must not get a
            // trailing semicolon.
            var isAttribute =
                codePart.StartsWith('[') &&
                codePart.EndsWith(']');

            if (
                string.IsNullOrEmpty(codePart) ||
                isAttribute ||
                codePart.EndsWith(';') ||
                codePart.EndsWith('{') ||
                codePart.EndsWith('}')
            )
            {
                finalLines.Add(line);
            }
            else
            {
                finalLines.Add(line + ";");
            }

            finalSourceLines.Add(
                sourceLineNumbers[i]
            );
        }

        int indent = 0;

        var formatted =
            new List<string>();

        for (int i = 0;
             i < finalLines.Count;
             i++)
        {
            var trimmed =
                finalLines[i].Trim();

            if (trimmed.StartsWith("}"))
                indent--;

            formatted.Add(
                new string(
                    ' ',
                    Math.Max(0, indent) * 4
                ) + trimmed
            );

            if (trimmed.EndsWith("{"))
                indent++;
        }

        return (
            string.Join(
                "\n",
                formatted
            ),
            finalSourceLines
        );
    }

    private static string FixFloatLiterals(string code)
    {
        // SharpThon supports both: 
        //   float x = 3.14
        //   x: float = 3.14
        // C# requires the f suffix for float literals.
        // Do not touch string literals or literals that already have a suffix.

        code = Regex.Replace(
            code,
            @"\bfloat\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(-?\d+(?:\.\d+)?)(?![fFdDmM])",
            m => $"float {m.Groups[1].Value} = {m.Groups[2].Value}f"
        );

        code = Regex.Replace(
            code,
            @"\b([A-Za-z_][A-Za-z0-9_]*)\s*:\s*float\s*=\s*(-?\d+(?:\.\d+)?)(?![fFdDmM])",
            m => $"{m.Groups[1].Value}: float = {m.Groups[2].Value}f"
        );

        return code;
    }

    private static (string Code, string Comment) SplitSharpThonComment(
        string line)
    {
        bool inString = false;
        char stringQuote = '\0';
        bool escaped = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\' && inString)
            {
                escaped = true;
                continue;
            }

            if (inString)
            {
                if (c == stringQuote)
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                stringQuote = c;
                continue;
            }

            // Python/SharpThon style comment
            if (c == '#')
            {
                return (
                    line[..i],
                    "//" + line[i..]
                );
            }

            // C# style comment
            if (c == '/' &&
                i + 1 < line.Length &&
                line[i + 1] == '/')
            {
                return (
                    line[..i],
                    line[i..]
                );
            }
        }

        return (line, "");
    }

    private static string CollapseMultilineDictionaries(string source)
    {
        var lines = source.Split('\n');
        var result = new List<string>();

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            // Dictionary assignment:
            // data = {
            // data: dict[str, int] = {
            bool startsDictionary =
                Regex.IsMatch(
                    line,
                    @"^\s*[A-Za-z_][A-Za-z0-9_]*\s*(?::\s*dict\s*\[[^\]]+\])?\s*=\s*\{\s*$"
                );

            if (!startsDictionary)
            {
                result.Add(line);
                continue;
            }

            var combined = line.TrimEnd();
            int depth = 1;

            while (depth > 0 && i + 1 < lines.Length)
            {
                i++;

                var nextLine = lines[i].Trim();

                if (nextLine.Length == 0)
                    continue;

                combined += " " + nextLine;

                depth += CountBraces(nextLine, '{');
                depth -= CountBraces(nextLine, '}');
            }

            result.Add(combined);
        }

        return string.Join("\n", result);
    }

    private static bool IsMultilineListStart(string code)
    {
        return Regex.IsMatch(
            code,
            @"^[A-Za-z_][A-Za-z0-9_]*\s*(?::\s*[^=]+)?\s*=\s*\[\s*$"
        );
    }

    private static string CollectMultilineList(
        string firstLine,
        string[] sourceLines,
        ref int lineNumber)
    {
        var lines = new List<string>
        {
            firstLine.Trim()
        };

        var bracketDepth = CountBraces(firstLine, '[')
                         - CountBraces(firstLine, ']');

        while (
            bracketDepth > 0 &&
            lineNumber + 1 < sourceLines.Length
        )
        {
            lineNumber++;

            var nextLine = sourceLines[lineNumber];
            lines.Add(nextLine.Trim());

            bracketDepth += CountBraces(nextLine, '[');
            bracketDepth -= CountBraces(nextLine, ']');
        }

        return string.Join(" ", lines);
    }

    private static bool IsMultilineDictionaryStart(string code)
    {
        return Regex.IsMatch(
            code,
            @"^[A-Za-z_][A-Za-z0-9_]*\s*(?::\s*[^=]+)?\s*=\s*\{\s*$"
        );
    }
    
    private static string CollectMultilineDictionary(
        string firstLine,
        string[] sourceLines,
        ref int lineNumber)
    {
        var lines = new List<string>
        {
            firstLine.Trim()
        };

        var depth = CountBraces(firstLine, '{')
                - CountBraces(firstLine, '}');

        while (
            depth > 0 &&
            lineNumber + 1 < sourceLines.Length
        )
        {
            lineNumber++;

            var nextLine = sourceLines[lineNumber];

            lines.Add(nextLine.Trim());

            depth += CountBraces(nextLine, '{');
            depth -= CountBraces(nextLine, '}');
        }

        return string.Join(" ", lines);
    }

    private static bool HasExplicitAccessModifier(string code)
    {
        var match = Regex.Match(
            code,
            @"^((?:(?:public|private|protected|static|async)\s+)*)def\b"
        );

        return match.Success &&
               Regex.IsMatch(
                   match.Groups[1].Value,
                   @"\b(?:public|private|protected)\b"
               );
    }

    private static bool IsTypeDeclaration(string code)
    {
        return Regex.IsMatch(
            code,
            @"^(?:(?:public|private|protected)\s+)?(class|interface)\s+[A-Za-z_][A-Za-z0-9_]*"
        );
    }
}