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

    [Fact]
    public async Task Completion_ImportContextOnlySuggestsLocalModules()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "helper.spy"), "value = 1\n");
            var path = Path.Combine(directory, "main.spy");
            var source = "import ";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = source.Length }
            });
            Assert.Contains(items.Items, item => item.Label == "helper");
            Assert.DoesNotContain(items.Items, item => item.Label == "if" || item.Label == "for");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Completion_RequireContextSuggestsOnlySupportedLibraries()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "require ";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = source.Length }
            });
            Assert.Contains(items.Items, item => item.Label == "os");
            Assert.DoesNotContain(items.Items, item => item.Label == "if" || item.Label == "for");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Completion_SuggestsReturnTypeAnnotationForFunctionCallAssignment()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "def get_number() -> int:\n    return 3\nresult = get_number()";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 2, Character = "result = get_number()".Length }
            });

            var item = Assert.Single(items.Items, candidate =>
                candidate.Label == "Add type annotation: result: int");
            Assert.NotNull(item.TextEdit);
            Assert.Equal("result: int = get_number()", item.TextEdit.NewText);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Hover_IncludesFunctionDocstring()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "def get_number() -> int:\n" +
                "    \"\"\"Returns a sample number.\"\"\"\n" +
                "    return 3\n");

            var server = new SharpThonLanguageServer();
            var hover = await server.TextDocumentHoverAsync(new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 5 }
            });

            Assert.NotNull(hover);
            var wrappedContents = hover!.Contents;
            var innerContents = wrappedContents.GetType().GetProperty("Value")?.GetValue(wrappedContents) ?? wrappedContents;
            var hoverText = innerContents.GetType().GetProperty("Value")?.GetValue(innerContents)?.ToString()
                ?? innerContents.ToString()
                ?? string.Empty;
            Assert.Contains("Returns a sample number.", hoverText);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }


    [Fact]
    public async Task Completion_RequireLibraryMemberSuggestsOsMembers()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "require os\nos.";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 1, Character = 3 }
            });

            Assert.Contains(items.Items, item => item.Label == "getcwd");
            Assert.Contains(items.Items, item => item.Label == "listdir");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Completion_UsingSystemSuggestsSubNamespaces()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "using System.";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = source.Length }
            });

            Assert.Contains(items.Items, item => item.Label == "IO");
            Assert.Contains(items.Items, item => item.Label == "Text");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }


    [Fact]
    public async Task Completion_RequireNestedLibraryMemberSuggestsPathApi()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            var source = "require os\nos.path.";
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            var items = await server.TextDocumentCompletionAsync(new CompletionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 1, Character = 8 }
            });

            Assert.Contains(items.Items, item => item.Label == "exists");
            Assert.Contains(items.Items, item => item.Label == "join");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }



    [Fact]
    public async Task Hover_IncludesClassDocstring()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path,
                "class User:\n" +
                "    \"\"\"Represents a user type.\"\"\"\n" +
                "    pass\n");

            var server = new SharpThonLanguageServer();
            var hover = await server.TextDocumentHoverAsync(new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 6 }
            });

            Assert.NotNull(hover);
            var wrappedContents = hover!.Contents;
            var innerContents = wrappedContents.GetType().GetProperty("Value")?.GetValue(wrappedContents) ?? wrappedContents;
            var hoverText = innerContents.GetType().GetProperty("Value")?.GetValue(innerContents)?.ToString()
                ?? innerContents.ToString()
                ?? string.Empty;
            Assert.Contains("Represents a user type.", hoverText);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Hover_IncludesImportedModuleDocstring()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "\"\"\"Helper module docs.\"\"\"\nvalue = 1\n");

            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path, "import helper\n");

            var server = new SharpThonLanguageServer();
            var hover = await server.TextDocumentHoverAsync(new TextDocumentPositionParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 8 }
            });

            Assert.NotNull(hover);
            var wrappedContents = hover!.Contents;
            var innerContents = wrappedContents.GetType().GetProperty("Value")?.GetValue(wrappedContents) ?? wrappedContents;
            var hoverText = innerContents.GetType().GetProperty("Value")?.GetValue(innerContents)?.ToString()
                ?? innerContents.ToString()
                ?? string.Empty;
            Assert.Contains("Helper module docs.", hoverText);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }


}
