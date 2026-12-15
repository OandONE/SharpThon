using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerDiagnosticsTests
{
    [Fact]
    public async Task MissingModule_IsReportedOnItsSourceLine()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "value = 1\n" +
                "import missing_module\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal(1, diagnostic.Range.Start.Line);
            Assert.Equal(7, diagnostic.Range.Start.Character);
            Assert.Contains("missing_module", diagnostic.Message);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task UnsupportedRequiredLibrary_IsReportedOnItsName()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(sourceFile, "require unknown_library\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal(0, diagnostic.Range.Start.Line);
            Assert.Equal(8, diagnostic.Range.Start.Character);
            Assert.Contains("unknown_library", diagnostic.Message);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task PythonStyleBlockHeaders_AreNotReportedAsSyntaxErrors()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "if value > 0:\n" +
                "    Write(\"positive\")\n" +
                "else:\n" +
                "    Write(\"other\")\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.Empty(diagnostics);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task InvalidSyntax_ReportsParserColumnAndReadableMessage()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(sourceFile, "    if (value > ) {\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal(0, diagnostic.Range.Start.Line);
            Assert.Equal(4, diagnostic.Range.Start.Character);
            Assert.Equal("SyntaxError: invalid syntax", diagnostic.Message);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }


    [Fact]
    public async Task StandaloneFunctionCall_IsNotReportedAsSyntaxError()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "def greet(name: str) -> None:\n" +
                "    Write(name)\n" +
                "greet(\"SharpThon\")\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.DoesNotContain(diagnostics, item =>
                item.Message == "SyntaxError: invalid syntax");
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task AwaitedFunctionCall_IsNotReportedAsSyntaxError()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "async def h(a: int) -> None:\n" +
                "    return None\n" +
                "await h(False)\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.DoesNotContain(diagnostics, item =>
                item.Message == "SyntaxError: invalid syntax");
            Assert.Contains(diagnostics, item => item.Message.Contains("bool", StringComparison.Ordinal));
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommentMarkersInsideStrings_AreNotTreatedAsComments()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "Write(\"https://example.test/a#b\")\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.Empty(diagnostics);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

}
