using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerCompletionTests
{
    [Fact]
    public async Task Initialize_AdvertisesCompletionSupport()
    {
        var server = new SharpThonLanguageServer();

        var result = await server.InitializeAsync(new InitializeParams());

        Assert.NotNull(result.Capabilities.CompletionProvider);
    }

    [Fact]
    public async Task Completion_IncludesMatchingKeywordsAndBuiltIns()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(sourceFile, "ra");

            var server = new SharpThonLanguageServer();
            var result = await server.TextDocumentCompletionAsync(
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier
                    {
                        Uri = new Uri(sourceFile)
                    },
                    Position = new Position { Line = 0, Character = 2 }
                });

            Assert.Contains(result.Items, item => item.Label == "range");
            Assert.DoesNotContain(result.Items, item => item.Label == "return");
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Completion_IncludesDeclarationsFromCurrentFile()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "def calculate_total(value: int) -> int:\n" +
                "    return value\n" +
                "cal\n");

            var server = new SharpThonLanguageServer();
            var result = await server.TextDocumentCompletionAsync(
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier
                    {
                        Uri = new Uri(sourceFile)
                    },
                    Position = new Position { Line = 2, Character = 3 }
                });

            var item = Assert.Single(
                result.Items,
                item => item.Label == "calculate_total");
            Assert.Equal(CompletionItemKind.Function, item.Kind);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }
}
