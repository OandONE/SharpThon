using Sprache;
using System.Text;
using System.Text.RegularExpressions;

namespace Sharpton.Core;

public static class SharpThonParser
{

    private static string BuildLambda(
        IEnumerable<string> parameters,
        string body)
    {
        var paramList = parameters.ToList();

        if (paramList.Count == 1)
            return $"{paramList[0]} => {body}";

        return $"({string.Join(", ", paramList)}) => {body}";
    }

    private static string BuildAsyncLambda(
        IEnumerable<string> parameters,
        string body) =>
        $"async ({string.Join(", ", parameters)}) => {body}";

    private static bool IsAsyncLambdaExpression(string value) =>
        Regex.IsMatch(
            value.Trim(),
            @"^(?:async\s+lambda\s+[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*\s*:|" +
            @"async\s*\([^)]*\)\s*=>)"
        );

    private static int CountAsyncLambdaParameters(string value)
    {
        var trimmed = value.Trim();
        var sourceMatch = Regex.Match(
            trimmed,
            @"^async\s+lambda\s+(?<parameters>[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*:"
        );

        if (sourceMatch.Success)
            return sourceMatch.Groups["parameters"].Value.Split(',').Length;

        var generatedMatch = Regex.Match(
            trimmed,
            @"^async\s*\((?<parameters>[^)]*)\)\s*=>"
        );

        return generatedMatch.Success &&
               generatedMatch.Groups["parameters"].Value.Trim().Length > 0
            ? generatedMatch.Groups["parameters"].Value.Split(',').Length
            : 0;
    }

    private static bool IsLambdaExpression(string value)
    {
        var trimmed = value.Trim();
        return Regex.IsMatch(
            trimmed,
            @"^(?:async\s+lambda\s+[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*\s*:|async\s*\([^)]*\)\s*=>|(?:[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*|\([^)]*\))\s*=>)"
        );
    }

    private static int CountLambdaParameters(string value)
    {
        var trimmed = value.Trim();
        var arrowIndex = trimmed.IndexOf("=>");
        if (arrowIndex < 0) return 1;

        var paramPart = trimmed.Substring(0, arrowIndex).Trim();

        if (paramPart.StartsWith("(") && paramPart.EndsWith(")"))
        {
            paramPart = paramPart.Substring(1, paramPart.Length - 2).Trim();
            if (string.IsNullOrEmpty(paramPart)) return 0;
            return paramPart.Split(',').Length;
        }

        if (paramPart.Contains(','))
            return paramPart.Split(',').Length;
        else
            return 1;
    }

    private static string BuildFuncType(int paramCount)
    {
        if (paramCount <= 0) return "Func<dynamic>";
        var types = string.Join(", ", Enumerable.Repeat("dynamic", paramCount));
        return $"Func<{types}, dynamic>";
    }

    private static string BuildAsyncFuncType(int paramCount)
    {
        var types = Enumerable
            .Repeat("dynamic", paramCount)
            .Append("Task<dynamic>");
        return $"Func<{string.Join(", ", types)}>";
    }

    private static string BuildFunctionModifierPrefix(
        IEnumerable<string> modifiers)
    {
        var parts = modifiers
            .Where(modifier => modifier != "async")
            .ToList();

        return parts.Count == 0
            ? "static "
            : string.Join(" ", parts) + " ";
    }

    private static string BuildFunctionParameter(
        string name,
        IOption<string> type,
        IOption<string> defaultValue)
    {
        string csharpType;

        if (type.IsDefined)
        {
            csharpType = MapTypeName(type.Get());
        }
        else if (defaultValue.IsDefined)
        {
            // Optional parameters need a concrete type for the default value
            // to be a valid C# constant.
            csharpType = InferDefaultParameterType(defaultValue.Get());
        }
        else
        {
            // Untyped parameters must support SharpThon operators at runtime
            // (for example x + y and x * y). Using object makes those
            // expressions invalid C#, while dynamic preserves the language's
            // untyped behavior.
            csharpType = "dynamic";
        }

        var suffix = defaultValue.IsDefined
            ? $" = {defaultValue.Get()}"
            : "";

        return $"{csharpType} {name}{suffix}";
    }

    private static string InferDefaultParameterType(string value)
    {
        value = value.Trim();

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

        if (value is "null" or "None")
            return "object?";

        return "dynamic";
    }

    private static string BuildForLoop(string variableName, string restOfLine)
    {
        var text = restOfLine.Trim();
        var headerMatch = Regex.Match(
            text,
            @"^(?<expression>.*)\)\s*\{\s*(?:(?://|#).*)?$"
        );

        if (!headerMatch.Success)
            return $"foreach (var {variableName} in {text.TrimEnd(')', '{', ' ')} ) {{";

        var expression = headerMatch.Groups["expression"].Value.Trim();

        if (IsCountExpression(expression))
        {
            return
                $"foreach (var {variableName} in " +
                $"Enumerable.Range(0, {expression})) {{";
        }

        return
            $"foreach (var {variableName} in " +
            $"SharpThonRuntime.Iterate({expression})) {{";
    }

    // `for (item in collection)` iterates the collection. `range(...)` is the
    // explicit form for a dynamic count.
    private static bool IsCountExpression(string expression)
    {
        expression = expression.Trim();

        if (Regex.IsMatch(expression, @"^\d+$"))
            return true;

        if (Regex.IsMatch(expression, @"^\d+(?:\s*[+\-*/]\s*\d+)+$"))
            return true;

        return expression.StartsWith("SharpThonBuiltins.len(", StringComparison.Ordinal) ||
               expression.StartsWith("len(", StringComparison.Ordinal);
    }

    private static string BuildListLiteral(string content)
    {
        // Empty list
        if (string.IsNullOrWhiteSpace(content))
            return "new List<object>()";

        var items = content
            .Split(',')
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToArray();

        if (items.Length == 0)
            return "new List<object>()";

        string elementType = InferListElementType(items);

        return $"new List<{elementType}> {{ {string.Join(", ", items)} }}";
    }

    private static string InferListElementType(string[] items)
    {
        bool allInt = items.All(
            x => int.TryParse(x, out _)
        );

        if (allInt)
            return "int";

        bool allDouble = items.All(
            x => double.TryParse(
                x,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out _
            )
        );

        if (allDouble)
            return "double";

        bool allBool = items.All(
            x =>
                x == "true" ||
                x == "false"
        );

        if (allBool)
            return "bool";

        bool allString = items.All(
            x =>
                x.Length >= 2 &&
                x.StartsWith("\"") &&
                x.EndsWith("\"")
        );

        if (allString)
            return "string";

        // Mixed / unknown expressions.
        return "object";
    }

    private static string GetVariableCSharpType(
        IOption<string> type,
        IEnumerable<string> modifiers,
        string value)
    {
        if (type.IsDefined)
            return type.Get();

        if (modifiers.Any(m => m == "const" || m == "readonly"))
            return InferVariableTypeFromValue(value);

        if (IsLambdaExpression(value))
        {
            if (IsAsyncLambdaExpression(value))
                return BuildAsyncFuncType(CountAsyncLambdaParameters(value));

            return BuildFuncType(CountLambdaParameters(value));
        }

        // `var x = null` is not valid C# because the type cannot be inferred.
        if (value.Trim() is "null" or "None")
            return "object?";

        return "var";
    }

    private static string InferVariableTypeFromValue(string value)
    {
        value = value.Trim();

        if (value.Length >= 2 &&
            value.StartsWith("\"") &&
            value.EndsWith("\""))
        {
            return "string";
        }

        if (value == "true" || value == "false")
            return "bool";

        if (Regex.IsMatch(value, @"^-?\d+$"))
            return "int";

        if (Regex.IsMatch(value, @"^-?\d+\.\d+[fF]?$"))
        {
            return value.EndsWith(
                "f",
                StringComparison.OrdinalIgnoreCase
            )
                ? "float"
                : "double";
        }

        return "object";
    }

    private static readonly Parser<string> AccessModifier =
        Parse.String("public")
            .Or(Parse.String("private"))
            .Or(Parse.String("protected"))
            .Text()
            .Token();

    private static readonly Parser<string> ConstModifier =
        Parse.String("const").Text().Token();

    private static readonly Parser<string> ReadonlyModifier =
        Parse.String("readonly").Text().Token();

    private static readonly Parser<string> StaticModifier =
        Parse.String("static").Text().Token();

    private static readonly Parser<IEnumerable<string>> FunctionModifiers =
        Parse.String("public").Text().Token()
            .Or(Parse.String("private").Text().Token())
            .Or(Parse.String("protected").Text().Token())
            .Or(Parse.String("static").Text().Token())
            .Or(Parse.String("async").Text().Token())
            .Many();

    private static readonly Parser<IEnumerable<string>> VariableModifiers =
        from access in AccessModifier.Optional()
        from staticKw in StaticModifier.Optional()
        from constKw in ConstModifier.Optional()
        from readonlyKw in ReadonlyModifier.Optional()
        select new[]
        {
            access.GetOrElse(""),
            staticKw.IsDefined ? "static" : "",
            constKw.IsDefined ? "const" : "",
            readonlyKw.IsDefined ? "readonly" : ""
        }.Where(x => !string.IsNullOrEmpty(x));

    // Base Tokens
    public static readonly Parser<string> Identifier =
        from first in Parse.Letter.Or(Parse.Char('_'))
        from rest in Parse.LetterOrDigit.Or(Parse.Char('_')).Many()
        select first + new string(rest.ToArray());
        
    public static readonly Parser<string> String = 
        Parse.Char('"').Until(Parse.Char('"')).Text().Token();

    public static readonly Parser<string> Number =
        Parse.Digit.AtLeastOnce().Text().Token();
    
    public static readonly Parser<string> FieldDecl =
        from modifier in
        (
            Parse.String("public")
                .Or(Parse.String("private"))
                .Or(Parse.String("protected"))
                .Text()
                .Token()
        )
        from name in Identifier
        from colon in Parse.Char(':').Token()
        from type in TypeName
        select $"{modifier} {type} {name};";
    private static string MapTypeName(string type)
    {
        return type switch
        {
            "str" => "string",
            "Any" => "object",
            "set" => "HashSet<object>",
            "tuple" => "SharpThonTuple",
            "null" => "void",
            _ => type
        };
    }

    private static string WrapAsyncReturnType(string type)
    {
        if (type is "void" or "None")
            return "Task";

        if (type == "Task" ||
            type.StartsWith("Task<", StringComparison.Ordinal))
            return type;

        return $"Task<{type}>";
    }

    public static readonly Parser<string> TypeName =
        Parse.Ref(() =>
            from name in Identifier
            from genericArgs in (
                from open in Parse.Char('<').Token()
                from args in TypeName.DelimitedBy(Parse.Char(',').Token())
                from close in Parse.Char('>').Token()
                select args.ToList()
            ).Optional()
            from nullable in Parse.Char('?').Token().Optional()
            let baseType = genericArgs.IsDefined
                ? $"{MapTypeName(name)}<{string.Join(", ", genericArgs.Get())}>"
                : MapTypeName(name)
            select baseType + (nullable.IsDefined ? "?" : "")
        );

    // Field declaration without an initializer:
    //
    //   public name: str
    //   private age: int
    //   static Count: int
    //   readonly _host: str
    //
    // A field with an initializer is handled by VariableDecl.
    public static readonly Parser<string> FieldDeclaration =
        from access in AccessModifier.Optional()
        from staticKw in Parse.String("static").Token().Optional()
        from readonlyKw in Parse.String("readonly").Token().Optional()
        from name in Identifier
        from colon in Parse.Char(':').Token()
        from type in TypeName
        select
            $"{(access.IsDefined ? access.Get() + " " : "public ")}" +
            $"{(staticKw.IsDefined ? "static " : "")}" +
            $"{(readonlyKw.IsDefined ? "readonly " : "")}" +
            $"{type} {name};";

    // Constructor-shaped values are parsed separately from generic values.
    // Whether the name is actually a class is resolved by Transpiler using
    // the classes declared in the current source file.
    public static readonly Parser<string> ConstructorCall =
        from typeName in Identifier
        from openParen in Parse.Char('(').Token()
        from arguments in Parse.CharExcept(")\n\r").Many().Text()
        from closeParen in Parse.Char(')').Token()
        select typeName + "(" + arguments + ")";

    private static string BuildTupleExpression(IEnumerable<string> items)
    {
        var values = items.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (values.Count == 0)
            return "new SharpThonTuple()";

        return $"new SharpThonTuple({string.Join(", ", values.Select(x => $"(object){x}"))})";
    }

    private static string BuildSetExpression(IEnumerable<string> items)
    {
        var values = items.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (values.Count == 0)
            return "new HashSet<object>()";

        return $"new HashSet<object> {{ {string.Join(", ", values)} }}";
    }

    // Python-like tuple literal: (1, 2) / (1, "two", true)
    // Parenthesized expressions without a comma are intentionally left to the
    // normal expression parser, so `(x + 1)` is not treated as a tuple.
    public static readonly Parser<string> TupleLiteral =
        Parse.Ref(() =>
            from open in Parse.Char('(').Token()
            from first in ValueLiteral
            from rest in (
                from comma in Parse.Char(',').Token()
                from next in ValueLiteral
                select next
            ).Many()
            from trailingComma in Parse.Char(',').Token().Optional()
            from close in Parse.Char(')').Token()
            select BuildTupleExpression(new[] { first }.Concat(rest))
        );

    // Python-like set literal: {1, 2, 3}. Dictionary literals are handled
    // separately and therefore take precedence whenever a colon is present.
    public static readonly Parser<string> SetLiteral =
        Parse.Ref(() =>
            from open in Parse.Char('{').Token()
            from first in ValueLiteral
            from rest in (
                from comma in Parse.Char(',').Token()
                from next in ValueLiteral
                select next
            ).Many()
            from trailingComma in Parse.Char(',').Token().Optional()
            from close in Parse.Char('}').Token()
            select BuildSetExpression(new[] { first }.Concat(rest))
        );

    // Recursive collection value parser. Allows nested lists and dictionaries.
    public static readonly Parser<string> ValueLiteral =
        Parse.Ref(() =>
            DictionaryLiteral
                .Or(ListLiteral)
                .Or(TupleLiteral)
                .Or(SetLiteral)
                .Or(ConstructorCall)
                .Or(
                    Parse.CharExcept(",}]\n\r")
                        .AtLeastOnce()
                        .Text()
                        .Select(x => x.Trim())
                )
        );

    // List literal:
    // [1, 2, 3]
    // [[1, 2], [3, 4]]
    // [ {"a": 1}, {"b": 2} ]
    public static readonly Parser<string> ListLiteral =
        Parse.Ref(() =>
            from open in Parse.Char('[').Token()
            from items in
                ValueLiteral
                    .DelimitedBy(Parse.Char(',').Token())
                    .Optional()
            from close in Parse.Char(']').Token()
            select BuildListExpression(
                items.GetOrElse(new List<string>())
            )
        );

    private static string BuildDictionaryExpression(
        IEnumerable<(string Key, string Value)> entries)
    {
        var values = entries.ToList();

        if (values.Count == 0)
            return "new Dictionary<object, object>()";

        var initializer = string.Join(
            ", ",
            values.Select(x => $"[{x.Key}] = {x.Value}")
        );

        return $"new Dictionary<object, object> {{ {initializer} }}";
    }

    public static readonly Parser<string> DictionaryLiteral =
        from open in Parse.Char('{').Token()
        from entries in (
            from key in
                Parse.CharExcept(":,}\n\r")
                    .AtLeastOnce()
                    .Text()
                    .Select(x => x.Trim())
            from colon in Parse.Char(':').Token()
            from value in ValueLiteral
            select (Key: key, Value: value)
        ).DelimitedBy(Parse.Char(',').Token()).Optional()
        from close in Parse.Char('}').Token()
        select BuildDictionaryExpression(
            entries.GetOrElse(
                new List<(string Key, string Value)>()
            )
        );

    private static string BuildListExpression(
        IEnumerable<string> items)
    {
        var values = items
            .Select(x => x.Trim())
            .ToList();

        if (values.Count == 0)
            return "new List<object>()";

        var elementType = InferListElementType(values);

        return
            $"new List<{elementType}> " +
            $"{{ {string.Join(", ", values)} }}";
    }

    private static string InferListElementType(
        List<string> values)
    {
        if (values.Count == 0)
            return "object";

        if (values.All(IsListExpression))
        {
            var nestedTypes = values
                .Select(GetListElementTypeFromExpression)
                .Distinct()
                .ToList();

            if (nestedTypes.Count == 1)
                return $"List<{nestedTypes[0]}>";

            return "List<object>";
        }

        if (values.All(IsDictionaryExpression))
            return "Dictionary<object, object>";

        var types = values
            .Select(InferListValueType)
            .Distinct()
            .ToList();

        if (types.Count == 1)
            return types[0];

        return "object";
    }

    private static bool IsListExpression(string value)
    {
        value = value.Trim();
        return value.StartsWith("new List<", StringComparison.Ordinal) &&
               value.Contains('>');
    }

    private static bool IsDictionaryExpression(string value)
    {
        value = value.Trim();
        return value.StartsWith("new Dictionary<", StringComparison.Ordinal) &&
               value.Contains('>');
    }

    private static string GetListElementTypeFromExpression(
        string value)
    {
        value = value.Trim();

        const string prefix = "new List<";

        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return "object";

        var start = prefix.Length;
        var end = value.LastIndexOf('>');

        if (end < 0)
            return "object";

        return value.Substring(start, end - start);
    }

    private static string InferListValueType(
        string value)
    {
        value = value.Trim();

        if (IsListExpression(value))
            return GetListElementTypeFromExpression(value);

        if (IsDictionaryExpression(value))
            return "Dictionary<object, object>";

        if (
            value.StartsWith("\"") &&
            value.EndsWith("\"")
        )
            return "string";

        if (
            value == "true" ||
            value == "false"
        )
            return "bool";

        if (Regex.IsMatch(value, @"^-?\d+$"))
            return "int";

        if (Regex.IsMatch(value, @"^-?\d+\.\d+[fF]?$"))
        {
            if (value.EndsWith("f", StringComparison.OrdinalIgnoreCase))
                return "float";

            return "double";
        }

        return "object";
    }

    private static string ApplyDeclaredTypeToDictionary(
        IOption<string> type,
        string value)
    {
        if (!type.IsDefined)
            return value;

        var declaredType = type.Get();

        if (!declaredType.StartsWith(
                "Dictionary<",
                StringComparison.Ordinal))
            return value;

        if (!value.StartsWith(
                "new Dictionary<object, object>",
                StringComparison.Ordinal))
            return value;

        var genericArguments = ExtractGenericArguments(declaredType);

        if (genericArguments.Count != 2)
            return value;

        return ConvertDictionaryExpression(
            value,
            genericArguments[0],
            genericArguments[1]
        );
    }

    private static string ConvertDictionaryExpression(
        string value,
        string expectedKeyType,
        string expectedValueType)
    {
        value = value.Trim();

        var openBrace = value.IndexOf('{');
        var closeBrace = value.LastIndexOf('}');

        if (openBrace < 0 || closeBrace < openBrace)
            return value;

        var body = value.Substring(
            openBrace + 1,
            closeBrace - openBrace - 1
        ).Trim();

        if (body.Length == 0)
            return
                $"new Dictionary<{expectedKeyType}, {expectedValueType}>()";

        var entries = SplitTopLevelCommaSeparated(body);
        var convertedEntries = new List<string>();

        foreach (var entry in entries)
        {
            var separator = entry.IndexOf("] = ", StringComparison.Ordinal);

            if (separator < 0)
            {
                convertedEntries.Add(entry.Trim());
                continue;
            }

            var key = entry.Substring(0, separator + 1).Trim();
            var itemValue = entry.Substring(separator + 4).Trim();

            var rawKey = key.StartsWith("[") && key.EndsWith("]")
                ? key.Substring(1, key.Length - 2).Trim()
                : key;

            var convertedKey = ConvertCollectionValue(
                rawKey,
                expectedKeyType
            );

            var convertedValue = ConvertCollectionValue(
                itemValue,
                expectedValueType
            );

            convertedEntries.Add(
                $"[{convertedKey}] = {convertedValue}"
            );
        }

        return
            $"new Dictionary<{expectedKeyType}, {expectedValueType}> " +
            $"{{ {string.Join(", ", convertedEntries)} }}";
    }

    private static string ApplyDeclaredTypeToCollection(
        IOption<string> type,
        string value)
    {
        if (!type.IsDefined)
            return value;

        var declaredType = type.Get();

        if (declaredType.StartsWith("Dictionary<", StringComparison.Ordinal))
            return ApplyDeclaredTypeToDictionary(type, value);

        if (!declaredType.StartsWith("List<", StringComparison.Ordinal))
            return value;

        if (!value.StartsWith("new List<", StringComparison.Ordinal))
            return value;

        var elementType = ExtractGenericArgument(declaredType);

        if (string.IsNullOrEmpty(elementType))
            return value;

        return ConvertListExpression(value, elementType);
    }

    private static string ConvertListExpression(
        string value,
        string expectedElementType)
    {
        value = value.Trim();

        var openBrace = value.IndexOf('{');
        var closeBrace = value.LastIndexOf('}');

        if (openBrace < 0 || closeBrace < openBrace)
            return value;

        var body = value.Substring(
            openBrace + 1,
            closeBrace - openBrace - 1
        ).Trim();

        var items = SplitTopLevelCommaSeparated(body);

        var convertedItems = items
            .Select(item => ConvertCollectionValue(
                item,
                expectedElementType
            ))
            .ToList();

        return
            $"new List<{expectedElementType}> " +
            $"{{ {string.Join(", ", convertedItems)} }}";
    }

    private static string ConvertCollectionValue(
        string value,
        string expectedType)
    {
        value = value.Trim();

        if (expectedType.StartsWith("List<", StringComparison.Ordinal) &&
            value.StartsWith("new List<", StringComparison.Ordinal))
        {
            var nestedElementType = ExtractGenericArgument(expectedType);

            if (!string.IsNullOrEmpty(nestedElementType))
                return ConvertListExpression(value, nestedElementType);
        }

        if (expectedType.StartsWith(
                "Dictionary<",
                StringComparison.Ordinal) &&
            value.StartsWith(
                "new Dictionary<object, object>",
                StringComparison.Ordinal))
        {
            var genericArguments = ExtractGenericArguments(expectedType);

            if (genericArguments.Count == 2)
            {
                return ConvertDictionaryExpression(
                    value,
                    genericArguments[0],
                    genericArguments[1]
                );
            }
        }

        if (expectedType == "float" &&
            Regex.IsMatch(value, @"^-?\d+\.\d+$"))
        {
            return value + "f";
        }

        return value;
    }

    private static List<string> ExtractGenericArguments(string type)
    {
        var open = type.IndexOf('<');
        var close = type.LastIndexOf('>');

        if (open < 0 || close <= open)
            return new List<string>();

        var body = type.Substring(
            open + 1,
            close - open - 1
        );

        return SplitTopLevelCommaSeparated(body);
    }

    private static string ExtractGenericArgument(string type)
    {
        var open = type.IndexOf('<');
        var close = type.LastIndexOf('>');

        if (open < 0 || close <= open)
            return "";

        return type.Substring(
            open + 1,
            close - open - 1
        );
    }

    private static List<string> SplitTopLevelCommaSeparated(
        string value)
    {
        var result = new List<string>();
        var current = new StringBuilder();

        var angleDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;
        var inString = false;
        var escaped = false;

        foreach (var ch in value)
        {
            if (ch == '"' && !escaped)
                inString = !inString;

            if (!inString)
            {
                if (ch == '<') angleDepth++;
                else if (ch == '>') angleDepth--;
                else if (ch == '{') braceDepth++;
                else if (ch == '}') braceDepth--;
                else if (ch == '[') bracketDepth++;
                else if (ch == ']') bracketDepth--;
            }

            if (
                ch == ',' &&
                !inString &&
                angleDepth == 0 &&
                braceDepth == 0 &&
                bracketDepth == 0
            )
            {
                result.Add(current.ToString().Trim());
                current.Clear();
                escaped = false;
                continue;
            }

            current.Append(ch);

            if (ch == '\\' && !escaped)
                escaped = true;
            else
                escaped = false;
        }

        if (current.Length > 0)
            result.Add(current.ToString().Trim());

        return result;
    }

    // Variables: x = 10 Or x: int = 10
    public static readonly Parser<string> VariableDecl =
        from modifiers in VariableModifiers

        from name in Identifier

        from type in (
            from colon in Parse.Char(':').Token()
            from t in TypeName
            select t
        ).Optional()

        from eq in Parse.Char('=').Token()

        from value in
            DictionaryLiteral
                .Or(ListLiteral)
                .Or(TupleLiteral)
                .Or(SetLiteral)
                .Or(AsyncLambdaExpression)
                .Or(ConstructorCall)
                .Or(LambdaExpression)
                .Or(Parse.CharExcept(";\n\r").AtLeastOnce().Text())

        from semicolon in Parse.Char(';').Optional()

        let rawValue = value.Trim()
        let csharpType = GetVariableCSharpType(
            type,
            modifiers,
            rawValue
        )
        let finalValue = ApplyDeclaredTypeToCollection(
            type,
            rawValue
        )
        let modifierString = modifiers.Any()
            ? string.Join(" ", modifiers) + " "
            : ""

        select
            $"{modifierString}" +
            $"{csharpType} " +
            $"{name} = {finalValue};";

    // Properties: [public|private|protected] [static] Name -> Type {
    public static readonly Parser<string> PropertyDecl =
        from access in Parse.String("public")
            .Or(Parse.String("private"))
            .Or(Parse.String("protected"))
            .Text()
            .Token()
            .Optional()
        from staticKw in Parse.String("static").Token().Optional()
        from name in Identifier
        from arrow in Parse.String("->").Token()
        from type in TypeName
        select $"{(access.IsDefined ? access.Get() : "public")} " +
            $"{(staticKw.IsDefined ? "static " : "")}" +
            $"{(type == "str" ? "string" : type == "Any" ? "object" : type)} " +
            $"{name} {{";

    // Property accessors
    public static readonly Parser<string> GetAccessor =
        from getKw in Parse.String("get").Token()
        from openBrace in Parse.Char('{').Token()
        select "get {";

    public static readonly Parser<string> SetAccessor =
        from setKw in Parse.String("set").Token()
        from openParen in Parse.Char('(').Token()
        from value in Parse.String("value").Token()
        from closeParen in Parse.Char(')').Token()
        from openBrace in Parse.Char('{').Token()
        select "set {";

    // Balanced condition fragments. The old implementation stopped at the
    // first ')' which broke conditions such as `if (a && (b || c))`.
    private static readonly Parser<string> QuotedConditionString =
        from open in Parse.Char('"')
        from content in Parse.CharExcept('"').Many().Text()
        from close in Parse.Char('"')
        select "\"" + content + "\"";

    // Character literals such as ')' and '"' must be consumed as a unit or
    // they would be mistaken for the condition's closing parenthesis.
    private static readonly Parser<string> QuotedConditionChar =
        from open in Parse.Char('\'')
        from content in Parse.CharExcept('\'').Many().Text()
        from close in Parse.Char('\'')
        select "'" + content + "'";

    private static readonly Parser<string> ParenthesizedCondition =
        Parse.Ref(() =>
            from open in Parse.Char('(')
            from content in ConditionPart.Many()
            from close in Parse.Char(')')
            select open + string.Concat(content) + close
        );

    private static readonly Parser<string> ConditionPart =
        Parse.Ref(() => QuotedConditionChar)
            .Or(Parse.Ref(() => QuotedConditionString))
            .Or(Parse.Ref(() => ParenthesizedCondition))
            .Or(Parse.CharExcept("()\"'\n\r").AtLeastOnce().Text());

    private static readonly Parser<string> Condition =
        ConditionPart.Many().Select(parts => string.Concat(parts));

    // If
    public static readonly Parser<string> IfStatement = 
        from ifKw in Parse.String("if").Token()
        from openP in Parse.Char('(').Token()
        from condition in Condition
        from closeP in Parse.Char(')').Token()
        select $"if ({condition}) {{";

    // Elif
    public static readonly Parser<string> ElifStatement = 
        from elifKw in Parse.String("elif").Token()
        from openP in Parse.Char('(').Token()
        from condition in Condition
        from closeP in Parse.Char(')').Token()
        select $"else if ({condition}) {{";

    // Else
    public static readonly Parser<string> ElseStatement = 
        from elseKw in Parse.String("else").Token()
        select $"else {{";

    // Close Brace
    public static readonly Parser<string> CloseBrace = 
        from brace in Parse.Char('}').Token()
        select "}";

    // C-style For Loop: for (i = 0; i < 10; i++)
    public static readonly Parser<string> CStyleForLoop =
        from forKw in Parse.String("for").Token()
        from openP in Parse.Char('(').Token()
        from varName in Identifier
        from equalsSign in Parse.Char('=').Token()
        from initialValue in Parse.CharExcept(";\n\r").AtLeastOnce().Text()
        from firstSemicolon in Parse.Char(';').Token()
        from condition in Parse.CharExcept(";\n\r").AtLeastOnce().Text()
        from secondSemicolon in Parse.Char(';').Token()
        from increment in Parse.CharExcept(")\n\r").AtLeastOnce().Text()
        from closeP in Parse.Char(')').Token()
        select $"for (int {varName} = {initialValue.Trim()}; {condition.Trim()}; {increment.Trim()}) {{";

    // Lambda
    public static readonly Parser<string> LambdaExpression =
        from parameters in Identifier.DelimitedBy(Parse.Char(',').Token())
        from arrow in Parse.String("=>").Token()
        from body in Parse.CharExcept(";\n\r").AtLeastOnce().Text()
        select BuildLambda(parameters, body.Trim());

    public static readonly Parser<string> AsyncLambdaExpression =
        (
            from asyncKw in Parse.String("async").Token()
            from lambdaKw in Parse.String("lambda").Token()
            from parameters in Identifier.DelimitedBy(Parse.Char(',').Token())
            from colon in Parse.Char(':').Token()
            from body in Parse.CharExcept(";\n\r").AtLeastOnce().Text()
            select BuildAsyncLambda(parameters, body.Trim())
        ).Or(
            from asyncKw in Parse.String("async").Token()
            from open in Parse.Char('(').Token()
            from parameters in Identifier.DelimitedBy(Parse.Char(',').Token())
            from close in Parse.Char(')').Token()
            from arrow in Parse.String("=>").Token()
            from body in Parse.CharExcept(";\n\r").AtLeastOnce().Text()
            select BuildAsyncLambda(parameters, body.Trim())
        );

    // Range/collection-based For Loop:
    //
    //   for (i in 5)              -> foreach (var i in Enumerable.Range(0, 5))
    //   for (i in range(5))       -> foreach (var i in SharpThonBuiltins.range(5))
    //   for (item in items)       -> foreach (var item in items)
    //   for (i in len(items))     -> foreach (var i in Enumerable.Range(0, len(items)))
    //
    // The whole remainder of the line is parsed so nested parentheses (for
    // example `range(5)` or `data["key"]`) are not cut short.
    public static readonly Parser<string> ForLoop =
        from forKw in Parse.String("for").Token()
        from openP in Parse.Char('(').Token()
        from varName in Identifier
        from inKw in Parse.String("in").Token()
        from rest in Parse.CharExcept("\n\r").Many().Text()
        select BuildForLoop(varName, rest);

    // While Loop
    public static readonly Parser<string> WhileLoop = 
        from whileKw in Parse.String("while").Token()
        from openP in Parse.Char('(').Token()
        from condition in Condition
        from closeP in Parse.Char(')').Token()
        select $"while ({condition}) {{";

    // Function
    public static readonly Parser<string> FunctionDecl =
        from modifiers in FunctionModifiers

        from defKw in Parse.String("def").Token()
        from name in Identifier
        from openP in Parse.Char('(').Token()

        from args in (
            from param in Identifier

            from type in (
                from colon in Parse.Char(':').Token()

                from t in TypeName

                select t
            ).Optional()

            from defaultValue in (
                from eqSign in Parse.Char('=').Token()

                from defaultValueText in Parse.CharExcept(",)\n\r").AtLeastOnce().Text()

                select defaultValueText.Trim()
            ).Optional()

            select BuildFunctionParameter(param, type, defaultValue)

        ).DelimitedBy(Parse.Char(',').Token()).Optional()

        from closeP in Parse.Char(')').Token()

        from returnType in (
            from arrow in Parse.String("->").Token()

            from t in TypeName

            select t
        ).Optional()

        select $"{BuildFunctionModifierPrefix(modifiers)}{(
            returnType.IsDefined
                ? (
                    returnType.Get() == "str"
                        ? "string"
                        : returnType.Get() == "Any"
                            ? "object"
                            : returnType.Get() == "None"
                                ? "void"
                                : returnType.Get()
                )
                : "object"
        )} {name}({string.Join(", ", args.GetOrElse(new List<string>()))}) {{";
    // Write
    public static readonly Parser<string> WriteCall = 
        from write in Parse.String("Write").Token()
        from open in Parse.Char('(').Token()
        from args in (
            from arg in Parse.CharExcept(",)\n\r").AtLeastOnce().Text()
            select arg.Trim()
        ).DelimitedBy(Parse.Char(',').Token())
        from close in Parse.Char(')').Token()
        select $"Console.WriteLine({string.Join(", ", args)});";
    
    public static readonly Parser<string> Increment = 
        from name in Identifier
        from plus in Parse.String("++").Token()
        select $"{name} += 1;";
    
    // Try
    public static readonly Parser<string> TryStatement = 
        from tryKw in Parse.String("try").Token()
        select "try {";

    // Catch (with "except" alias)
    public static readonly Parser<string> CatchStatement =
        from catchKw in Parse.String("catch")
            .Or(Parse.String("except"))
            .Token()

        from args in (
            from openP in Parse.Char('(').Token()
            from exceptionType in Identifier
            from asKw in Parse.String("as").Token().Optional()
            from varName in Identifier.Optional()
            from closeP in Parse.Char(')').Token()
            select varName.IsDefined
                ? $"catch ({exceptionType} {varName.Get()}) {{"
                : $"catch ({exceptionType}) {{"
        ).Optional()

        select args.IsDefined
            ? args.Get()
            : "catch {";
    
    public static readonly Parser<string> CloseAndCatch = 
        from close in Parse.Char('}').Token()
        from catchKw in Parse.String("catch").Or(Parse.String("except")).Token()
        from args in (
            from openP in Parse.Char('(').Token()
            from exceptionType in Identifier
            from asKw in Parse.String("as").Token().Optional()
            from varName in Identifier.Optional()
            from closeP in Parse.Char(')').Token()
            select varName.IsDefined 
                ? $"catch ({exceptionType} {varName.Get()}) {{" 
                : $"catch ({exceptionType}) {{"
        ).Optional()
        select args.IsDefined ? $"}} {args.Get()}" : "} catch {";

    // Finally
    public static readonly Parser<string> FinallyStatement =
        from finallyKw in Parse.String("finally").Token()
        select "finally {";
    
    public static readonly Parser<string> CloseAndFinally = 
        from close in Parse.Char('}').Token()
        from finallyKw in Parse.String("finally").Token()
        select "} finally {";

    // C# namespace, alias, and generated using-static directives.
    public static readonly Parser<string> UsingStatement =
        from statement in Parse.Regex(
            @"(?:global\s+)?using\s+(?:static\s+)?[A-Za-z_][A-Za-z0-9_.]*(?:\s*=\s*[A-Za-z_][A-Za-z0-9_.]*)?\s*;?"
        )
        select statement.Trim().TrimEnd(';') + ";";

    // import to using
    public static readonly Parser<string> ImportStatement =
        from importKw in Parse.String("import").Token()
        from ns in Parse.Regex(@"[A-Za-z_][A-Za-z0-9_.]*").Token()
        select $"using {ns};";

    // Python scope declarations affect name binding in the type checker.
    // They intentionally emit no C# statement.
    public static readonly Parser<string> ScopeDeclaration =
        from statement in Parse.Regex(
            @"(?:global|nonlocal)\s+[A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*\s*;?"
        )
        select string.Empty;

    // Return
    public static readonly Parser<string> ReturnStatement =
        from ret in Parse.String("return").Token()
        from value in Parse.CharExcept("\n\r").Many().Text()
        select $"return {value.Trim()};";

    public static readonly Parser<string> YieldStatement =
        from yieldKw in Parse.String("yield").Token()
        from value in Parse.CharExcept("\n\r").AtLeastOnce().Text()
        select $"yield return {value.Trim().TrimEnd(';')};";

    // Pass (Python placeholder statement)
    public static readonly Parser<string> PassStatement =
        from passKw in Parse.String("pass").Token()
        select "";

    // Loop control statements map directly to their C# counterparts.
    public static readonly Parser<string> BreakStatement =
        from breakKw in Parse.String("break").Token()
        select "break;";

    public static readonly Parser<string> ContinueStatement =
        from continueKw in Parse.String("continue").Token()
        select "continue;";

    // Raise (Python-style):
    //   raise "message"          -> throw new System.Exception("message");
    //   raise SomeException(...) -> throw new SomeException(...);
    //   raise                    -> throw;
    public static readonly Parser<string> RaiseStatement =
        from raiseKw in Parse.String("raise").Token()
        from value in Parse.CharExcept("\n\r").Many().Text()
        select BuildRaiseStatement(value.Trim());

    private static string BuildRaiseStatement(string value)
    {
        if (value.Length == 0)
            return "throw;";

        if (value.StartsWith("new ", StringComparison.Ordinal))
            return $"throw {value};";

        if (Regex.IsMatch(
                value,
                @"^[A-Za-z_][A-Za-z0-9_.]*\s*\("))
        {
            return $"throw new {value};";
        }

        return $"throw new System.Exception({value});";
    }

    // Class / interface declarations
    //
    // Supports: class Dog
    //           class Dog : Animal, IAnimal
    //           interface IAnimal
    //           interface IAnimal : IBaseAnimal, IDisposable
    public static readonly Parser<string> ClassDecl =
        from cls in Parse.String("class").Token()
        from name in Identifier
        from inheritance in (
            from colon in Parse.Char(':').Token()
            from bases in Identifier.DelimitedBy(Parse.Char(',').Token())
            select bases.ToList()
        ).Optional()
        select inheritance.IsDefined
            ? $"class {name} : {string.Join(", ", inheritance.Get())} {{"
            : $"class {name} {{";

    public static readonly Parser<string> InterfaceDecl =
        from interfaceKw in Parse.String("interface").Token()
        from name in Identifier
        from inheritance in (
            from colon in Parse.Char(':').Token()
            from bases in Identifier.DelimitedBy(Parse.Char(',').Token())
            select bases.ToList()
        ).Optional()
        select inheritance.IsDefined
            ? $"interface {name} : {string.Join(", ", inheritance.Get())} {{"
            : $"interface {name} {{";

    // Interface members are declarations, not implementations.
    // Example: def speak(name: str) -> str
    // becomes:  string speak(string name);
    public static readonly Parser<string> InterfaceMethodDecl =
        from access in
            Parse.String("public")
                .Or(Parse.String("private"))
                .Or(Parse.String("protected"))
                .Text()
                .Token()
                .Optional()
        from asyncKw in Parse.String("async").Text().Token().Optional()
        from defKw in Parse.String("def").Token()
        from name in Identifier
        from openP in Parse.Char('(').Token()
        from args in (
            from param in Identifier
            from type in (
                from colon in Parse.Char(':').Token()
                from t in TypeName
                select t
            ).Optional()
            select type.IsDefined
                ? $"{MapTypeName(type.Get())} {param}"
                : $"dynamic {param}"
        ).DelimitedBy(Parse.Char(',').Token()).Optional()
        from closeP in Parse.Char(')').Token()
        from returnType in (
            from arrow in Parse.String("->").Token()
            from t in TypeName
            select t
        ).Optional()
        let declaredType = returnType.IsDefined
            ? (returnType.Get() == "None"
                ? "void"
                : MapTypeName(returnType.Get()))
            : "void"
        let methodType = asyncKw.IsDefined
            ? WrapAsyncReturnType(declaredType)
            : declaredType
        select $"{(access.IsDefined ? access.Get() + " " : "")}" +
               $"{methodType} " +
               $"{name}({string.Join(", ", args.GetOrElse(new List<string>()))});";

    // Go - fire and forget
    public static readonly Parser<string> GoStatement =
        from goKw in Parse.String("go").Token()
        from call in Parse.CharExcept("\n\r").AtLeastOnce().Text()
        select $"Task.Run(() => {call.Trim().TrimEnd(';')});";

    // Await Go - wait for completion
    public static readonly Parser<string> AwaitGoStatement =
        from awaitKw in Parse.String("await").Token()
        from goKw in Parse.String("go").Token()
        from call in Parse.CharExcept("\n\r").AtLeastOnce().Text()
        // `await go` keeps its blocking behavior for synchronous callers.
        // Use `await async_function()` inside `async def` for real awaiting.
        select $"Task.Run(() => {call.Trim().TrimEnd(';')}).GetAwaiter().GetResult();";

    // General await statement inside an async function / top-level script.
    public static readonly Parser<string> AwaitStatement =
        from awaitKw in Parse.String("await").Token()
        from expression in Parse.CharExcept("\n\r").AtLeastOnce().Text()
        select $"await {expression.Trim().TrimEnd(';')};";


    // Attribute line: [Serializable], [JsonRpcMethod(Methods.InitializeName)]
    // Kept as a pass-through C# attribute.
    public static readonly Parser<string> AttributeLine =
        from open in Parse.Char('[').Token()
        from body in Parse.CharExcept("]\n\r").Many().Text()
        from close in Parse.Char(']').Token()
        select $"[{body.Trim()}]";

    // Line
    public static readonly Parser<string> Line =
        AttributeLine
            .Or(UsingStatement)
            .Or(ImportStatement)
            .Or(ScopeDeclaration)
            .Or(AwaitGoStatement)
            .Or(AwaitStatement)
            .Or(GoStatement)
            .Or(YieldStatement)
            .Or(ReturnStatement)
            .Or(RaiseStatement)
            .Or(PassStatement)
            .Or(BreakStatement)
            .Or(ContinueStatement)
            .Or(WriteCall)
            .Or(PropertyDecl)
            .Or(GetAccessor)
            .Or(SetAccessor)
            .Or(InterfaceDecl)
            .Or(ClassDecl)
            // InterfaceMethodDecl is intentionally not part of the generic
            // Line parser. The Transpiler selects it only while inside an
            // interface; otherwise `def` must use FunctionDecl.
            .Or(DictionaryLiteral)
            .Or(ListLiteral)
            .Or(TupleLiteral)
            .Or(SetLiteral)
            // VariableDecl must come before FieldDeclaration: both can match
            // `name: Type`, but only VariableDecl consumes `= value`.
            .Or(VariableDecl)
            .Or(FieldDeclaration)
            .Or(FunctionDecl)
            .Or(IfStatement)
            .Or(ElifStatement)
            .Or(ElseStatement)
            .Or(TryStatement)
            .Or(CloseAndFinally)
            .Or(CloseAndCatch)
            .Or(CatchStatement)
            .Or(FinallyStatement)
            .Or(CStyleForLoop)
            .Or(ForLoop)
            .Or(WhileLoop)
            .Or(Increment)
            .Or(CloseBrace);

    // Program
    public static readonly Parser<string> Program = 
        Line.DelimitedBy(Parse.LineEnd).Select(lines => string.Join("\n", lines));
}
