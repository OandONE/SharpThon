using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerRenameTests
{
    [Fact]
    public async Task Rename_FunctionUpdatesDeclarationAndCallSites()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                path,
                "def calculate(value: int) -> int:\n" +
                "    return value\n" +
                "calculate(1)\n" +
                "message = \"calculate is useful\"\n");

            var server = new SharpThonLanguageServer();
            var edit = await server.TextDocumentRenameAsync(new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 6 },
                NewName = "sum_values"
            });

            Assert.NotNull(edit);
            Assert.NotNull(edit!.Changes);
            var changes = Assert.Single(edit.Changes);
            Assert.Equal(2, changes.Value.Length);
            Assert.All(changes.Value, change => Assert.Equal("sum_values", change.NewText));
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Rename_RejectsReservedKeywords()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path, "def calculate() -> None:\n    return None\n");

            var server = new SharpThonLanguageServer();
            var edit = await server.TextDocumentRenameAsync(new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 6 },
                NewName = "class"
            });

            Assert.Null(edit);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Rename_DoesNotRenameLocalVariablesYet()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path, "count = 1\nWrite(count)\n");

            var server = new SharpThonLanguageServer();
            var edit = await server.TextDocumentRenameAsync(new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                Position = new Position { Line = 0, Character = 1 },
                NewName = "total"
            });

            Assert.Null(edit);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task DocumentHighlights_FindsFunctionDeclarationAndCall()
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
            var highlights = await server.TextDocumentDocumentHighlightAsync(
                new DocumentHighlightParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = new Uri(path) },
                    Position = new Position { Line = 2, Character = 2 }
                });

            Assert.Equal(2, highlights.Length);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }
}
