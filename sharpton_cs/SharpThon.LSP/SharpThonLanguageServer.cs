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
                CompletionProvider = new CompletionOptions
                {
                    TriggerCharacters = new[] { ".", " ", ")" }
                },
                CodeActionProvider = new CodeActionOptions
                {
                    CodeActionKinds = new[] { CodeActionKind.QuickFix, CodeActionKind.RefactorRewrite }
                },
                DefinitionProvider = true,
                ReferencesProvider = true,
                DocumentHighlightProvider = true,
                RenameProvider = true,
                DocumentSymbolProvider = true,
                WorkspaceSymbolProvider = true,
                SemanticTokensOptions = new SemanticTokensOptions
                {
                    Full = true,
                    Legend = new SemanticTokensLegend
                    {
                        TokenTypes = SharpThonDocumentAnalysis.SemanticTokenTypes,
                        TokenModifiers = SharpThonDocumentAnalysis.SemanticTokenModifiers
                    }
                },
                SignatureHelpProvider = new SignatureHelpOptions
                {
                    TriggerCharacters = new[] { "(", "," },
                    RetriggerCharacters = new[] { "," }
                }
            }
        };

        return Task.FromResult(result);
    }

    [JsonRpcMethod(Methods.InitializedName)]
    public Task InitializedAsync() => Task.CompletedTask;


    [JsonRpcMethod("workspace/symbol")]
    public Task<SymbolInformation[]> WorkspaceSymbolAsync(WorkspaceSymbolParams parameters)
    {
        var query = parameters.Query ?? string.Empty;
        var symbols = new List<SymbolInformation>();

        foreach (var document in documents)
        {
            var analysis = new SharpThonDocumentAnalysis(document.Value, document.Key);
            foreach (var symbol in analysis.GetDocumentSymbols())
            {
                if (query.Length > 0 &&
                    !symbol.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                symbols.Add(new SymbolInformation
                {
                    Name = symbol.Name,
                    Kind = symbol.Kind,
                    Location = new Location
                    {
                        Uri = document.Key,
                        Range = symbol.SelectionRange
                    }
                });
            }
        }

        return Task.FromResult(symbols
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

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

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(new CompletionList
        {
            IsIncomplete = false,
            Items = analysis.GetCompletions(parameters.Position)
        });
    }

    [JsonRpcMethod("textDocument/codeAction")]
    public Task<CodeAction[]> TextDocumentCodeActionAsync(CodeActionParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<CodeAction>());

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetCodeActions(parameters.Range));
    }

    [JsonRpcMethod(Methods.TextDocumentHoverName)]
    public Task<Hover?> TextDocumentHoverAsync(TextDocumentPositionParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult<Hover?>(null);

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetHover(parameters.Position));
    }

    [JsonRpcMethod(Methods.TextDocumentDocumentSymbolName)]
    public Task<DocumentSymbol[]> TextDocumentDocumentSymbolAsync(DocumentSymbolParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<DocumentSymbol>());

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetDocumentSymbols());
    }

    [JsonRpcMethod("textDocument/semanticTokens/full")]
    public Task<SemanticTokens> TextDocumentSemanticTokensAsync(SemanticTokensParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(new SemanticTokens { Data = Array.Empty<int>() });

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(new SemanticTokens
        {
            Data = analysis.GetSemanticTokenData()
        });
    }

    [JsonRpcMethod("textDocument/documentHighlight")]
    public Task<DocumentHighlight[]> TextDocumentDocumentHighlightAsync(
        DocumentHighlightParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<DocumentHighlight>());

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetDocumentHighlights(parameters.Position));
    }

    [JsonRpcMethod("textDocument/rename")]
    public Task<WorkspaceEdit?> TextDocumentRenameAsync(RenameParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult<WorkspaceEdit?>(null);

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetRenameEdit(parameters.Position, parameters.NewName));
    }

    [JsonRpcMethod(Methods.TextDocumentDefinitionName)]
    public Task<Location[]> TextDocumentDefinitionAsync(TextDocumentPositionParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<Location>());

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        var definition = analysis.GetDefinition(parameters.Position);
        return Task.FromResult(definition is null ? Array.Empty<Location>() : new[] { definition });
    }

    [JsonRpcMethod(Methods.TextDocumentReferencesName)]
    public Task<Location[]> TextDocumentReferencesAsync(ReferenceParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult(Array.Empty<Location>());

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetReferences(
            parameters.Position,
            parameters.Context?.IncludeDeclaration ?? true));
    }

    [JsonRpcMethod(Methods.TextDocumentSignatureHelpName)]
    public Task<SignatureHelp?> TextDocumentSignatureHelpAsync(SignatureHelpParams parameters)
    {
        if (!TryGetText(parameters.TextDocument.Uri, out var text))
            return Task.FromResult<SignatureHelp?>(null);

        var analysis = new SharpThonDocumentAnalysis(text, parameters.TextDocument.Uri);
        return Task.FromResult(analysis.GetSignatureHelp(parameters.Position));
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
        return Task.FromResult(Analyze(text, sourceFile, textDocument.Uri));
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

    private static string RemoveIncompleteDirectives(string source)
    {
        var lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new string[lines.Length];
        var validRequire = new Regex(
            @"^require\s+[A-Za-z_]\w*(?:\s+as\s+[A-Za-z_]\w*)?(?:\s*,\s*[A-Za-z_]\w*(?:\s+as\s+[A-Za-z_]\w*)?)*$",
            RegexOptions.CultureInvariant);
        var validUsing = new Regex(
            @"^(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*|[A-Za-z_]\w*\s*=\s*[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*;?$",
            RegexOptions.CultureInvariant);

        for (var index = 0; index < lines.Length; index++)
        {
            var code = StripComment(lines[index]).Trim();
            var incompleteRequire =
                Regex.IsMatch(code, @"^require(?:\s|$)") && !validRequire.IsMatch(code);
            var incompleteUsing =
                Regex.IsMatch(code, @"^(?:global\s+)?using(?:\s|$)") && !validUsing.IsMatch(code);

            result[index] = incompleteRequire || incompleteUsing
                ? string.Empty
                : lines[index];
        }

        return string.Join("\n", result);
    }

    private static Diagnostic[] Analyze(string text, string? sourceFile, Uri documentUri)
    {
        var diagnostics = new List<Diagnostic>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var docstringLines = SharpThonDocstringScanner.FindDocstringLineNumbers(text);
        var multilineFunctionHeaderLines = FindMultilineFunctionHeaderLines(lines);
        var transpiler = new Transpiler();

        // An incomplete require directive is a normal editor state while the
        // user is typing a comma-separated list or an alias. Keep the original
        // source for diagnostics, but omit unfinished directives from the
        // temporary transpilation input.
        var validationText = RemoveIncompleteDirectives(text);

        // Transpiler exercises source preparation, parser integration, type
        // inference and symbol handling without writing generated files.
        try
        {
            if (sourceFile is not null)
                transpiler.ValidateImports(validationText, sourceFile);

            transpiler.TranspileWithMapping(validationText);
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
            if (docstringLines.Contains(i) || multilineFunctionHeaderLines.Contains(i))
                continue;

            var uncommented = StripComment(lines[i]);
            var code = uncommented.Trim();
            if (code.Length == 0 || code == "{" ||
                code.StartsWith("import ", StringComparison.Ordinal) ||
                code.StartsWith("from ", StringComparison.Ordinal) ||
                Regex.IsMatch(code, @"^(?:global\s+)?using(?:\s|$)") ||
                Regex.IsMatch(code, @"^require(?:\s|$)"))
                continue;

            if (IsMemberAssignmentStatement(code))
                continue;

            // Python-style suites are normalized by the transpiler before
            // parsing, so their original colon-terminated headers are valid.
            if (IsPythonicBlockHeader(code))
                continue;

            // A standalone function/method/constructor call is a valid
            // expression statement even though Parser.Line is statement-oriented.
            if (IsCallExpressionStatement(code))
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

        // Avoid cascading semantic errors on lines that already contain a
        // syntax error. The parser diagnostic is the actionable issue there.
        var syntaxErrorLines = diagnostics
            .Where(item => item.Message == "SyntaxError: invalid syntax")
            .Select(item => item.Range.Start.Line)
            .ToHashSet();

        diagnostics.AddRange(
            new SharpThonTypeChecker(text, documentUri)
                .Analyze()
                .Where(item => !syntaxErrorLines.Contains(item.Range.Start.Line)));

        diagnostics.AddRange(FindEmptyPythonicSuites(lines));
        return diagnostics.ToArray();
    }



    private static HashSet<int> FindMultilineFunctionHeaderLines(IReadOnlyList<string> lines)
    {
        var result = new HashSet<int>();

        for (var index = 0; index < lines.Count; index++)
        {
            var first = StripComment(lines[index]).Trim();
            if (!Regex.IsMatch(
                    first,
                    @"^(?:(?:public|private|protected|static|async)\s+)*def\s+[A-Za-z_]\w*\s*\("))
                continue;

            var depth = CountParenthesisDelta(lines[index]);
            if (depth <= 0)
                continue;

            var end = index;
            result.Add(index);
            while (depth > 0 && end + 1 < lines.Count)
            {
                end++;
                depth += CountParenthesisDelta(lines[end]);
                result.Add(end);
            }

            if (depth == 0)
                index = end;
            else
            {
                for (var line = index; line <= end; line++)
                    result.Remove(line);
            }
        }

        return result;
    }

    private static int CountParenthesisDelta(string line)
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

    private static bool IsCallExpressionStatement(string code)
    {
        var candidate = code.Trim().TrimEnd(';').Trim();
        if (candidate.StartsWith("await ", StringComparison.Ordinal))
            candidate = candidate[6..].TrimStart();

        var prefix = Regex.Match(
            candidate,
            @"^(?:[A-Za-z_]\w*\s*\.\s*)*[A-Za-z_]\w*\s*\(");

        if (!prefix.Success)
            return false;

        var opening = candidate.IndexOf('(', prefix.Index);
        var depth = 0;
        var quote = '\0';
        var escaped = false;

        for (var index = opening; index < candidate.Length; index++)
        {
            var current = candidate[index];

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

            if (current == '(')
                depth++;
            else if (current == ')')
            {
                depth--;
                if (depth == 0)
                    return candidate[(index + 1)..].Trim().Length == 0;
                if (depth < 0)
                    return false;
            }
        }

        return false;
    }

    private static bool IsMemberAssignmentStatement(string code) =>
        Regex.IsMatch(
            code,
            @"^(?:self|this|[A-Za-z_]\w*)(?:\s*(?:\.\s*[A-Za-z_]\w*|\[[^\]\r\n]+\]))+\s*(?:=|\+=|-=|\*=|/=|%=)\s*.+$");

    private static IEnumerable<Diagnostic> FindEmptyPythonicSuites(IReadOnlyList<string> lines)
    {
        var diagnostics = new List<Diagnostic>();
        for (var index = 0; index < lines.Count; index++)
        {
            var code = StripComment(lines[index]).TrimEnd();
            if (!IsPythonicBlockHeader(code))
                continue;

            var indent = lines[index].Length - lines[index].TrimStart().Length;
            var hasBody = false;
            for (var next = index + 1; next < lines.Count; next++)
            {
                var nextCode = StripComment(lines[next]).Trim();
                if (nextCode.Length == 0)
                    continue;

                var nextIndent = lines[next].Length - lines[next].TrimStart().Length;
                hasBody = nextIndent > indent;
                break;
            }

            if (!hasBody)
            {
                var colon = code.LastIndexOf(':');
                diagnostics.Add(CreateDiagnostic(
                    index, Math.Max(0, colon),
                    "IndentationError: expected an indented block after this statement."));
            }
        }

        return diagnostics;
    }

    private static bool IsPythonicBlockHeader(string code)
    {
        if (!code.EndsWith(':'))
            return false;

        return Regex.IsMatch(code, @"^for\s*\(\s*[A-Za-z_]\w*\s*=\s*[^,;]+[,;].+[,;].+\)\s*:$") ||
               Regex.IsMatch(code, @"^(?:if|elif|while)\s+.+:$") ||
               Regex.IsMatch(code, @"^(?:else|try|finally):$") ||
               Regex.IsMatch(code, @"^(?:async\s+)?for\s+\w+\s+in\s+.+:$") ||
               Regex.IsMatch(
                   code,
                   @"^(?:(?:public|private|protected|static|async)\s+)*" +
                   @"def\s+[A-Za-z_]\w*\s*\([^)]*\)\s*(?:->\s*.+?)?\s*:$"
               ) ||
               Regex.IsMatch(
                   code,
                   @"^(?:(?:public|private|protected|static)\s+)*" +
                   @"(?:class|interface)\s+[A-Za-z_]\w*(?:\s*\([^)]*\))?\s*:$"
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
