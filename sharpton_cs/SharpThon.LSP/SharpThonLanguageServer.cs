using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.LanguageServer.Protocol;
using Sharpton.Core;
using Sprache;
using StreamJsonRpc;
using LspPosition = Microsoft.VisualStudio.LanguageServer.Protocol.Position;
using LspRange = Microsoft.VisualStudio.LanguageServer.Protocol.Range;

namespace SharpThon.LSP;

public sealed class SharpThonLanguageServer
{
    private readonly ConcurrentDictionary<Uri, string> documents = new();
    private JsonRpc? rpc;

    internal void Attach(JsonRpc jsonRpc) => rpc = jsonRpc;

    [JsonRpcMethod(Methods.InitializeName)]
    public Task<InitializeResult> InitializeAsync(InitializeParams parameters)
    {
        var result = new InitializeResult
        {
            Capabilities = new ServerCapabilities
            {
                TextDocumentSync = new TextDocumentSyncOptions
                {
                    OpenClose = true,
                    Change = TextDocumentSyncKind.Full
                },
                HoverProvider = true,
                CompletionProvider = new CompletionOptions()
            }
        };

        return Task.FromResult(result);
    }

    [JsonRpcMethod(Methods.InitializedName)]
    public Task InitializedAsync() => Task.CompletedTask;

    [JsonRpcMethod(Methods.TextDocumentCompletionName)]
    public Task<CompletionList> TextDocumentCompletionAsync(
        CompletionParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(new CompletionList
            {
                IsIncomplete = false,
                Items = Array.Empty<CompletionItem>()
            });

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var position = parameters.Position;
        if (position.Line < 0 || position.Line >= lines.Length)
            return Task.FromResult(new CompletionList
            {
                IsIncomplete = false,
                Items = Array.Empty<CompletionItem>()
            });

        var line = lines[position.Line];
        var cursor = Math.Clamp(position.Character, 0, line.Length);
        var prefixStart = cursor;
        while (prefixStart > 0 && IsIdentifierCharacter(line[prefixStart - 1]))
            prefixStart--;
        var prefix = line[prefixStart..cursor];

        return Task.FromResult(new CompletionList
        {
            IsIncomplete = false,
            Items = GetCompletions(text, prefix)
        });
    }

    [JsonRpcMethod(Methods.TextDocumentHoverName)]
    public Task<Hover?> TextDocumentHoverAsync(TextDocumentPositionParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text) ||
            !TryGetWord(text, parameters.Position, out var word, out var range))
            return Task.FromResult<Hover?>(null);

        var description = Describe(word, text);
        if (description is null)
            return Task.FromResult<Hover?>(null);

        return Task.FromResult<Hover?>(new Hover
        {
            Contents = new MarkupContent
            {
                Kind = MarkupKind.Markdown,
                Value = description
            },
            Range = range
        });
    }

    // This public analysis endpoint is also used by didOpen/didChange to
    // publish diagnostics to VS Code's Problems panel.
    public Task<Diagnostic[]> TextDocumentDiagnosticsAsync(
        TextDocumentIdentifier textDocument)
    {
        if (!TryGetText(textDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<Diagnostic>());

        var sourceFile = textDocument.Uri.IsFile
            ? textDocument.Uri.LocalPath
            : null;
        return Task.FromResult(Analyze(text, sourceFile));
    }

    [JsonRpcMethod(Methods.TextDocumentDidOpenName)]
    public async Task DidOpenAsync(DidOpenTextDocumentParams parameters)
    {
        documents[parameters.TextDocument.Uri] = parameters.TextDocument.Text;
        await PublishDiagnosticsAsync(parameters.TextDocument.Uri);
    }

    [JsonRpcMethod(Methods.TextDocumentDidChangeName)]
    public async Task DidChangeAsync(DidChangeTextDocumentParams parameters)
    {
        var change = parameters.ContentChanges.LastOrDefault();
        if (change is null)
            return;

        documents[parameters.TextDocument.Uri] = change.Text;
        await PublishDiagnosticsAsync(parameters.TextDocument.Uri);
    }

    [JsonRpcMethod(Methods.TextDocumentDidCloseName)]
    public async Task DidCloseAsync(DidCloseTextDocumentParams parameters)
    {
        documents.TryRemove(parameters.TextDocument.Uri, out _);
        if (rpc is not null)
        {
            await rpc.NotifyWithParameterObjectAsync(
                Methods.TextDocumentPublishDiagnosticsName,
                new PublishDiagnosticParams
                {
                    Uri = parameters.TextDocument.Uri,
                    Diagnostics = Array.Empty<Diagnostic>()
                });
        }
    }

    [JsonRpcMethod(Methods.ShutdownName)]
    public Task<object?> ShutdownAsync() => Task.FromResult<object?>(null);

    [JsonRpcMethod(Methods.ExitName)]
    public void Exit() { }

    private async Task PublishDiagnosticsAsync(Uri uri)
    {
        if (rpc is null)
            return;

        var diagnostics = await TextDocumentDiagnosticsAsync(
            new TextDocumentIdentifier { Uri = uri });

        await rpc.NotifyWithParameterObjectAsync(
            Methods.TextDocumentPublishDiagnosticsName,
            new PublishDiagnosticParams
            {
                Uri = uri,
                Diagnostics = diagnostics
            });
    }

    private bool TryGetText(Uri uri, out string text)
    {
        if (documents.TryGetValue(uri, out text!))
            return true;

        if (uri.IsFile && File.Exists(uri.LocalPath))
        {
            text = File.ReadAllText(uri.LocalPath);
            return true;
        }

        text = string.Empty;
        return false;
    }

    private static Diagnostic[] Analyze(string text, string? sourceFile)
    {
        var diagnostics = new List<Diagnostic>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var transpiler = new Transpiler();

        // Transpiler exercises source preparation, parser integration, type
        // inference and symbol handling without writing generated files.
        try
        {
            if (sourceFile is not null)
                transpiler.ValidateImports(text, sourceFile);

            transpiler.TranspileWithMapping(text);
        }
        catch (SharpThonImportException exception)
        {
            diagnostics.Add(CreateImportDiagnostic(
                lines,
                exception.LineNumber - 1,
                exception.ImportName,
                exception.Message));
            return diagnostics.ToArray();
        }
        catch (SharpThonCircularImportException exception)
        {
            diagnostics.Add(CreateImportDiagnostic(
                lines,
                exception.LineNumber - 1,
                exception.Cycle.LastOrDefault(),
                $"Circular import detected: {string.Join(" -> ", exception.Cycle)}"));
            return diagnostics.ToArray();
        }
        catch (SharpThonLibraryException exception)
        {
            diagnostics.Add(CreateImportDiagnostic(
                lines,
                exception.LineNumber - 1,
                exception.LibraryName,
                exception.Message));
            return diagnostics.ToArray();
        }
        catch (Exception exception)
        {
            diagnostics.Add(CreateDiagnostic(0, 0, exception.Message));
            return diagnostics.ToArray();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var uncommented = StripComment(lines[i]);
            var code = uncommented.Trim();
            if (code.Length == 0 || code == "{" || code.StartsWith("import "))
                continue;

            // Python-style suites are normalized by the transpiler before
            // parsing, so their original colon-terminated headers are valid.
            if (IsPythonicBlockHeader(code))
                continue;

            try
            {
                SharpThonParser.Line.End().Parse(code);
            }
            catch (ParseException)
            {
                var leadingWhitespace = uncommented.Length -
                    uncommented.TrimStart().Length;
                diagnostics.Add(CreateDiagnostic(
                    i,
                    leadingWhitespace,
                    "SyntaxError: invalid syntax"));
            }
        }

        return diagnostics.ToArray();
    }

    private static bool IsPythonicBlockHeader(string code)
    {
        if (!code.EndsWith(':'))
            return false;

        return Regex.IsMatch(code, @"^(?:if|elif|while)\s+.+:$") ||
               Regex.IsMatch(code, @"^(?:else|try|finally):$") ||
               Regex.IsMatch(code, @"^(?:async\s+)?for\s+\w+\s+in\s+.+:$") ||
               Regex.IsMatch(
                   code,
                   @"^(?:(?:public|private|protected|static|async)\s+)*" +
                   @"def\s+[A-Za-z_]\w*\s*\([^)]*\)(?:\s*->\s*.+)?:$"
               ) ||
               Regex.IsMatch(
                   code,
                   @"^(?:(?:public|private|protected|static)\s+)*" +
                   @"(?:class|interface)\s+[A-Za-z_]\w*(?:\s*\([^)]*\))?:$"
               ) ||
               Regex.IsMatch(code, @"^(?:except|catch)(?:\s+.+)?:$") ||
               Regex.IsMatch(code, @"^async\s+with\s+await\s+.+\s+as\s+\w+:$");
    }

    private static Diagnostic CreateDiagnostic(int line, int character, string message) =>
        new()
        {
            Range = new LspRange
            {
                Start = new LspPosition { Line = line, Character = character },
                End = new LspPosition { Line = line, Character = character + 1 }
            },
            Severity = DiagnosticSeverity.Error,
            Source = "SharpThon",
            Message = message
        };

    private static Diagnostic CreateImportDiagnostic(
        IReadOnlyList<string> lines,
        int line,
        string? importName,
        string message)
    {
        var safeLine = Math.Clamp(line, 0, Math.Max(0, lines.Count - 1));
        var sourceLine = lines.Count == 0 ? "" : lines[safeLine];
        var column = 0;

        if (!string.IsNullOrWhiteSpace(importName))
        {
            var candidates = new[]
            {
                importName,
                Path.GetFileNameWithoutExtension(importName),
                Path.GetFileName(importName)
            };

            foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(candidate))
                    continue;

                column = sourceLine.IndexOf(candidate, StringComparison.Ordinal);
                if (column >= 0)
                    break;
            }
        }

        if (column < 0)
        {
            var keyword = Regex.Match(sourceLine, @"\b(?:import|from|require)\b");
            column = keyword.Success ? keyword.Index : 0;
        }

        return CreateDiagnostic(safeLine, column, message);
    }

    private static string? Describe(string word, string source)
    {
        var builtIns = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["def"] = "`def name(args) -> Type`\n\nDeclares a SharpThon function.",
            ["Write"] = "`Write(value)`\n\nWrites a value followed by a newline.",
            ["go"] = "`go expression`\n\nRuns an expression asynchronously.",
            ["await"] = "`await go expression`\n\nRuns and awaits an asynchronous expression.",
            ["import"] = "`import module`\n\nImports a sibling `.spy` module.",
            ["Any"] = "`Any` maps to C# `object`.",
            ["str"] = "`str` maps to C# `string`."
        };

        if (builtIns.TryGetValue(word, out var description))
            return description;

        var declaration = Regex.Match(
            source,
            $@"(?m)^\s*(?:def\s+)?{Regex.Escape(word)}\s*(?:\(([^)]*)\))?\s*(?:->\s*([A-Za-z_]\w*))?");

        return declaration.Success
            ? $"```sharpthon\n{declaration.Value.Trim()}\n```"
            : null;
    }

    private static CompletionItem[] GetCompletions(string source, string prefix)
    {
        var completions = new Dictionary<string, CompletionItem>(
            StringComparer.Ordinal);

        foreach (var keyword in new[]
                 {
                     "async", "await", "break", "class", "continue", "def",
                     "elif", "else", "except", "finally", "for", "from",
                     "if", "import", "in", "interface", "pass", "require",
                     "return", "try", "while", "yield"
                 })
        {
            completions.TryAdd(keyword, new CompletionItem
            {
                Label = keyword,
                Kind = CompletionItemKind.Keyword,
                Detail = "SharpThon keyword"
            });
        }

        foreach (var function in new[]
                 {
                     "Write", "len", "range", "str", "int", "float", "bool",
                     "type", "list", "dict", "tuple", "enumerate", "zip",
                     "sorted", "reversed", "min", "max", "sum", "abs"
                 })
        {
            completions.TryAdd(function, new CompletionItem
            {
                Label = function,
                Kind = CompletionItemKind.Function,
                Detail = "SharpThon built-in"
            });
        }

        foreach (var type in new[]
                 {
                     "Any", "bool", "dict", "dynamic", "float", "int", "list",
                     "long", "None", "object", "str", "string", "tuple", "void"
                 })
        {
            completions.TryAdd(type, new CompletionItem
            {
                Label = type,
                Kind = CompletionItemKind.Class,
                Detail = "SharpThon type"
            });
        }

        foreach (Match declaration in Regex.Matches(
                     source,
                     @"(?m)^\s*(?:(?:async|public|private|static)\s+)*(?:def|class|interface)\s+(?<name>[A-Za-z_]\w*)"))
        {
            var name = declaration.Groups["name"].Value;
            var kind = declaration.Value.Contains("class", StringComparison.Ordinal)
                ? CompletionItemKind.Class
                : declaration.Value.Contains("interface", StringComparison.Ordinal)
                    ? CompletionItemKind.Interface
                    : CompletionItemKind.Function;
            completions.TryAdd(name, new CompletionItem
            {
                Label = name,
                Kind = kind,
                Detail = $"Declared in this file ({kind.ToString().ToLowerInvariant()})"
            });
        }

        return completions.Values
            .Where(item => item.Label.StartsWith(
                prefix,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryGetWord(
        string text,
        LspPosition position,
        out string word,
        out LspRange range)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (position.Line < 0 || position.Line >= lines.Length)
        {
            word = string.Empty;
            range = new LspRange();
            return false;
        }

        var line = lines[position.Line];
        var cursor = Math.Clamp(position.Character, 0, line.Length);
        var start = cursor;
        var end = cursor;
        while (start > 0 && IsIdentifierCharacter(line[start - 1])) start--;
        while (end < line.Length && IsIdentifierCharacter(line[end])) end++;

        word = line[start..end];
        range = new LspRange
        {
            Start = new LspPosition { Line = position.Line, Character = start },
            End = new LspPosition { Line = position.Line, Character = end }
        };
        return word.Length > 0;
    }

    private static bool IsIdentifierCharacter(char value) =>
        char.IsLetterOrDigit(value) || value == '_';

    private static string StripComment(string line)
    {
        var inString = false;
        var escaped = false;
        var quote = '\0';

        for (var i = 0; i < line.Length; i++)
        {
            var value = line[i];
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
                (value == '/' && i + 1 < line.Length && line[i + 1] == '/'))
                return line[..i];
        }

        return line;
    }
}
