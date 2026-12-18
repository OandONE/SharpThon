using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerEditorFeatureTests
{
    [Fact]
    public async Task DocumentSymbols_ListsFunctionsAndVariables()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                path,
                "count: int = 1\n" +
                "def calculate(value: int) -> int:\n" +
                "    return value\n");

            var server = new SharpThonLanguageServer();
            var symbols = await server.TextDocumentDocumentSymbolAsync(
                new DocumentSymbolParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) }
                });

            Assert.Contains(symbols, item => item.Name == "count" && item.Kind == SymbolKind.Variable);
            var function = Assert.Single(symbols, item => item.Name == "calculate");
            Assert.Equal(SymbolKind.Function, function.Kind);
            Assert.Contains("value: int", function.Detail);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task SemanticTokens_ReturnsWellFormedRelativeTokenData()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                path,
                "def calculate(value: int) -> int:\n" +
                "    return value\n" +
                "calculate(1)\n");

            var server = new SharpThonLanguageServer();
            var tokens = await server.TextDocumentSemanticTokensAsync(
                new SemanticTokensParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) }
                });

            Assert.NotEmpty(tokens.Data);
            Assert.Equal(0, tokens.Data.Length % 5);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Initialize_AdvertisesSemanticTokensAndDocumentSymbols()
    {
        var server = new SharpThonLanguageServer();
        var result = await server.InitializeAsync(new InitializeParams());

        Assert.NotNull(result.Capabilities.SemanticTokensOptions);
        Assert.True(result.Capabilities.DocumentSymbolProvider.HasValue);
    }
}
