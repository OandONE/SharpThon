using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerWorkspaceSymbolTests
{
    [Fact]
    public async Task WorkspaceSymbols_SearchesAcrossOpenDocuments()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var firstPath = Path.Combine(directory, "first.spy");
            var secondPath = Path.Combine(directory, "second.spy");
            File.WriteAllText(firstPath, "def calculate(value: int) -> int:\n    return value\n");
            File.WriteAllText(secondPath, "class Calculator:\n    pass\n");

            var server = new SharpThonLanguageServer();
            await server.DidOpenAsync(new DidOpenTextDocumentParams
            {
                TextDocument = new TextDocumentItem
                {
                    Uri = new Uri(firstPath),
                    LanguageId = "sharpthon",
                    Version = 1,
                    Text = File.ReadAllText(firstPath)
                }
            });
            await server.DidOpenAsync(new DidOpenTextDocumentParams
            {
                TextDocument = new TextDocumentItem
                {
                    Uri = new Uri(secondPath),
                    LanguageId = "sharpthon",
                    Version = 1,
                    Text = File.ReadAllText(secondPath)
                }
            });

            var symbols = await server.WorkspaceSymbolAsync(
                new WorkspaceSymbolParams { Query = "calculate" });

            var symbol = Assert.Single(symbols);
            Assert.Equal("calculate", symbol.Name);
            Assert.Equal(new Uri(firstPath), symbol.Location.Uri);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task WorkspaceSymbols_EmptyQueryReturnsAllOpenDocumentSymbols()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "def first() -> None:\n    return None\n" +
                         "def second() -> None:\n    return None\n";
            File.WriteAllText(path, source);

            var server = new SharpThonLanguageServer();
            await server.DidOpenAsync(new DidOpenTextDocumentParams
            {
                TextDocument = new TextDocumentItem
                {
                    Uri = new Uri(path),
                    LanguageId = "sharpthon",
                    Version = 1,
                    Text = source
                }
            });

            var symbols = await server.WorkspaceSymbolAsync(new WorkspaceSymbolParams());
            Assert.Equal(2, symbols.Length);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }
}
