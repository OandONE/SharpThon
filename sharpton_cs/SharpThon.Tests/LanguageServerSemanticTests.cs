using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerSemanticTests
{
    [Fact]
    public async Task Completion_InTypePosition_SuggestsTypesRatherThanKeywords()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "def calculate(value: i)";
            File.WriteAllText(path, source);

            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = source.Length - 1 }
            });

            Assert.Contains(items.Items, item => item.Label == "int");
            Assert.DoesNotContain(items.Items, item => item.Label == "if");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Completion_UsesInferredVariableType()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path, "count = 42\ncou");

            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 1, Character = 3 }
            });

            var item = Assert.Single(items.Items, candidate => candidate.Label == "count");
            Assert.Equal("count: int", item.Detail);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Hover_ShowsFunctionSignatureAndParameterTypes()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "def calculate(value: int, label: str) -> int {\n" +
                "    return value\n" +
                "}\n" +
                "calculate(1, \"total\")\n");

            var server = new SharpThonLanguageServer();
            var hover = await server.TextDocumentHoverAsync(new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 3, Character = 3 }
            });

            Assert.NotNull(hover);
            Assert.Contains("value: int", ((MarkupContent)hover!.Contents).Value);
            Assert.Contains("label: str", ((MarkupContent)hover.Contents).Value);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Definition_ResolvesCallToFunctionDeclaration()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "def calculate(value: int) -> int {\n" +
                "    return value\n" +
                "}\n" +
                "calculate(5)\n");

            var server = new SharpThonLanguageServer();
            var locations = await server.TextDocumentDefinitionAsync(new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 3, Character = 4 }
            });

            var location = Assert.Single(locations);
            Assert.Equal(0, location.Range.Start.Line);
            Assert.Equal(4, location.Range.Start.Character);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task References_FindsDeclarationAndCallSite()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "def calculate(value: int) -> int {\n" +
                "    return value\n" +
                "}\n" +
                "calculate(5)\n");

            var server = new SharpThonLanguageServer();
            var locations = await server.TextDocumentReferencesAsync(new ReferenceParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 5 },
                Context = new ReferenceContext { IncludeDeclaration = true }
            });

            Assert.Equal(2, locations.Length);
            Assert.Contains(locations, item => item.Range.Start.Line == 0);
            Assert.Contains(locations, item => item.Range.Start.Line == 3);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task SignatureHelp_ReportsFunctionSignatureAndActiveArgument()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "def combine(left: int, right: str) -> str {\n" +
                "    return right\n" +
                "}\n" +
                "combine(1, ");

            var server = new SharpThonLanguageServer();
            var signature = await server.TextDocumentSignatureHelpAsync(new SignatureHelpParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 3, Character = 11 }
            });

            Assert.NotNull(signature);
            var activeSignature = Assert.Single(signature!.Signatures);
            Assert.Contains("left: int", activeSignature.Label);
            Assert.Contains("right: str", activeSignature.Label);
            Assert.Equal(1, signature.ActiveParameter);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }
}
