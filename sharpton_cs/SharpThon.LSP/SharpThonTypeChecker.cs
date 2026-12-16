using System.Text.RegularExpressions;
using Microsoft.VisualStudio.LanguageServer.Protocol;
using LspPosition = Microsoft.VisualStudio.LanguageServer.Protocol.Position;
using LspRange = Microsoft.VisualStudio.LanguageServer.Protocol.Range;

namespace SharpThon.LSP;

/// <summary>
/// Conservative source-level type analysis for declarations that can be
/// resolved with confidence. Unknown values never produce speculative errors.
/// </summary>
internal sealed class SharpThonTypeChecker
{
    private static readonly Regex FunctionHeader = new(
        @"^\s*(?<modifiers>(?:(?:public|private|protected|static|async)\s+)*)def\s+(?<name>[A-Za-z_]\w*)\s*\(");
    private static readonly Regex ParameterHeader = new(
        @"^\s*(?<name>[A-Za-z_]\w*)\s*(?::\s*(?<type>[^=]+?))?\s*(?:=\s*(?<default>.*))?$");
    private static readonly Regex VariableHeader = new(
        @"^\s*(?<name>[A-Za-z_]\w*)\s*(?::\s*(?<type>[^=]+?))?\s*=(?!=|>)\s*(?<value>.*)$");
    private static readonly Regex CallExpression = new(
        @"(?<![A-Za-z0-9_.])(?<name>[A-Za-z_]\w*)\s*\(");

    private static readonly Regex IdentifierToken = new(@"\b[A-Za-z_]\w*\b");
    private static readonly HashSet<string> BuiltinNames = new(StringComparer.Ordinal)
    {
        "as", "async", "await", "break", "case", "catch", "class", "continue", "def", "nonlocal",
        "elif", "else", "except", "finally", "for", "from", "global", "go", "if",
        "import", "in", "interface", "is", "new", "not", "or", "and", "pass",
        "raise", "require", "return", "try", "while", "with", "yield",
        "None", "null", "True", "False", "self", "cls", "this",
        "Any", "any", "bool", "byte", "char", "decimal", "dict", "double", "dynamic",
        "float", "int", "list", "long", "object", "set", "short", "str", "string",
        "tuple", "uint", "ulong", "void", "Task", "List", "Dictionary", "HashSet",
        "Write", "WriteLine", "Print", "PrintLine", "Read", "ReadLine", "Input",
        "len", "type", "Int", "Float", "Bool", "range", "enumerate", "zip",
        "sorted", "reversed", "min", "max", "sum", "abs", "round", "pow",
        "divmod", "any", "all", "map", "filter", "open", "format", "isinstance",
        "issubclass", "super", "print", "input", "Exception", "ValueError",
        "TypeError", "RuntimeError", "NotImplementedError",
        "__import__", "aiter", "anext", "ascii", "bin", "breakpoint", "bytearray", "bytes",
        "callable", "chr", "classmethod", "compile", "complex", "delattr", "dir", "eval",
        "exec", "frozenset", "getattr", "globals", "hasattr", "hash", "help", "hex", "id",
        "iter", "locals", "memoryview", "next", "oct", "ord", "property", "repr", "setattr",
        "slice", "staticmethod", "vars"
    };

    private readonly string source;
    private readonly string masked;
    private readonly Uri uri;
    private readonly string[] lines;
    private readonly string[] maskedLines;
    private readonly List<FunctionInfo> functions = new();
    private readonly List<VariableInfo> variables = new();
    private readonly List<ImportInfo> imports = new();
    private readonly Dictionary<int, HashSet<string>> globalDeclarations = new();
    private readonly Dictionary<int, HashSet<string>> nonlocalDeclarations = new();
    private readonly List<Diagnostic> diagnostics = new();
    private readonly HashSet<string> knownIdentifiers = new(StringComparer.Ordinal);

    public SharpThonTypeChecker(string text, Uri documentUri)
    {
        source = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        uri = documentUri;
        lines = source.Split('\n');
        masked = MaskCommentsAndStrings(source);
        maskedLines = masked.Split('\n');
        IndexFunctions();
        IndexScopeDeclarations();
        IndexVariables();
        ApplyDeclaredVariableScopes();
        IndexControlFlowVariables();
        IndexKnownIdentifiers();
        IndexImports();
    }

    public Diagnostic[] Analyze()
    {
        CheckInvalidScopeDeclarations();
        CheckLoopControlOutsideLoops();
        CheckParameterDefaults();
        CheckVariableInitializers();
        CheckVariableReassignments();
        CheckFunctionCalls();
        CheckReturnStatements();
        CheckUndefinedNames();
        CheckUnboundLocalReads();
        CheckUndefinedFunctionCalls();
        CheckUnusedParameters();
        CheckUnusedVariables();
        CheckUnusedImports();
        CheckUnreachableCode();

        return diagnostics
            .GroupBy(item => (item.Range.Start.Line, item.Range.Start.Character, item.Message))
            .Select(group => group.First())
            .OrderBy(item => item.Range.Start.Line)
            .ThenBy(item => item.Range.Start.Character)
            .ToArray();
    }

    private void IndexFunctions()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var match = FunctionHeader.Match(maskedLines[lineNumber]);
            if (!match.Success)
            {
                offset += lines[lineNumber].Length + 1;
                continue;
            }

            var open = maskedLines[lineNumber].IndexOf(
                '(', match.Groups["name"].Index + match.Groups["name"].Length);
            var close = open < 0 ? -1 : FindMatchingDelimiter(masked, offset + open, '(', ')');
            if (close < 0)
            {
                offset += lines[lineNumber].Length + 1;
                continue;
            }

            var parameters = ParseParameters(offset + open + 1, close);
            var lineEnd = FindLineEnd(masked, close + 1);
            var tail = masked[(close + 1)..lineEnd];
            var returnMatch = Regex.Match(
                tail,
                @"^\s*->\s*(?<type>[A-Za-z_]\w*(?:\s*<[^>]+>)?(?:\?)?(?:\s*\|\s*[A-Za-z_]\w*(?:\s*<[^>]+>)?(?:\?)?)*)");

            var returnType = returnMatch.Success
                ? NormalizeType(returnMatch.Groups["type"].Value)
                : "dynamic";

            var name = match.Groups["name"].Value;
            var signature = $"def {name}({string.Join(", ", parameters.Select(FormatParameter))})";
            if (returnMatch.Success)
                signature += $" -> {returnType}";

            var body = FindFunctionBody(lineNumber, offset, close, lineEnd);
            functions.Add(new FunctionInfo(
                name,
                parameters,
                returnType,
                signature,
                offset + match.Groups["name"].Index,
                body.Start,
                body.End,
                Regex.IsMatch(match.Groups["modifiers"].Value, @"\basync\b")));

            offset += lines[lineNumber].Length + 1;
        }
    }

    private void IndexScopeDeclarations()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var function = FindContainingFunction(offset);
            var line = maskedLines[lineNumber];
            if (function is not null)
            {
                var global = Regex.Match(
                    line,
                    @"^\s*global\s+(?!using\b)(?<names>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*;?\s*$");
                var nonlocal = Regex.Match(
                    line,
                    @"^\s*nonlocal\s+(?<names>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*;?\s*$");

                if (global.Success)
                    AddScopeDeclaration(globalDeclarations, function, global.Groups["names"].Value);
                if (nonlocal.Success)
                    AddScopeDeclaration(nonlocalDeclarations, function, nonlocal.Groups["names"].Value);
            }

            offset += lines[lineNumber].Length + 1;
        }
    }

    private static void AddScopeDeclaration(
        Dictionary<int, HashSet<string>> declarations,
        FunctionInfo function,
        string names)
    {
        if (!declarations.TryGetValue(function.DeclarationOffset, out var values))
        {
            values = new HashSet<string>(StringComparer.Ordinal);
            declarations[function.DeclarationOffset] = values;
        }

        foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            values.Add(name);
    }

    private FunctionInfo? FindNonlocalBindingFunction(FunctionInfo function, string name)
    {
        var parent = FindContainingFunction(function.DeclarationOffset);

        while (parent is not null)
        {
            if (globalDeclarations.TryGetValue(parent.DeclarationOffset, out var globals) &&
                globals.Contains(name))
            {
                return null;
            }

            // A parent that already declares the name nonlocal forwards the
            // binding request to its own enclosing function.
            if (nonlocalDeclarations.TryGetValue(parent.DeclarationOffset, out var nonlocals) &&
                nonlocals.Contains(name))
            {
                parent = FindContainingFunction(parent.DeclarationOffset);
                continue;
            }

            if (parent.Parameters.Any(parameter => parameter.Name == name))
                return parent;

            // Search all indexed declarations, not just declarations that
            // precede the nested function. Python determines local bindings
            // for the whole function body.
            if (variables.Any(variable =>
                    variable.Name == name &&
                    FindContainingFunction(variable.DeclarationOffset)?.DeclarationOffset ==
                        parent.DeclarationOffset))
            {
                return parent;
            }

            parent = FindContainingFunction(parent.DeclarationOffset);
        }

        return null;
    }

    private (int ScopeStart, int ScopeEnd) GetVariableScope(
        FunctionInfo? function,
        string name)
    {
        if (function is null)
            return (0, source.Length);

        if (globalDeclarations.TryGetValue(function.DeclarationOffset, out var globals) &&
            globals.Contains(name))
        {
            return (0, source.Length);
        }

        if (nonlocalDeclarations.TryGetValue(function.DeclarationOffset, out var nonlocals) &&
            nonlocals.Contains(name))
        {
            var binding = FindNonlocalBindingFunction(function, name);
            if (binding is not null)
                return (binding.BodyStart, binding.BodyEnd);
        }

        return (function.BodyStart, function.BodyEnd);
    }

    private void ApplyDeclaredVariableScopes()
    {
        for (var index = 0; index < variables.Count; index++)
        {
            var variable = variables[index];
            var function = FindContainingFunction(variable.DeclarationOffset);
            if (function is null)
                continue;

            var (scopeStart, scopeEnd) = GetVariableScope(function, variable.Name);
            variables[index] = variable with
            {
                ScopeStart = scopeStart,
                ScopeEnd = scopeEnd
            };
        }
    }

    private void CheckLoopControlOutsideLoops()
    {
        var loopIndentsByScope = new Dictionary<int, Stack<int>>();
        var offset = 0;

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var function = FindContainingFunction(offset);
            var scopeId = function?.DeclarationOffset ?? -1;
            if (!loopIndentsByScope.TryGetValue(scopeId, out var loopIndents))
            {
                loopIndents = new Stack<int>();
                loopIndentsByScope[scopeId] = loopIndents;
            }

            var line = maskedLines[lineNumber];
            if (line.Trim().Length == 0)
            {
                // Blank/comment-only lines do not close an off-side loop suite,
                // even when the editor leaves them at column zero.
                offset += lines[lineNumber].Length + 1;
                continue;
            }

            var indent = CountLeadingWhitespace(lines[lineNumber]);
            while (loopIndents.Count > 0 && indent <= loopIndents.Peek())
                loopIndents.Pop();

            var loopControl = Regex.Match(line, @"^\s*(?<keyword>break|continue)\b");
            if (loopControl.Success && loopIndents.Count == 0)
            {
                var keyword = loopControl.Groups["keyword"].Value;
                AddDiagnostic(
                    offset + loopControl.Groups["keyword"].Index,
                    keyword.Length,
                    keyword == "break"
                        ? "Break statement is not within a loop."
                        : "Continue statement is not within a loop.");
            }

            // Track off-side and brace-style loop headers. Indentation plus
            // the scope id keeps loop control local to its function.
            if (Regex.IsMatch(
                    line,
                    @"^\s*(?:async\s+)?(?:for|while)\b.*(?:\:|\{)\s*$"))
            {
                loopIndents.Push(indent);
            }

            offset += lines[lineNumber].Length + 1;
        }
    }

    private void CheckInvalidScopeDeclarations()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var function = FindContainingFunction(offset);
            var line = maskedLines[lineNumber];
            if (function is not null)
            {
                var global = Regex.Match(
                    line,
                    @"^\s*global\s+(?<names>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*;?\s*$");
                var nonlocal = Regex.Match(
                    line,
                    @"^\s*nonlocal\s+(?<names>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*;?\s*$");

                if (global.Success && nonlocalDeclarations.TryGetValue(function.DeclarationOffset, out var declaredNonlocals))
                {
                    foreach (var name in global.Groups["names"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (declaredNonlocals.Contains(name))
                            AddScopeDeclarationDiagnostic(offset + global.Groups["names"].Index, name,
                                $"Name '{name}' cannot be both global and nonlocal.");
                    }
                }

                if (global.Success)
                {
                    var searchOffset = global.Groups["names"].Index;
                    foreach (var name in global.Groups["names"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var nameIndex = line.IndexOf(name, searchOffset, StringComparison.Ordinal);
                        if (nameIndex < 0)
                            continue;
                        searchOffset = nameIndex + name.Length;

                        if (function.Parameters.Any(parameter => parameter.Name == name))
                        {
                            AddScopeDeclarationDiagnostic(
                                offset + nameIndex,
                                name,
                                $"Parameter '{name}' cannot be declared global.");
                        }
                    }
                }

                if (nonlocal.Success)
                {
                    var searchOffset = nonlocal.Groups["names"].Index;
                    foreach (var name in nonlocal.Groups["names"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var nameIndex = line.IndexOf(name, searchOffset, StringComparison.Ordinal);
                        if (nameIndex < 0)
                            continue;
                        searchOffset = nameIndex + name.Length;

                        if (function.Parameters.Any(parameter => parameter.Name == name))
                        {
                            AddScopeDeclarationDiagnostic(
                                offset + nameIndex,
                                name,
                                $"Parameter '{name}' cannot be declared nonlocal.");
                            continue;
                        }

                        if (FindNonlocalBindingFunction(function, name) is null)
                        {
                            AddScopeDeclarationDiagnostic(
                                offset + nameIndex,
                                name,
                                $"No binding for nonlocal '{name}' found in an enclosing function.");
                        }
                    }
                }
            }
            else
            {
                var nonlocalAtModule = Regex.Match(
                    line,
                    @"^\s*nonlocal\s+(?<names>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*;?\s*$");

                if (nonlocalAtModule.Success)
                {
                    var searchOffset = nonlocalAtModule.Groups["names"].Index;
                    foreach (var name in nonlocalAtModule.Groups["names"].Value.Split(
                                 ',',
                                 StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var nameIndex = line.IndexOf(name, searchOffset, StringComparison.Ordinal);
                        if (nameIndex < 0)
                            continue;

                        searchOffset = nameIndex + name.Length;
                        AddScopeDeclarationDiagnostic(
                            offset + nameIndex,
                            name,
                            $"Nonlocal '{name}' is not allowed at module scope.");
                    }
                }
            }

            offset += lines[lineNumber].Length + 1;
        }
    }

    private void AddScopeDeclarationDiagnostic(int offset, string name, string message) =>
        AddDiagnostic(offset, name.Length, message);

    private IReadOnlyList<ParameterInfo> ParseParameters(int start, int end)
    {
        var parameters = new List<ParameterInfo>();

        foreach (var segment in SplitTopLevel(start, end, ','))
        {
            var raw = source[segment.Start..segment.End];
            if (raw.Trim().Length == 0)
                continue;

            var match = ParameterHeader.Match(raw.Trim());
            if (!match.Success)
                continue;

            var defaultValue = match.Groups["default"].Success
                ? match.Groups["default"].Value.Trim()
                : null;
            var type = match.Groups["type"].Success
                ? NormalizeType(match.Groups["type"].Value)
                : defaultValue is not null
                    ? InferExpressionType(defaultValue, segment.Start)
                    : "dynamic";

            var nameOffset = segment.Start + raw.IndexOf(
                match.Groups["name"].Value, StringComparison.Ordinal);

            parameters.Add(new ParameterInfo(
                match.Groups["name"].Value,
                type,
                defaultValue,
                nameOffset,
                defaultValue is not null));
        }

        return parameters;
    }

    private void IndexVariables()
    {
        foreach (var function in functions)
        {
            foreach (var parameter in function.Parameters)
            {
                variables.Add(new VariableInfo(
                    parameter.Name,
                    parameter.Type,
                    parameter.DeclarationOffset,
                    function.BodyStart,
                    function.BodyEnd));
            }
        }

        var offset = 0;
        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var clean = maskedLines[lineNumber].TrimStart();

            if (clean.StartsWith("def ", StringComparison.Ordinal) ||
                clean.StartsWith("async def ", StringComparison.Ordinal) ||
                clean.StartsWith("class ", StringComparison.Ordinal) ||
                clean.StartsWith("interface ", StringComparison.Ordinal) ||
                clean.StartsWith("return ", StringComparison.Ordinal) ||
                clean.StartsWith("import ", StringComparison.Ordinal) ||
                clean.StartsWith("from ", StringComparison.Ordinal) ||
                clean.StartsWith("require ", StringComparison.Ordinal) ||
                clean.StartsWith("using ", StringComparison.Ordinal) ||
                clean.StartsWith("global using ", StringComparison.Ordinal))
            {
                offset += lines[lineNumber].Length + 1;
                continue;
            }

            var match = VariableHeader.Match(maskedLines[lineNumber]);
            if (match.Success)
            {
                var name = match.Groups["name"].Value;
                var valueStart = GetAssignmentValueStart(lineNumber, match);
                var valueOffset = offset + valueStart;
                var initializer = lines[lineNumber][valueStart..].Trim();
                var explicitType = match.Groups["type"].Success
                    ? NormalizeType(match.Groups["type"].Value)
                    : null;
                if (explicitType == "var")
                    explicitType = null;
                var type = explicitType ?? InferExpressionType(initializer, valueOffset);
                var scope = FindContainingFunction(offset);
                var (scopeStart, scopeEnd) = GetVariableScope(scope, name);

                variables.Add(new VariableInfo(
                    name,
                    type,
                    offset + match.Groups["name"].Index,
                    scopeStart,
                    scopeEnd));
            }

            offset += lines[lineNumber].Length + 1;
        }

        variables.Sort((left, right) => left.DeclarationOffset.CompareTo(right.DeclarationOffset));
    }


    private int GetAssignmentValueStart(int lineNumber, Match match)
    {
        var line = maskedLines[lineNumber];
        var searchStart = match.Groups["name"].Index + match.Groups["name"].Length;
        var equalsIndex = line.IndexOf('=', searchStart);

        if (equalsIndex < 0)
            return match.Groups["value"].Index;

        var valueStart = equalsIndex + 1;
        while (valueStart < lines[lineNumber].Length &&
               char.IsWhiteSpace(lines[lineNumber][valueStart]))
        {
            valueStart++;
        }

        return valueStart;
    }



    private void IndexControlFlowVariables()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var line = maskedLines[lineNumber];
            var function = FindContainingFunction(offset);

            var loop = Regex.Match(
                line,
                @"^\s*(?:async\s+)?for\s+(?<targets>\([^)]*\)|[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s+in\b");

            if (loop.Success)
            {
                AddControlFlowVariables(
                    loop.Groups["targets"].Value,
                    offset + loop.Groups["targets"].Index,
                    function);
            }
            else
            {
                var cStyleLoop = Regex.Match(
                    line,
                    @"^\s*for\s*\(\s*(?<name>[A-Za-z_]\w*)\s*=");

                if (cStyleLoop.Success)
                {
                    AddControlFlowVariables(
                        cStyleLoop.Groups["name"].Value,
                        offset + cStyleLoop.Groups["name"].Index,
                        function,
                        "int");
                }
                else
                {
                    var contextManager = Regex.Match(
                        line,
                        @"^\s*(?:async\s+)?with\b.*?\bas\s+(?<name>[A-Za-z_]\w*)\s*:");

                    var exception = Regex.Match(
                        line,
                        @"^\s*(?:except|catch)\b.*?\bas\s+(?<name>[A-Za-z_]\w*)\s*:");

                    var binding = contextManager.Success ? contextManager : exception;
                    if (binding.Success)
                    {
                        AddControlFlowVariables(
                            binding.Groups["name"].Value,
                            offset + binding.Groups["name"].Index,
                            function,
                            exception.Success ? "Exception" : "dynamic");
                    }
                }
            }

            offset += lines[lineNumber].Length + 1;
        }

        variables.Sort((left, right) =>
            left.DeclarationOffset.CompareTo(right.DeclarationOffset));
    }

    private void AddControlFlowVariables(
        string targetList,
        int targetOffset,
        FunctionInfo? function,
        string type = "dynamic")
    {
        foreach (Match target in IdentifierToken.Matches(targetList))
        {
            var name = target.Value;
            if (BuiltinNames.Contains(name))
                continue;

            var declarationOffset = targetOffset + target.Index;
            if (variables.Any(item =>
                    item.Name == name && item.DeclarationOffset == declarationOffset))
                continue;

            // Loop, context-manager, and exception targets follow the
            // surrounding function or module scope.
            var (scopeStart, scopeEnd) = GetVariableScope(function, name);
            variables.Add(new VariableInfo(
                name,
                type,
                declarationOffset,
                scopeStart,
                scopeEnd));
        }
    }

    private void IndexKnownIdentifiers()
    {
        foreach (var name in BuiltinNames)
            knownIdentifiers.Add(name);

        foreach (var function in functions)
            knownIdentifiers.Add(function.Name);

        foreach (Match match in Regex.Matches(
                     masked,
                     @"^\s*(?:(?:public|private|protected|static)\s+)*(?:class|interface)\s+(?<name>[A-Za-z_]\w*)",
                     RegexOptions.Multiline))
        {
            knownIdentifiers.Add(match.Groups["name"].Value);
        }

        var importedNamespaces = new List<string>();
        var staticUsingTypes = new List<string>();

        foreach (var rawLine in maskedLines)
        {
            var line = rawLine.Trim();
            var namespaceUsing = Regex.Match(
                line,
                @"^(?:global\s+)?using\s+(?<namespace>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*;?$");
            if (namespaceUsing.Success)
                importedNamespaces.Add(namespaceUsing.Groups["namespace"].Value);

            var staticUsing = Regex.Match(
                line,
                @"^(?:global\s+)?using\s+static\s+(?<type>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*;?$");
            if (staticUsing.Success)
                staticUsingTypes.Add(staticUsing.Groups["type"].Value);
        }

        foreach (var typeName in staticUsingTypes)
        {
            var type = DotNetMetadataIndex.ResolveType(typeName, importedNamespaces);
            if (type is null)
                continue;

            foreach (var member in DotNetMetadataIndex.GetMembers(type, staticOnly: true))
            {
                if (member.IsMethod)
                    knownIdentifiers.Add(member.Name);
            }
        }

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var line = maskedLines[lineNumber].Trim();
            if (line.Length == 0)
                continue;

            var import = Regex.Match(line, @"^import\s+(?<items>.+)$");
            if (import.Success)
            {
                foreach (var item in import.Groups["items"].Value.Split(','))
                {
                    var alias = Regex.Match(
                        item.Trim(),
                        @"^(?<module>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (alias.Success)
                    {
                        var name = alias.Groups["alias"].Success
                            ? alias.Groups["alias"].Value
                            : alias.Groups["module"].Value.Split('.')[0];
                        knownIdentifiers.Add(name);
                    }
                }
                continue;
            }

            var fromImport = Regex.Match(
                line,
                @"^from\s+[A-Za-z_][A-Za-z0-9_.]*\s+import\s+(?<items>.+)$");
            if (fromImport.Success)
            {
                foreach (var item in fromImport.Groups["items"].Value.Split(','))
                {
                    var alias = Regex.Match(
                        item.Trim(),
                        @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (alias.Success)
                        knownIdentifiers.Add(alias.Groups["alias"].Success
                            ? alias.Groups["alias"].Value
                            : alias.Groups["name"].Value);
                }
                continue;
            }

            var require = Regex.Match(line, @"^require\s+(?<items>.+)$");
            if (require.Success)
            {
                foreach (var item in require.Groups["items"].Value.Split(','))
                {
                    var alias = Regex.Match(
                        item.Trim(),
                        @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (alias.Success)
                        knownIdentifiers.Add(alias.Groups["alias"].Success
                            ? alias.Groups["alias"].Value
                            : alias.Groups["name"].Value);
                }
            }
        }
    }

    private void IndexImports()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < maskedLines.Length; lineNumber++)
        {
            var line = maskedLines[lineNumber];
            var import = Regex.Match(line, @"^\s*import\s+(?<items>.+)$");
            if (import.Success)
            {
                var searchOffset = import.Groups["items"].Index;
                foreach (var rawItem in import.Groups["items"].Value.Split(','))
                {
                    var item = rawItem.Trim();
                    var alias = Regex.Match(
                        item,
                        @"^(?<module>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (!alias.Success)
                        continue;

                    var name = alias.Groups["alias"].Success
                        ? alias.Groups["alias"].Value
                        : alias.Groups["module"].Value.Split('.')[0];
                    var itemIndex = line.IndexOf(item, searchOffset, StringComparison.Ordinal);
                    if (itemIndex < 0)
                        continue;

                    var nameIndex = alias.Groups["alias"].Success
                        ? itemIndex + alias.Groups["alias"].Index
                        : itemIndex + alias.Groups["module"].Index;

                    imports.Add(new ImportInfo(name, nameIndex + offset, lineNumber));
                    searchOffset = itemIndex + item.Length;
                }
            }

            var fromImport = Regex.Match(
                line,
                @"^\s*from\s+(?<module>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s+import\s+(?<items>.+)$");
            if (fromImport.Success &&
                !string.Equals(fromImport.Groups["module"].Value, "__future__", StringComparison.Ordinal))
            {
                var searchOffset = fromImport.Groups["items"].Index;
                var items = fromImport.Groups["items"].Value.Trim().Trim('(', ')');
                foreach (var rawItem in items.Split(','))
                {
                    var item = rawItem.Trim();
                    var alias = Regex.Match(
                        item,
                        @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (!alias.Success)
                        continue;

                    var name = alias.Groups["alias"].Success
                        ? alias.Groups["alias"].Value
                        : alias.Groups["name"].Value;
                    var itemIndex = line.IndexOf(item, searchOffset, StringComparison.Ordinal);
                    if (itemIndex < 0)
                        continue;

                    var nameIndex = itemIndex + (alias.Groups["alias"].Success
                        ? alias.Groups["alias"].Index
                        : alias.Groups["name"].Index);

                    imports.Add(new ImportInfo(name, nameIndex + offset, lineNumber));
                    searchOffset = itemIndex + item.Length;
                }
            }

            var require = Regex.Match(line, @"^\s*require\s+(?<items>.+)$");
            if (require.Success)
            {
                var searchOffset = require.Groups["items"].Index;
                foreach (var rawItem in require.Groups["items"].Value.Split(','))
                {
                    var item = rawItem.Trim();
                    var alias = Regex.Match(
                        item,
                        @"^(?<name>[A-Za-z_]\w*)(?:\s+as\s+(?<alias>[A-Za-z_]\w*))?$");
                    if (!alias.Success)
                        continue;

                    var name = alias.Groups["alias"].Success
                        ? alias.Groups["alias"].Value
                        : alias.Groups["name"].Value;
                    var itemIndex = line.IndexOf(item, searchOffset, StringComparison.Ordinal);
                    if (itemIndex < 0)
                        continue;

                    var nameIndex = itemIndex + (alias.Groups["alias"].Success
                        ? alias.Groups["alias"].Index
                        : alias.Groups["name"].Index);

                    imports.Add(new ImportInfo(name, nameIndex + offset, lineNumber));
                    searchOffset = itemIndex + item.Length;
                }
            }

            offset += lines[lineNumber].Length + 1;
        }
    }

    private void CheckUnusedImports()
    {
        foreach (var import in imports)
        {
            var function = FindContainingFunction(import.DeclarationOffset);
            var scopeStart = function?.BodyStart ?? 0;
            var scopeEnd = function?.BodyEnd ?? source.Length;
            var used = false;

            foreach (Match match in IdentifierToken.Matches(masked, scopeStart))
            {
                if (match.Index >= scopeEnd)
                    break;

                if (match.Index == import.DeclarationOffset ||
                    !string.Equals(match.Value, import.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (GetPosition(match.Index).Line == import.LineNumber)
                    continue;

                // A local variable or parameter with the same spelling shadows
                // a module-level import and must not count as its usage.
                var resolved = ResolveVariable(import.Name, match.Index);
                if (resolved is not null &&
                    FindOwningFunction(resolved)?.DeclarationOffset != function?.DeclarationOffset)
                {
                    continue;
                }

                if (functions.Any(item => item.DeclarationOffset == match.Index))
                    continue;

                if (!IsVariableReadAt(match))
                    continue;

                used = true;
                break;
            }

            if (used)
                continue;

            AddUnnecessaryDiagnostic(
                import.DeclarationOffset,
                import.Name.Length,
                $"Import '{import.Name}' is never used.");
        }
    }

    private void CheckUndefinedNames()
    {
        foreach (Match token in IdentifierToken.Matches(masked))
        {
            var name = token.Value;
            var offset = token.Index;
            var function = FindContainingFunction(offset);

            // Names in a function declaration/header are declarations, not references.
            if (functions.Any(item =>
                    offset >= item.DeclarationOffset && offset < item.BodyStart))
                continue;

            if (knownIdentifiers.Contains(name))
                continue;

            var position = GetPosition(offset);
            var line = maskedLines[position.Line];

            if (Regex.IsMatch(line, @"^\s*(?:global|nonlocal)\b"))
                continue;

            // Import/using directives introduce names; their module and namespace
            // components are not ordinary variable references.
            if (Regex.IsMatch(
                    line,
                    @"^\s*(?:import|from|require|(?:global\s+)?using)\b"))
            {
                continue;
            }

            var previous = offset - 1;
            while (previous >= 0 && char.IsWhiteSpace(masked[previous]))
                previous--;

            // Attribute/member names are resolved against their receiver.
            if (previous >= 0 && masked[previous] == '.')
                continue;

            // Let the .NET metadata index and imported APIs handle external method calls.
            var next = offset + name.Length;
            while (next < masked.Length && char.IsWhiteSpace(masked[next]))
                next++;
            if (next < masked.Length && masked[next] == '(')
                continue;

            // Assignment targets and named arguments are not variable reads.
            if (next < masked.Length &&
                (masked[next] == '=' || masked.AsSpan(next).StartsWith("+=") ||
                 masked.AsSpan(next).StartsWith("-=") || masked.AsSpan(next).StartsWith("*=") ||
                 masked.AsSpan(next).StartsWith("/=") || masked.AsSpan(next).StartsWith("%=")) &&
                (next + 1 >= masked.Length || masked[next + 1] != '=' && masked[next + 1] != '>'))
                continue;

            // Type and namespace names are commonly supplied by using directives.
            // Upper-case identifiers are therefore conservatively treated as external types.
            if (name.Length > 0 && char.IsUpper(name[0]))
                continue;

            var declaration = VariableHeader.Match(line);
            if (declaration.Success &&
                declaration.Groups["name"].Index + GetLineStartOffset(position.Line) == offset)
                continue;

            var alreadyDeclaredInScope = variables.Any(item =>
                item.Name == name &&
                item.ScopeStart <= offset &&
                offset < item.ScopeEnd &&
                (function is null
                    ? item.DeclarationOffset < offset
                    : item.ScopeStart == function.BodyStart || item.DeclarationOffset < offset));
            if (alreadyDeclaredInScope || ResolveVariable(name, offset) is not null)
                continue;

            AddDiagnostic(
                offset,
                name.Length,
                $"Name '{name}' is not defined in the current scope.");
        }
    }

    private void CheckUnboundLocalReads()
    {
        foreach (var function in functions)
        {
            // Brace-style functions keep their existing parser/type-checker
            // semantics. Definite-assignment flow is currently for off-side suites.
            if (function.BodyStart > 0 && masked[function.BodyStart - 1] == '{')
                continue;

            var localNames = variables
                .Where(variable =>
                    variable.DeclarationOffset >= function.BodyStart &&
                    variable.ScopeStart == function.BodyStart &&
                    variable.ScopeEnd == function.BodyEnd)
                .Select(variable => variable.Name)
                .ToHashSet(StringComparer.Ordinal);

            if (localNames.Count == 0)
                continue;

            var bodyLines = GetFunctionBodyLineNumbers(function)
                .Select(lineNumber => new FlowLine(
                    lineNumber,
                    CountLeadingWhitespace(lines[lineNumber]),
                    maskedLines[lineNumber].Trim()))
                .Where(line => line.Code.Length > 0)
                .ToArray();

            if (bodyLines.Length == 0)
                continue;

            var assigned = function.Parameters
                .Select(parameter => parameter.Name)
                .ToHashSet(StringComparer.Ordinal);

            var index = 0;
            _ = AnalyzeDefiniteAssignmentSuite(
                bodyLines,
                ref index,
                bodyLines[0].Indent,
                function,
                localNames,
                assigned,
                withinLoop: false);
        }
    }

    private (HashSet<string> Assigned, bool Terminates) AnalyzeDefiniteAssignmentSuite(
        IReadOnlyList<FlowLine> bodyLines,
        ref int index,
        int suiteIndent,
        FunctionInfo function,
        HashSet<string> localNames,
        HashSet<string> incomingAssigned,
        bool withinLoop)
    {
        var assigned = new HashSet<string>(incomingAssigned, StringComparer.Ordinal);

        while (index < bodyLines.Count)
        {
            var line = bodyLines[index];
            if (line.Indent < suiteIndent)
                break;

            if (line.Indent > suiteIndent)
            {
                index++;
                continue;
            }

            if (IsIfHeader(line.Code))
            {
                var branch = AnalyzeDefiniteIfChain(
                    bodyLines,
                    ref index,
                    suiteIndent,
                    function,
                    localNames,
                    assigned,
                    withinLoop);

                assigned = branch.Assigned;
                if (branch.Terminates)
                    return (assigned, true);
                continue;
            }

            // A nested function/class has its own execution and local scope.
            // Its body must not assign names in the containing function.
            if (IsNestedScopeHeader(line.Code))
            {
                index++;
                while (index < bodyLines.Count && bodyLines[index].Indent > line.Indent)
                    index++;
                continue;
            }

            if (Regex.IsMatch(line.Code, @"^try\\s*:\\s*$"))
            {
                var tryFlow = AnalyzeDefiniteTryChain(
                    bodyLines,
                    ref index,
                    suiteIndent,
                    function,
                    localNames,
                    assigned,
                    withinLoop);

                assigned = tryFlow.Assigned;
                if (tryFlow.Terminates)
                    return (assigned, true);
                continue;
            }

            if (IsLoopHeader(line.Code))
            {
                AnalyzeUnboundReadsOnLine(line.LineNumber, function, localNames, assigned);
                index++;

                var loopAssigned = new HashSet<string>(assigned, StringComparer.Ordinal);
                AddLoopTargets(line.Code, loopAssigned, localNames);

                if (index < bodyLines.Count && bodyLines[index].Indent > line.Indent)
                {
                    var childIndent = bodyLines[index].Indent;
                    _ = AnalyzeDefiniteAssignmentSuite(
                        bodyLines,
                        ref index,
                        childIndent,
                        function,
                        localNames,
                        loopAssigned,
                        withinLoop: true);
                }

                // A loop may execute zero times. Its body assignments therefore
                // do not become definitely assigned after the loop.
                if (index < bodyLines.Count &&
                    bodyLines[index].Indent == line.Indent &&
                    Regex.IsMatch(bodyLines[index].Code, @"^else\s*:\s*$"))
                {
                    index++;
                    if (index < bodyLines.Count && bodyLines[index].Indent > line.Indent)
                    {
                        var elseIndent = bodyLines[index].Indent;
                        _ = AnalyzeDefiniteAssignmentSuite(
                            bodyLines,
                            ref index,
                            elseIndent,
                            function,
                            localNames,
                            assigned,
                            withinLoop: false);
                    }
                }

                continue;
            }

            if (Regex.IsMatch(line.Code, @"^(?:async\s+)?with\b.+:\s*$"))
            {
                AnalyzeUnboundReadsOnLine(line.LineNumber, function, localNames, assigned);
                var withAssigned = new HashSet<string>(assigned, StringComparer.Ordinal);
                AddWithTarget(line.Code, withAssigned, localNames);
                index++;

                if (index < bodyLines.Count && bodyLines[index].Indent > line.Indent)
                {
                    var childIndent = bodyLines[index].Indent;
                    var child = AnalyzeDefiniteAssignmentSuite(
                        bodyLines,
                        ref index,
                        childIndent,
                        function,
                        localNames,
                        withAssigned,
                        withinLoop);

                    assigned = child.Assigned;
                    if (child.Terminates)
                        return (assigned, true);
                }
                else
                {
                    assigned = withAssigned;
                }

                continue;
            }

            // Try/except/finally paths are analyzed for reads, but assignments
            // in one arm are not assumed to be present in every other arm yet.
            if (IsFlowBlockHeader(line.Code))
            {
                AnalyzeUnboundReadsOnLine(line.LineNumber, function, localNames, assigned);
                var childAssigned = new HashSet<string>(assigned, StringComparer.Ordinal);
                AddExceptionTarget(line.Code, childAssigned, localNames);
                index++;

                if (index < bodyLines.Count && bodyLines[index].Indent > line.Indent)
                {
                    var childIndent = bodyLines[index].Indent;
                    _ = AnalyzeDefiniteAssignmentSuite(
                        bodyLines,
                        ref index,
                        childIndent,
                        function,
                        localNames,
                        childAssigned,
                        withinLoop);
                }
                continue;
            }

            AnalyzeUnboundReadsOnLine(line.LineNumber, function, localNames, assigned);
            ApplyLocalAssignment(line.LineNumber, assigned, localNames);

            if (Regex.IsMatch(line.Code, @"^(?:return|raise|throw)\b") ||
                (withinLoop && Regex.IsMatch(line.Code, @"^(?:break|continue)\b")))
            {
                index++;
                return (assigned, true);
            }

            index++;
        }

        return (assigned, false);
    }

    private (HashSet<string> Assigned, bool Terminates) AnalyzeDefiniteTryChain(
        IReadOnlyList<FlowLine> bodyLines,
        ref int index,
        int headerIndent,
        FunctionInfo function,
        HashSet<string> localNames,
        HashSet<string> incomingAssigned,
        bool withinLoop)
    {
        var initial = new HashSet<string>(incomingAssigned, StringComparer.Ordinal);
        index++; // consume try:

        var tryAssigned = new HashSet<string>(initial, StringComparer.Ordinal);
        var tryTerminates = false;

        if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
        {
            var tryIndent = bodyLines[index].Indent;
            var tryFlow = AnalyzeDefiniteAssignmentSuite(
                bodyLines,
                ref index,
                tryIndent,
                function,
                localNames,
                tryAssigned,
                withinLoop);

            tryAssigned = tryFlow.Assigned;
            tryTerminates = tryFlow.Terminates;
        }

        // The try-else suite runs only after normal completion of the try body.
        if (index < bodyLines.Count &&
            bodyLines[index].Indent == headerIndent &&
            Regex.IsMatch(bodyLines[index].Code, @"^else\s*:\s*$"))
        {
            var elseHeader = bodyLines[index++];
            AnalyzeUnboundReadsOnLine(
                elseHeader.LineNumber,
                function,
                localNames,
                tryAssigned);

            if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
            {
                var elseIndent = bodyLines[index].Indent;
                var elseFlow = AnalyzeDefiniteAssignmentSuite(
                    bodyLines,
                    ref index,
                    elseIndent,
                    function,
                    localNames,
                    tryAssigned,
                    withinLoop);

                tryAssigned = elseFlow.Assigned;
                tryTerminates = elseFlow.Terminates;
            }
        }

        var continuingBranches = new List<HashSet<string>>();
        if (!tryTerminates)
            continuingBranches.Add(tryAssigned);

        // Each except handler is a separate possible path from the incoming
        // state: an exception may happen before any statement in the try suite.
        while (index < bodyLines.Count &&
               bodyLines[index].Indent == headerIndent &&
               Regex.IsMatch(bodyLines[index].Code, @"^except(?:\s+.+)?\s*:\s*$"))
        {
            var exceptHeader = bodyLines[index++];
            AnalyzeUnboundReadsOnLine(
                exceptHeader.LineNumber,
                function,
                localNames,
                initial);

            var handlerAssigned = new HashSet<string>(initial, StringComparer.Ordinal);
            AddExceptionTarget(exceptHeader.Code, handlerAssigned, localNames);

            if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
            {
                var handlerIndent = bodyLines[index].Indent;
                var handlerFlow = AnalyzeDefiniteAssignmentSuite(
                    bodyLines,
                    ref index,
                    handlerIndent,
                    function,
                    localNames,
                    handlerAssigned,
                    withinLoop);

                handlerAssigned = handlerFlow.Assigned;
                if (!handlerFlow.Terminates)
                    continuingBranches.Add(handlerAssigned);
            }
            else
            {
                continuingBranches.Add(handlerAssigned);
            }
        }

        if (continuingBranches.Count == 0)
        {
            // A finally suite still executes before control leaves the try,
            // but no path reaches the statement following the try.
            if (index < bodyLines.Count &&
                bodyLines[index].Indent == headerIndent &&
                Regex.IsMatch(bodyLines[index].Code, @"^finally\s*:\s*$"))
            {
                index++;
                if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
                {
                    var finallyIndent = bodyLines[index].Indent;
                    _ = AnalyzeDefiniteAssignmentSuite(
                        bodyLines,
                        ref index,
                        finallyIndent,
                        function,
                        localNames,
                        initial,
                        withinLoop);
                }
            }

            return (initial, true);
        }

        var merged = new HashSet<string>(
            continuingBranches[0],
            StringComparer.Ordinal);

        foreach (var branch in continuingBranches.Skip(1))
            merged.IntersectWith(branch);

        // finally executes on every path that reaches it, so its successful
        // assignments are definite for every continuing path.
        if (index < bodyLines.Count &&
            bodyLines[index].Indent == headerIndent &&
            Regex.IsMatch(bodyLines[index].Code, @"^finally\s*:\s*$"))
        {
            var finallyHeader = bodyLines[index++];
            AnalyzeUnboundReadsOnLine(
                finallyHeader.LineNumber,
                function,
                localNames,
                merged);

            if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
            {
                var finallyIndent = bodyLines[index].Indent;
                var finallyFlow = AnalyzeDefiniteAssignmentSuite(
                    bodyLines,
                    ref index,
                    finallyIndent,
                    function,
                    localNames,
                    merged,
                    withinLoop);

                merged = finallyFlow.Assigned;
                if (finallyFlow.Terminates)
                    return (merged, true);
            }
        }

        return (merged, false);
    }

    private (HashSet<string> Assigned, bool Terminates) AnalyzeDefiniteIfChain(
        IReadOnlyList<FlowLine> bodyLines,
        ref int index,
        int headerIndent,
        FunctionInfo function,
        HashSet<string> localNames,
        HashSet<string> incomingAssigned,
        bool withinLoop)
    {
        var branchStates = new List<(HashSet<string> Assigned, bool Terminates)>();
        var hasElse = false;
        var firstBranch = true;

        while (index < bodyLines.Count)
        {
            var header = bodyLines[index];
            if (header.Indent != headerIndent ||
                (firstBranch
                    ? !IsIfHeader(header.Code)
                    : !IsIfAlternativeHeader(header.Code)))
            {
                break;
            }

            var isElse = Regex.IsMatch(header.Code, @"^else\s*:\s*$");
            hasElse |= isElse;
            if (!isElse)
                AnalyzeUnboundReadsOnLine(header.LineNumber, function, localNames, incomingAssigned);

            index++;
            var branchAssigned = new HashSet<string>(incomingAssigned, StringComparer.Ordinal);
            var branchTerminates = false;

            if (index < bodyLines.Count && bodyLines[index].Indent > headerIndent)
            {
                var branchIndent = bodyLines[index].Indent;
                var branch = AnalyzeDefiniteAssignmentSuite(
                    bodyLines,
                    ref index,
                    branchIndent,
                    function,
                    localNames,
                    branchAssigned,
                    withinLoop);

                branchAssigned = branch.Assigned;
                branchTerminates = branch.Terminates;
            }

            branchStates.Add((branchAssigned, branchTerminates));
            firstBranch = false;

            if (index >= bodyLines.Count ||
                bodyLines[index].Indent != headerIndent ||
                !IsIfAlternativeHeader(bodyLines[index].Code))
            {
                break;
            }
        }

        // If there is no final else, the condition may be false and the
        // incoming assignment state remains a possible path.
        if (!hasElse)
            branchStates.Add((new HashSet<string>(incomingAssigned, StringComparer.Ordinal), false));

        var continuingBranches = branchStates
            .Where(branch => !branch.Terminates)
            .Select(branch => branch.Assigned)
            .ToArray();

        if (continuingBranches.Length == 0)
            return (new HashSet<string>(incomingAssigned, StringComparer.Ordinal), true);

        var merged = new HashSet<string>(
            continuingBranches[0],
            StringComparer.Ordinal);

        foreach (var branch in continuingBranches.Skip(1))
            merged.IntersectWith(branch);

        return (merged, false);
    }

    private void AnalyzeUnboundReadsOnLine(
        int lineNumber,
        FunctionInfo function,
        HashSet<string> localNames,
        HashSet<string> assigned)
    {
        var lineStart = GetLineStartOffset(lineNumber);
        var lineEnd = lineStart + maskedLines[lineNumber].Length;

        foreach (Match match in IdentifierToken.Matches(masked, lineStart))
        {
            if (match.Index >= lineEnd)
                break;

            if (FindContainingFunction(match.Index)?.DeclarationOffset !=
                function.DeclarationOffset)
            {
                continue;
            }

            var name = match.Value;
            if (!localNames.Contains(name) ||
                assigned.Contains(name) ||
                !IsVariableReadAt(match))
            {
                continue;
            }

            AddDiagnostic(
                match.Index,
                match.Length,
                $"Local variable '{name}' is accessed before assignment.");
        }
    }

    private static bool IsNestedScopeHeader(string code) =>
        (code.StartsWith("def ", StringComparison.Ordinal) && code.EndsWith(':')) ||
        (code.StartsWith("class ", StringComparison.Ordinal) && code.EndsWith(':')) ||
        (code.StartsWith("interface ", StringComparison.Ordinal) && code.EndsWith(':'));

    private void ApplyLocalAssignment(
        int lineNumber,
        HashSet<string> assigned,
        HashSet<string> localNames)
    {
        var assignment = VariableHeader.Match(maskedLines[lineNumber]);
        if (assignment.Success)
        {
            var name = assignment.Groups["name"].Value;
            if (localNames.Contains(name))
                assigned.Add(name);
        }
    }

    private static void AddLoopTargets(
        string code,
        HashSet<string> assigned,
        HashSet<string> localNames)
    {
        var loop = Regex.Match(
            code,
            @"^(?:async\s+)?for\s+(?<targets>\([^)]*\)|[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s+in\b");

        if (loop.Success)
        {
            foreach (Match target in IdentifierToken.Matches(loop.Groups["targets"].Value))
            {
                if (localNames.Contains(target.Value))
                    assigned.Add(target.Value);
            }
            return;
        }

        var cStyleLoop = Regex.Match(
            code,
            @"^for\s*\(\s*(?<target>[A-Za-z_]\w*)\s*=");

        if (cStyleLoop.Success && localNames.Contains(cStyleLoop.Groups["target"].Value))
            assigned.Add(cStyleLoop.Groups["target"].Value);
    }

    private static void AddExceptionTarget(
        string code,
        HashSet<string> assigned,
        HashSet<string> localNames)
    {
        var binding = Regex.Match(
            code,
            @"^(?:except|catch)\b.*?\bas\s+(?<target>[A-Za-z_]\w*)\s*:");

        if (binding.Success && localNames.Contains(binding.Groups["target"].Value))
            assigned.Add(binding.Groups["target"].Value);
    }

    private static void AddWithTarget(
        string code,
        HashSet<string> assigned,
        HashSet<string> localNames)
    {
        var binding = Regex.Match(
            code,
            @"^(?:async\s+)?with\b.*?\bas\s+(?<target>[A-Za-z_]\w*)\s*:");

        if (binding.Success && localNames.Contains(binding.Groups["target"].Value))
            assigned.Add(binding.Groups["target"].Value);
    }

    private void CheckUndefinedFunctionCalls()
    {
        foreach (Match match in CallExpression.Matches(masked))
        {
            var name = match.Groups["name"].Value;
            var offset = match.Groups["name"].Index;
            // A declaration header is not a call site.
            if (functions.Any(item =>
                    offset >= item.DeclarationOffset && offset < item.BodyStart))
            {
                continue;
            }

            if (knownIdentifiers.Contains(name))
                continue;

            // A local, parameter, captured, or module-level callable may be
            // declared as a variable instead of a function.
            if (variables.Any(item =>
                    item.Name == name &&
                    item.ScopeStart <= offset &&
                    offset < item.ScopeEnd))
            {
                continue;
            }

            // Keep constructor/type names conservative until class and imported
            // type resolution is complete.
            if (name.Length > 0 && char.IsUpper(name[0]))
                continue;

            AddDiagnostic(
                offset,
                name.Length,
                $"Name '{name}' is not defined in the current scope.");
        }
    }

    private void CheckUnusedParameters()
    {
        foreach (var function in functions)
        foreach (var parameter in function.Parameters)
        {
            if (parameter.Name is "self" or "cls" or "_")
                continue;

            if (IsParameterUsedInReachableCode(function, parameter.Name))
                continue;

            AddUnnecessaryDiagnostic(
                parameter.DeclarationOffset,
                parameter.Name.Length,
                $"Parameter '{parameter.Name}' is never used.");
        }
    }

    private bool IsParameterUsedInReachableCode(FunctionInfo function, string parameterName)
    {
        var usage = new Regex(
            $@"(?<![A-Za-z0-9_]){Regex.Escape(parameterName)}(?![A-Za-z0-9_])");
        int? returnIndent = null;

        foreach (var lineNumber in GetFunctionBodyLineNumbers(function))
        {
            var line = maskedLines[lineNumber];
            if (line.Trim().Length == 0)
                continue;

            var indent = CountLeadingWhitespace(lines[lineNumber]);
            if (returnIndent.HasValue)
            {
                if (indent < returnIndent.Value)
                    returnIndent = null;
                else
                    continue;
            }

            // Only reachable reads count as uses. A reference after an
            // unconditional return must not keep an otherwise unused
            // parameter from receiving the unnecessary-code hint.
            if (usage.Matches(line).Cast<Match>()
                .Any(match => IsParameterRead(line, match.Index, match.Length)))
                return true;

            if (Regex.IsMatch(line, @"^\s*return\b"))
                returnIndent = indent;
        }

        return false;
    }

    private FunctionInfo? FindOwningFunction(VariableInfo variable) =>
        functions
            .Where(function =>
                function.BodyEnd == variable.ScopeEnd &&
                (function.BodyStart == variable.ScopeStart ||
                 function.DeclarationOffset == variable.ScopeStart))
            .OrderBy(function => function.BodyEnd - function.BodyStart)
            .FirstOrDefault();

    private void CheckUnusedVariables()
    {
        var processed = new HashSet<(int ScopeOffset, string Name)>();

        foreach (var variable in variables.OrderBy(item => item.DeclarationOffset))
        {
            var function = FindOwningFunction(variable);
            if (function is not null &&
                function.Parameters.Any(parameter => parameter.Name == variable.Name))
            {
                continue;
            }

            var scopeOffset = function?.DeclarationOffset ?? -1;
            if (!processed.Add((scopeOffset, variable.Name)))
                continue;

            if (IsVariableUsedInScope(function, variable.Name))
                continue;

            AddUnnecessaryDiagnostic(
                variable.DeclarationOffset,
                variable.Name.Length,
                $"Variable '{variable.Name}' is never used.");
        }
    }

    private bool IsVariableUsedInScope(FunctionInfo? function, string variableName)
    {
        var scopeStart = function?.BodyStart ?? 0;
        var scopeEnd = function?.BodyEnd ?? source.Length;

        foreach (Match match in IdentifierToken.Matches(masked, scopeStart))
        {
            if (match.Index >= scopeEnd)
                break;

            if (!string.Equals(match.Value, variableName, StringComparison.Ordinal))
                continue;

            // Names in any function header are declarations, not reads.
            if (functions.Any(item =>
                    match.Index >= item.DeclarationOffset && match.Index < item.BodyStart))
            {
                continue;
            }

            if (!IsVariableReadAt(match))
                continue;

            // Resolve the read first so a shadowed name in a nested function
            // does not make an outer variable appear to be used.
            var resolved = ResolveVariable(variableName, match.Index);
            if (resolved is null)
                continue;

            var owner = FindOwningFunction(resolved);
            if (owner?.DeclarationOffset == function?.DeclarationOffset)
                return true;
        }

        return false;
    }

    private bool IsVariableReadAt(Match match)
    {
        var position = GetPosition(match.Index);
        var line = maskedLines[position.Line];
        var index = position.Character;

        if (Regex.IsMatch(line, @"^\s*(?:global|nonlocal|import|from|require)\b") ||
            Regex.IsMatch(line, @"^\s*(?:global\s+)?using\b"))
        {
            return false;
        }

        var forIn = Regex.Match(
            line,
            @"^\s*(?:async\s+)?for\s+(?<targets>.+?)\s+in\b");
        if (forIn.Success &&
            index >= forIn.Groups["targets"].Index &&
            index < forIn.Groups["targets"].Index + forIn.Groups["targets"].Length)
        {
            return false;
        }

        var cStyleTarget = Regex.Match(
            line,
            @"^\s*for\s*\(\s*(?<target>[A-Za-z_]\w*)\s*=");
        if (cStyleTarget.Success &&
            index == cStyleTarget.Groups["target"].Index)
        {
            return false;
        }

        var binding = Regex.Match(
            line,
            @"^\s*(?:(?:async\s+)?with|except|catch)\b.*?\bas\s+(?<target>[A-Za-z_]\w*)");
        if (binding.Success &&
            index == binding.Groups["target"].Index)
        {
            return false;
        }

        var prefix = line[..index];
        if (Regex.IsMatch(prefix, @"\bdel\s*$"))
            return false;

        return IsParameterRead(line, index, match.Length);
    }

    private static bool IsParameterRead(string line, int index, int length)
    {
        var previous = index - 1;
        while (previous >= 0 && char.IsWhiteSpace(line[previous]))
            previous--;

        // A property/field with the same spelling is not a variable read.
        if (previous >= 0 && line[previous] == '.')
            return false;

        var next = index + length;
        while (next < line.Length && char.IsWhiteSpace(line[next]))
            next++;

        // A plain assignment writes the parameter but does not read its value.
        // Compound assignments are reads and therefore count as usage.
        if (next < line.Length && line[next] == '=' &&
            (next + 1 >= line.Length || line[next + 1] != '=' && line[next + 1] != '>'))
        {
            return false;
        }

        // A typed local declaration is also a write/declaration, not a read.
        if (next < line.Length && line[next] == ':')
            return false;

        return true;
    }

    private IEnumerable<int> GetFunctionBodyLineNumbers(FunctionInfo function)
    {
        var bodyStart = Math.Clamp(function.BodyStart, 0, source.Length);
        var startLine = GetPosition(bodyStart).Line;
        var declarationLine = GetPosition(function.DeclarationOffset).Line;
        var headerIndent = CountLeadingWhitespace(lines[declarationLine]);

        // C-style bodies are already bounded by their matching braces.
        if (bodyStart > 0 && masked[bodyStart - 1] == '{')
        {
            var offset = 0;
            for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
            {
                if (offset >= bodyStart && offset < function.BodyEnd)
                    yield return lineNumber;

                offset += lines[lineNumber].Length + 1;
            }

            yield break;
        }

        // For off-side suites, determine the end from indentation rather than
        // relying on a cached body-end offset. This also handles a body whose
        // end lands exactly at its start after an incomplete editor buffer.
        for (var lineNumber = startLine; lineNumber < lines.Length; lineNumber++)
        {
            if (lines[lineNumber].Trim().Length > 0 &&
                CountLeadingWhitespace(lines[lineNumber]) <= headerIndent)
            {
                yield break;
            }

            yield return lineNumber;
        }
    }

    private void CheckUnreachableCode()
    {
        foreach (var function in functions)
        {
            // Keep the existing conservative indentation scan for C-style
            // brace bodies. Off-side suites use branch-aware flow analysis.
            var bodyStart = Math.Clamp(function.BodyStart, 0, source.Length);
            if (bodyStart > 0 && masked[bodyStart - 1] == '{')
            {
                CheckBraceBodyUnreachableCode(function);
                continue;
            }

            var bodyLines = GetFunctionBodyLineNumbers(function)
                .Select(lineNumber => new FlowLine(
                    lineNumber,
                    CountLeadingWhitespace(lines[lineNumber]),
                    maskedLines[lineNumber].Trim()))
                .Where(line => line.Code.Length > 0)
                .ToArray();

            if (bodyLines.Length == 0)
                continue;

            var index = 0;
            AnalyzeFlowSuite(bodyLines, ref index, bodyLines[0].Indent);
        }
    }

    private void CheckBraceBodyUnreachableCode(FunctionInfo function)
    {
        int? returnIndent = null;

        foreach (var lineNumber in GetFunctionBodyLineNumbers(function))
        {
            var line = maskedLines[lineNumber];
            var code = line.Trim();
            if (code.Length == 0)
                continue;

            var indent = CountLeadingWhitespace(lines[lineNumber]);
            if (returnIndent.HasValue)
            {
                if (indent < returnIndent.Value)
                    returnIndent = null;
                else
                {
                    ReportUnreachableLine(lineNumber, code);
                    continue;
                }
            }

            if (Regex.IsMatch(line, @"^\s*(?:return|throw)\b"))
                returnIndent = indent;
        }
    }

    private bool AnalyzeFlowSuite(
        IReadOnlyList<FlowLine> bodyLines,
        ref int index,
        int suiteIndent,
        bool withinLoop = false)
    {
        var terminated = false;

        while (index < bodyLines.Count)
        {
            var line = bodyLines[index];
            if (line.Indent < suiteIndent)
                break;

            if (terminated)
            {
                ReportUnreachableLine(line.LineNumber, line.Code);
                index++;
                continue;
            }

            // Deeper indentation belongs to the preceding block header.
            // If no recognized header introduced it, leave syntax validation
            // to the parser rather than guessing at its control flow.
            if (line.Indent > suiteIndent)
            {
                index++;
                continue;
            }

            if (IsIfHeader(line.Code))
            {
                if (AnalyzeIfChain(bodyLines, ref index, suiteIndent, withinLoop))
                    terminated = true;
                continue;
            }

            index++;

            if (IsFlowBlockHeader(line.Code))
            {
                if (index < bodyLines.Count &&
                    bodyLines[index].Indent > line.Indent)
                {
                    var childIndent = bodyLines[index].Indent;
                    var isNestedFunction =
                        line.Code.StartsWith("def ", StringComparison.Ordinal) ||
                        line.Code.StartsWith("class ", StringComparison.Ordinal) ||
                        line.Code.StartsWith("interface ", StringComparison.Ordinal);
                    var childWithinLoop = !isNestedFunction &&
                                          (withinLoop || IsLoopHeader(line.Code));

                    // Loop exits terminate the current loop suite, but not the
                    // containing function. Return/raise can terminate a branch.
                    _ = AnalyzeFlowSuite(
                        bodyLines,
                        ref index,
                        childIndent,
                        childWithinLoop);
                }

                continue;
            }

            if (Regex.IsMatch(line.Code, @"^(?:return|raise|throw)\b") ||
                (withinLoop && Regex.IsMatch(line.Code, @"^(?:break|continue)\b")))
            {
                terminated = true;
            }
        }

        return terminated;
    }

    private bool AnalyzeIfChain(
        IReadOnlyList<FlowLine> bodyLines,
        ref int index,
        int headerIndent,
        bool withinLoop)
    {
        var hasElse = false;
        var everyBranchTerminates = true;
        var firstBranch = true;

        while (index < bodyLines.Count)
        {
            var header = bodyLines[index];
            if (header.Indent != headerIndent ||
                (firstBranch
                    ? !IsIfHeader(header.Code)
                    : !IsIfAlternativeHeader(header.Code)))
            {
                break;
            }

            var isElse = Regex.IsMatch(header.Code, @"^else\s*:\s*$");
            hasElse |= isElse;
            index++;

            var branchTerminates = false;
            if (index < bodyLines.Count &&
                bodyLines[index].Indent > headerIndent)
            {
                var branchIndent = bodyLines[index].Indent;
                branchTerminates = AnalyzeFlowSuite(
                    bodyLines,
                    ref index,
                    branchIndent,
                    withinLoop);
            }

            everyBranchTerminates &= branchTerminates;
            firstBranch = false;

            if (index >= bodyLines.Count ||
                bodyLines[index].Indent != headerIndent ||
                !IsIfAlternativeHeader(bodyLines[index].Code))
            {
                break;
            }
        }

        // Without an else branch, the condition may be false and execution
        // may continue after the if statement.
        return hasElse && everyBranchTerminates;
    }

    private static bool IsIfHeader(string code) =>
        Regex.IsMatch(code, @"^if\b.+:\s*$");

    private static bool IsIfAlternativeHeader(string code) =>
        Regex.IsMatch(code, @"^(?:elif\b.+|else)\s*:\s*$");

    private static bool IsLoopHeader(string code) =>
        Regex.IsMatch(code, @"^(?:async\s+)?(?:for|while)\b.+:\s*$");

    private static bool IsFlowBlockHeader(string code) =>
        Regex.IsMatch(code, @"^(?:async\s+)?(?:for|while|with)\b.+:\s*$") ||
        Regex.IsMatch(code, @"^(?:try|except(?:\s+.+)?|else|finally):\s*$") ||
        (code.StartsWith("def ", StringComparison.Ordinal) && code.EndsWith(':')) ||
        (code.StartsWith("class ", StringComparison.Ordinal) && code.EndsWith(':')) ||
        (code.StartsWith("interface ", StringComparison.Ordinal) && code.EndsWith(':'));

    private void ReportUnreachableLine(int lineNumber, string code)
    {
        var sourceLine = lines[lineNumber];
        var firstCodeCharacter = sourceLine.Length - sourceLine.TrimStart().Length;
        AddUnnecessaryDiagnostic(
            GetLineStartOffset(lineNumber) + firstCodeCharacter,
            Math.Max(1, code.Length),
            "Unreachable code: this statement is never executed.");
    }

private int GetLineStartOffset(int lineNumber)
    {
        var offset = 0;
        for (var line = 0; line < lineNumber; line++)
            offset += lines[line].Length + 1;
        return offset;
    }

    private void AddUnnecessaryDiagnostic(int offset, int length, string message)
    {
        var start = GetPosition(Math.Clamp(offset, 0, source.Length));
        var end = GetPosition(Math.Clamp(offset + Math.Max(1, length), 0, source.Length));

        diagnostics.Add(new Diagnostic
        {
            Range = new LspRange { Start = start, End = end },
            Severity = DiagnosticSeverity.Hint,
            Tags = new[] { DiagnosticTag.Unnecessary },
            Source = "SharpThon",
            Message = message
        });
    }

    private void CheckParameterDefaults()
    {
        foreach (var function in functions)
        foreach (var parameter in function.Parameters)
        {
            if (!parameter.HasDefault || parameter.DefaultValue is null || IsUnknown(parameter.Type))
                continue;

            var actual = InferExpressionType(parameter.DefaultValue, parameter.DeclarationOffset);
            if (IsAssignable(parameter.Type, actual))
                continue;

            AddDiagnostic(
                parameter.DeclarationOffset,
                parameter.Name.Length,
                $"Default value of type '{actual}' cannot be assigned to parameter '{parameter.Name}' of type '{parameter.Type}'.");
        }
    }

    private void CheckVariableInitializers()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var match = VariableHeader.Match(maskedLines[lineNumber]);

            if (match.Success && match.Groups["type"].Success)
            {
                var expected = NormalizeType(match.Groups["type"].Value);
                var valueStart = GetAssignmentValueStart(lineNumber, match);
                var expression = lines[lineNumber][valueStart..].Trim();

                if (!IsUnknown(expected) && expression.Length > 0)
                {
                    var expressionOffset = offset + valueStart;
                    var actual = InferExpressionType(expression, expressionOffset);

                    if (!IsAssignable(expected, actual))
                    {
                        AddDiagnostic(
                            expressionOffset,
                            expression.Length,
                            $"Expression of type '{actual}' cannot be assigned to variable '{match.Groups["name"].Value}' of type '{expected}'.");
                    }
                }
            }

            offset += lines[lineNumber].Length + 1;
        }
    }


    private void CheckVariableReassignments()
    {
        var offset = 0;

        for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            var match = VariableHeader.Match(maskedLines[lineNumber]);
            if (match.Success && !match.Groups["type"].Success)
            {
                var name = match.Groups["name"].Value;
                var previous = ResolvePreviousVariable(name, offset + match.Groups["name"].Index);
                var valueStart = GetAssignmentValueStart(lineNumber, match);
                var expression = lines[lineNumber][valueStart..].Trim();

                if (previous is not null &&
                    !IsUnknown(previous.Type) &&
                    expression.Length > 0)
                {
                    var expressionOffset = offset + valueStart;
                    var actual = InferExpressionType(expression, expressionOffset);

                    if (!IsAssignable(previous.Type, actual))
                    {
                        AddDiagnostic(
                            expressionOffset,
                            expression.Length,
                            $"Expression of type '{actual}' cannot be assigned to variable '{name}' previously inferred as '{previous.Type}'.");
                    }
                }
            }

            offset += lines[lineNumber].Length + 1;
        }
    }

    private void CheckFunctionCalls()
    {
        foreach (Match match in CallExpression.Matches(masked))
        {
            var name = match.Groups["name"].Value;
            var callOffset = match.Groups["name"].Index;

            if (IsFunctionDeclarationAt(callOffset))
                continue;

            var function = ResolveFunction(name);
            if (function is null)
                continue;

            var open = masked.IndexOf('(', callOffset + name.Length);
            var close = open < 0 ? -1 : FindMatchingDelimiter(masked, open, '(', ')');
            if (close < 0)
                continue;

            var segments = SplitTopLevel(open + 1, close, ',')
                .Where(segment => source[segment.Start..segment.End].Trim().Length > 0)
                .ToArray();

            var assigned = new HashSet<int>();
            var positionalIndex = 0;
            var sawNamedArgument = false;
            var hasTooManyPositionals = false;

            foreach (var segment in segments)
            {
                var raw = source[segment.Start..segment.End];
                var maskedRaw = masked[segment.Start..segment.End];
                var named = Regex.Match(
                    maskedRaw,
                    @"^\s*(?<name>[A-Za-z_]\w*)\s*=(?!=|>)");

                int parameterIndex;
                string expression;
                int expressionOffset;

                if (named.Success)
                {
                    sawNamedArgument = true;
                    var argumentName = named.Groups["name"].Value;
                    parameterIndex = -1;

                    for (var index = 0; index < function.Parameters.Count; index++)
                    {
                        if (function.Parameters[index].Name == argumentName)
                        {
                            parameterIndex = index;
                            break;
                        }
                    }

                    if (parameterIndex < 0)
                    {
                        AddDiagnostic(
                            segment.Start + named.Groups["name"].Index,
                            argumentName.Length,
                            $"Function '{name}' has no parameter named '{argumentName}'.");
                        continue;
                    }

                    if (!assigned.Add(parameterIndex))
                    {
                        AddDiagnostic(
                            segment.Start + named.Groups["name"].Index,
                            argumentName.Length,
                            $"Parameter '{argumentName}' is provided more than once in call to '{name}'.");
                        continue;
                    }

                    var equals = maskedRaw.IndexOf('=');
                    expression = raw[(equals + 1)..].Trim();
                    expressionOffset = segment.Start + equals + 1 +
                        raw[(equals + 1)..].Length -
                        raw[(equals + 1)..].TrimStart().Length;
                }
                else
                {
                    if (sawNamedArgument)
                    {
                        AddDiagnostic(
                            segment.Start,
                            Math.Max(1, raw.Trim().Length),
                            $"Positional argument cannot follow a named argument in call to '{name}'.");
                        continue;
                    }

                    while (assigned.Contains(positionalIndex))
                        positionalIndex++;

                    parameterIndex = positionalIndex++;
                    if (parameterIndex >= function.Parameters.Count)
                    {
                        hasTooManyPositionals = true;
                        continue;
                    }

                    assigned.Add(parameterIndex);
                    expression = raw.Trim();
                    expressionOffset = segment.Start + raw.Length - raw.TrimStart().Length;
                }

                if (expression.Length == 0)
                    continue;

                var parameter = function.Parameters[parameterIndex];
                if (IsUnknown(parameter.Type))
                    continue;

                var actual = InferExpressionType(expression, expressionOffset);
                if (!IsAssignable(parameter.Type, actual))
                {
                    AddDiagnostic(
                        expressionOffset,
                        expression.Length,
                        $"Argument of type '{actual}' cannot be assigned to parameter '{parameter.Name}' of type '{parameter.Type}' in function '{name}'.");
                }
            }

            var missing = function.Parameters
                .Select((parameter, index) => (parameter, index))
                .Where(item => !item.parameter.HasDefault && !assigned.Contains(item.index))
                .Select(item => item.parameter.Name)
                .ToArray();

            if (missing.Length > 0)
            {
                AddDiagnostic(
                    callOffset,
                    name.Length,
                    $"Function '{name}' expects {function.Parameters.Count} argument(s); missing required argument(s): {string.Join(", ", missing)}.");
            }

            if (hasTooManyPositionals)
            {
                AddDiagnostic(
                    callOffset,
                    name.Length,
                    $"Function '{name}' expects at most {function.Parameters.Count} argument(s), but {segments.Length} were provided.");
            }
        }
    }

    private void CheckReturnStatements()
    {
        foreach (var function in functions)
        {
            if (IsUnknown(function.ReturnType))
                continue;

            var offset = 0;
            for (var lineNumber = 0; lineNumber < lines.Length; lineNumber++)
            {
                if (offset >= function.BodyStart && offset < function.BodyEnd)
                {
                    var match = Regex.Match(
                        maskedLines[lineNumber],
                        @"^\s*return(?<value>.*)$");

                    if (match.Success)
                    {
                        var expression = lines[lineNumber][match.Groups["value"].Index..].Trim();
                        if (expression.StartsWith("#", StringComparison.Ordinal) ||
                            expression.StartsWith("//", StringComparison.Ordinal) ||
                            expression.StartsWith("/*", StringComparison.Ordinal))
                        {
                            expression = string.Empty;
                        }

                        if (expression.Length > 0)
                        {
                            var valueOffset = offset + match.Groups["value"].Index +
                                lines[lineNumber][match.Groups["value"].Index..].Length -
                                lines[lineNumber][match.Groups["value"].Index..].TrimStart().Length;
                            var actual = InferExpressionType(expression, valueOffset);

                            if (!IsAssignable(function.ReturnType, actual))
                            {
                                AddDiagnostic(
                                    valueOffset,
                                    expression.Length,
                                    $"Returned expression has type '{actual}', but function '{function.Name}' declares return type '{function.ReturnType}'.");
                            }
                        }
                        else if (!IsAssignable(function.ReturnType, "None"))
                        {
                            AddDiagnostic(
                                offset + lines[lineNumber].IndexOf("return", StringComparison.Ordinal),
                                6,
                                $"Function '{function.Name}' must return a value of type '{function.ReturnType}'.");
                        }
                    }
                }

                offset += lines[lineNumber].Length + 1;
            }
        }
    }

    private string InferExpressionType(string expression, int offset)
    {
        var value = expression.Trim().TrimEnd(';');
        if (value.Length == 0)
            return "unknown";

        while (value.Length >= 2 && value[0] == '(' && value[^1] == ')' &&
               HasMatchingOuterParentheses(value))
            value = value[1..^1].Trim();

        if (value.StartsWith("await ", StringComparison.Ordinal))
        {
            var awaitedExpression = value[6..].TrimStart();
            var awaitedCall = Regex.Match(
                awaitedExpression,
                @"^(?<name>[A-Za-z_]\w*)\s*\(");

            if (awaitedCall.Success)
            {
                var awaitedFunction = ResolveFunction(awaitedCall.Groups["name"].Value);
                if (awaitedFunction is not null && awaitedFunction.IsAsync)
                    return awaitedFunction.ReturnType;
            }

            return InferExpressionType(
                awaitedExpression,
                offset + expression.IndexOf("await ", StringComparison.Ordinal) + 6);
        }

        if (value is "true" or "false" or "True" or "False")
            return "bool";
        if (value is "None" or "null")
            return "None";
        if (Regex.IsMatch(value, @"^[+-]?\d+$"))
            return "int";
        if (Regex.IsMatch(value, @"^[+-]?\d+\.\d+(?:[eE][+-]?\d+)?[fFdD]?$"))
            return value.EndsWith("f", StringComparison.OrdinalIgnoreCase) ? "float" : "double";

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return "str";
        if (value.Length >= 3 && value[0] == '\'' && value[^1] == '\'')
            return value.Length == 3 ? "char" : "str";

        if (value.StartsWith("[", StringComparison.Ordinal))
            return "list";
        if (value.StartsWith("{", StringComparison.Ordinal))
            return "dict";

        var call = Regex.Match(value, @"^(?<await>await\s+)?(?<name>[A-Za-z_]\w*)\s*\(");
        if (call.Success)
        {
            var target = ResolveFunction(call.Groups["name"].Value);
            if (target is not null)
                return target.IsAsync && !call.Groups["await"].Success
                    ? "Task"
                    : target.ReturnType;

            return call.Groups["name"].Value switch
            {
                "str" => "str",
                "Int" or "int" => "int",
                "Float" or "float" => "float",
                "Bool" or "bool" => "bool",
                "list" => "list",
                "dict" => "dict",
                "tuple" => "tuple",
                _ => "unknown"
            };
        }

        if (Regex.IsMatch(value, @"^[A-Za-z_]\w*$"))
        {
            var variable = ResolveVariable(value, offset);
            if (variable is not null)
                return variable.Type;

            if (ResolveFunction(value) is not null)
                return "function";
        }

        if (value.Contains("==", StringComparison.Ordinal) ||
            value.Contains("!=", StringComparison.Ordinal) ||
            value.Contains("<=", StringComparison.Ordinal) ||
            value.Contains(">=", StringComparison.Ordinal) ||
            value.Contains("&&", StringComparison.Ordinal) ||
            value.Contains("||", StringComparison.Ordinal) ||
            value.StartsWith("not ", StringComparison.Ordinal) ||
            Regex.IsMatch(value, @"\b(?:and|or|is|in)\b") ||
            Regex.IsMatch(value, @"(?<![<>=!])<(?![=])|(?<![<>=!])>(?![=])"))
            return "bool";

        var binaryType = InferArithmeticExpressionType(value, offset);
        if (binaryType is not null)
            return binaryType;

        return "unknown";
    }


    private string? InferArithmeticExpressionType(string expression, int offset)
    {
        var clean = expression;
        var match = Regex.Match(
            clean,
            @"^(?<left>.+?)\s*(?<operator>[+-])\s*(?<right>.+)$");

        if (!match.Success)
        {
            match = Regex.Match(
                clean,
                @"^(?<left>.+?)\s*(?<operator>[*/%])\s*(?<right>.+)$");
        }

        if (!match.Success)
            return null;

        var left = expression[match.Groups["left"].Index..(
            match.Groups["left"].Index + match.Groups["left"].Length)].Trim();
        var right = expression[match.Groups["right"].Index..(
            match.Groups["right"].Index + match.Groups["right"].Length)].Trim();

        if (left.Length == 0 || right.Length == 0)
            return null;

        var leftOffset = offset + expression.IndexOf(left, StringComparison.Ordinal);
        var rightOffset = offset + expression.LastIndexOf(right, StringComparison.Ordinal);
        var leftType = InferExpressionType(left, leftOffset);
        var rightType = InferExpressionType(right, rightOffset);

        if (match.Groups["operator"].Value == "+" &&
            (leftType == "str" || rightType == "str"))
        {
            return "str";
        }

        if (!IsNumericType(leftType) || !IsNumericType(rightType))
            return null;

        return PromoteNumericTypes(leftType, rightType);
    }

    private static bool IsNumericType(string type) =>
        type is "int" or "long" or "float" or "double" or "decimal";

    private static string PromoteNumericTypes(string left, string right)
    {
        if (left == "double" || right == "double")
            return "double";
        if (left == "float" || right == "float")
            return "float";
        if (left == "decimal" || right == "decimal")
            return "decimal";
        if (left == "long" || right == "long")
            return "long";
        return "int";
    }

    private VariableInfo? ResolveVariable(string name, int offset)
    {
        var currentFunction = FindContainingFunction(offset);
        var nonlocalOwner = currentFunction is not null &&
                            nonlocalDeclarations.TryGetValue(currentFunction.DeclarationOffset, out var nonlocals) &&
                            nonlocals.Contains(name)
            ? FindNonlocalBindingFunction(currentFunction, name)
            : null;

        return variables
            .Where(item =>
                item.Name == name &&
                item.ScopeStart <= offset &&
                offset <= item.ScopeEnd &&
                (item.DeclarationOffset <= offset ||
                 (nonlocalOwner is not null &&
                  FindContainingFunction(item.DeclarationOffset)?.DeclarationOffset ==
                      nonlocalOwner.DeclarationOffset)))
            .OrderBy(item => item.ScopeEnd - item.ScopeStart)
            .ThenByDescending(item => item.DeclarationOffset)
            .FirstOrDefault();
    }


    private VariableInfo? ResolvePreviousVariable(string name, int offset) =>
        variables
            .Where(item =>
                item.Name == name &&
                item.DeclarationOffset < offset &&
                item.ScopeStart <= offset &&
                offset < item.ScopeEnd)
            .OrderBy(item => item.ScopeEnd - item.ScopeStart)
            .ThenByDescending(item => item.DeclarationOffset)
            .FirstOrDefault();

    private FunctionInfo? ResolveFunction(string name)
    {
        var matches = functions.Where(function => function.Name == name).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private FunctionInfo? FindContainingFunction(int offset) =>
        functions
            .Where(function => function.BodyStart <= offset && offset < function.BodyEnd)
            .OrderBy(function => function.BodyEnd - function.BodyStart)
            .FirstOrDefault();

    private bool IsFunctionDeclarationAt(int offset)
    {
        var lineStartIndex = offset == 0 ? -1 : masked.LastIndexOf('\n', offset - 1);
        return Regex.IsMatch(masked[(lineStartIndex + 1)..offset], @"\bdef\s*$");
    }

    private (int Start, int End) FindFunctionBody(
        int lineNumber,
        int lineOffset,
        int parameterClose,
        int lineEnd)
    {
        var headerIndent = CountLeadingWhitespace(lines[lineNumber]);
        var nextLineStart = lineEnd < source.Length ? lineEnd + 1 : source.Length;
        var openBrace = masked.IndexOf('{', parameterClose + 1);
        var firstNewLine = masked.IndexOf('\n', parameterClose + 1);

        if (openBrace >= 0 && (firstNewLine < 0 || openBrace < firstNewLine + 1))
        {
            var closeBrace = FindMatchingDelimiter(masked, openBrace, '{', '}');
            if (closeBrace >= 0)
                return (openBrace + 1, closeBrace);
        }

        var cursor = nextLineStart;
        while (cursor < source.Length)
        {
            var nextEnd = FindLineEnd(source, cursor);
            var rawLine = source[cursor..nextEnd];

            if (rawLine.Trim().Length > 0)
            {
                if (masked[cursor..nextEnd].Trim() == "{")
                {
                    var brace = masked.IndexOf('{', cursor);
                    var close = FindMatchingDelimiter(masked, brace, '{', '}');
                    if (close >= 0)
                        return (brace + 1, close);
                }
                break;
            }

            cursor = nextEnd + 1;
        }

        cursor = nextLineStart;
        while (cursor < source.Length)
        {
            var nextEnd = FindLineEnd(source, cursor);
            var rawLine = source[cursor..nextEnd];

            if (rawLine.Trim().Length > 0 &&
                CountLeadingWhitespace(rawLine) <= headerIndent)
                return (nextLineStart, cursor);

            cursor = nextEnd + 1;
        }

        return (nextLineStart, source.Length);
    }

    private void AddDiagnostic(int offset, int length, string message)
    {
        var start = GetPosition(Math.Clamp(offset, 0, source.Length));
        var end = GetPosition(Math.Clamp(offset + Math.Max(1, length), 0, source.Length));

        diagnostics.Add(new Diagnostic
        {
            Range = new LspRange { Start = start, End = end },
            Severity = DiagnosticSeverity.Error,
            Source = "SharpThon",
            Message = message
        });
    }

    private LspPosition GetPosition(int offset)
    {
        var safe = Math.Clamp(offset, 0, source.Length);
        var line = 0;
        var lineStart = 0;

        for (var index = 0; index < safe; index++)
        {
            if (source[index] != '\n')
                continue;

            line++;
            lineStart = index + 1;
        }

        return new LspPosition { Line = line, Character = safe - lineStart };
    }

    private static string NormalizeType(string value)
    {
        var normalized = Regex.Replace(value.Trim(), @"\s+", string.Empty);
        return normalized switch
        {
            "string" or "System.String" => "str",
            "System.Int32" => "int",
            "System.Boolean" => "bool",
            "System.Char" => "char",
            "void" => "None",
            _ => normalized
        };
    }

    private static bool IsUnknown(string type) =>
        string.IsNullOrWhiteSpace(type) ||
        type is "unknown" or "dynamic" or "Any" or "any" or "object" or "var";

    private static bool IsAssignable(string expectedType, string actualType)
    {
        var expected = NormalizeType(expectedType);
        var actual = NormalizeType(actualType);

        if (IsUnknown(expected) || IsUnknown(actual))
            return true;

        var expectedBranches = expected.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var actualBranches = actual.Split('|', StringSplitOptions.RemoveEmptyEntries);

        // Every possible actual type must be accepted by at least one expected branch.
        if (actualBranches.Length > 1)
        {
            return actualBranches.All(actualBranch =>
                expectedBranches.Any(expectedBranch =>
                    IsAssignable(expectedBranch, actualBranch)));
        }

        if (expectedBranches.Length > 1)
        {
            return expectedBranches.Any(expectedBranch =>
                IsAssignable(expectedBranch, actual));
        }

        if (actual == "None")
            return expected is "None" or "null" ||
                   expected.EndsWith("?", StringComparison.Ordinal);

        if (expected.EndsWith("?", StringComparison.Ordinal))
            expected = expected[..^1];

        if (expected == actual)
            return true;

        if (expected == "float" && actual is "int" or "float")
            return true;
        if (expected == "double" && actual is "int" or "long" or "float" or "double")
            return true;
        if (expected == "decimal" && actual is "int" or "long" or "decimal")
            return true;
        if (expected == "long" && actual == "int")
            return true;

        return false;
    }

    private static string FormatParameter(ParameterInfo parameter)
    {
        var value = $"{parameter.Name}: {parameter.Type}";
        return parameter.HasDefault ? $"{value} = {parameter.DefaultValue}" : value;
    }

    private static bool HasMatchingOuterParentheses(string value)
    {
        var depth = 0;

        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '(')
                depth++;
            else if (value[index] == ')')
            {
                depth--;
                if (depth == 0 && index < value.Length - 1)
                    return false;
            }
        }

        return depth == 0;
    }

    private static int FindMatchingDelimiter(string text, int start, char opening, char closing)
    {
        if (start < 0 || start >= text.Length || text[start] != opening)
            return -1;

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

    private IEnumerable<(int Start, int End)> SplitTopLevel(int start, int end, char separator)
    {
        var segmentStart = start;
        var round = 0;
        var square = 0;
        var curly = 0;
        var angle = 0;

        for (var index = start; index < end; index++)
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
                case '<':
                    angle++;
                    break;
                case '>':
                    angle = Math.Max(0, angle - 1);
                    break;
            }

            if (masked[index] != separator || round + square + curly + angle != 0)
                continue;

            yield return (segmentStart, index);
            segmentStart = index + 1;
        }

        if (segmentStart <= end)
            yield return (segmentStart, end);
    }

    private static int FindLineEnd(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
    }

    private static int CountLeadingWhitespace(string line)
    {
        var index = 0;
        while (index < line.Length && line[index] is ' ' or '\t')
            index++;
        return index;
    }

    private static string MaskCommentsAndStrings(string text)
    {
        var chars = text.ToCharArray();
        var quote = '\0';
        var triple = false;
        var escaped = false;
        var lineComment = false;
        var blockComment = false;

        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];

            if (lineComment)
            {
                if (current == '\n')
                    lineComment = false;
                else
                    chars[index] = ' ';
                continue;
            }

            if (blockComment)
            {
                if (current == '*' && index + 1 < text.Length && text[index + 1] == '/')
                {
                    chars[index] = chars[index + 1] = ' ';
                    index++;
                    blockComment = false;
                }
                else if (current != '\n')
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

            if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                chars[index] = chars[index + 1] = ' ';
                index++;
                blockComment = true;
            }
            else if (current == '#' ||
                     (current == '/' && index + 1 < text.Length && text[index + 1] == '/'))
            {
                chars[index] = ' ';
                lineComment = true;
                if (current == '/')
                {
                    chars[index + 1] = ' ';
                    index++;
                }
            }
        }

        return new string(chars);
    }

    private sealed record ParameterInfo(
        string Name,
        string Type,
        string? DefaultValue,
        int DeclarationOffset,
        bool HasDefault);

    private sealed record FunctionInfo(
        string Name,
        IReadOnlyList<ParameterInfo> Parameters,
        string ReturnType,
        string Signature,
        int DeclarationOffset,
        int BodyStart,
        int BodyEnd,
        bool IsAsync);

    private sealed record FlowLine(
        int LineNumber,
        int Indent,
        string Code);

    private sealed record VariableInfo(
        string Name,
        string Type,
        int DeclarationOffset,
        int ScopeStart,
        int ScopeEnd);

    private sealed record ImportInfo(
        string Name,
        int DeclarationOffset,
        int LineNumber);
}
