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
                "value = 1\n" +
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


    [Fact]
    public async Task MemberAssignment_AllowsSelfAttributeAssignment()
    {
        var diagnostics = await AnalyzeSource(
            "class User:\n" +
            "    def __init__(self, name: str):\n" +
            "        self.name = name\n");

        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task UnusedRequireAlias_IsMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource("require os as operating_system\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Import 'operating_system' is never used", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task UsedRequireAlias_IsNotMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "require os as operating_system\n" +
            "Write(operating_system.getcwd())\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Import 'operating_system' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnusedFromImport_IsMarkedUnnecessary()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(sourceFile, "from helper import get_value\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.Contains(diagnostics, item =>
                item.Message.Contains("Import 'get_value' is never used", StringComparison.Ordinal) &&
                item.Severity == DiagnosticSeverity.Hint &&
                item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task UsedFromImport_IsNotMarkedUnnecessary()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "from helper import get_value\n" +
                "Write(get_value())\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.DoesNotContain(diagnostics, item =>
                item.Message.Contains("Import 'get_value' is never used", StringComparison.Ordinal));
            Assert.DoesNotContain(diagnostics, item =>
                item.Message == "SyntaxError: invalid syntax");
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task MultiItemRequire_OnlyMarksUnusedLibraries()
    {
        var diagnostics = await AnalyzeSource(
            "require os, time\n" +
            "Write(os.getcwd())\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Import 'time' is never used", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Import 'os' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnusedModuleImportAlias_IsMarkedUnnecessary()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(sourceFile, "import helper as tools\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.Contains(diagnostics, item =>
                item.Message.Contains("Import 'tools' is never used", StringComparison.Ordinal) &&
                item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task UsedModuleImportAlias_IsNotMarkedUnnecessary()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "import helper as tools\n" +
                "Write(tools.get_value())\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.DoesNotContain(diagnostics, item =>
                item.Message.Contains("Import 'tools' is never used", StringComparison.Ordinal));
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task MultiItemFromImport_OnlyMarksUnusedNames()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n" +
                "def get_other() -> int:\n    return 7\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "from helper import get_value, get_other\n" +
                "Write(get_value())\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.Contains(diagnostics, item =>
                item.Message.Contains("Import 'get_other' is never used", StringComparison.Ordinal));
            Assert.DoesNotContain(diagnostics, item =>
                item.Message.Contains("Import 'get_value' is never used", StringComparison.Ordinal));
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task UsedFromImportAlias_IsNotMarkedUnnecessary()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def get_value() -> int:\n    return 42\n");
            var sourceFile = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                sourceFile,
                "from helper import get_value as fetch_value\n" +
                "Write(fetch_value())\n");

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(sourceFile) });

            Assert.DoesNotContain(diagnostics, item =>
                item.Message.Contains("Import 'fetch_value' is never used", StringComparison.Ordinal));
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }

    [Fact]
    public async Task RequireDirective_DoesNotProduceSyntaxError()
    {
        var diagnostics = await AnalyzeSource("require os\n");
        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task UsingDirective_DoesNotProduceSyntaxError()
    {
        var diagnostics = await AnalyzeSource("using System;\n");
        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task EmptyPythonicSuite_ReportsMissingIndentedBody()
    {
        var diagnostics = await AnalyzeSource("for item in range(8):\n    \n");
        Assert.Contains(diagnostics, item => item.Message.Contains("expected an indented block", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CStyleLoopWithCommaSeparatorsAndColon_IsAccepted()
    {
        var diagnostics = await AnalyzeSource("for (index = 0, index < 10, index++):\n    Write(index)\n");
        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }


    [Fact]
    public async Task UndefinedVariable_IsReportedAtModuleScope()
    {
        var diagnostics = await AnalyzeSource("result = missing_value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Name 'missing_value' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UndefinedFunction_IsReportedAtModuleScope()
    {
        var diagnostics = await AnalyzeSource("missing_func()\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Name 'missing_func' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModuleLoopTarget_IsRecognizedAndIterableIsChecked()
    {
        var diagnostics = await AnalyzeSource(
            "for item in missing_items:\n" +
            "    Write(item)\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Name 'missing_items' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'item' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModuleUnusedVariable_IsMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource("unused_value = 10\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Variable 'unused_value' is never used", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task ModuleVariableReadInsideFunction_IsNotMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "value = 10\n" +
            "def get_value() -> int:\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModuleVariableShadowedByParameter_RemainsUnused()
    {
        var diagnostics = await AnalyzeSource(
            "value = 10\n" +
            "def get_value(value: int) -> int:\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModuleVariable_IsAvailableInsideFunction()
    {
        var diagnostics = await AnalyzeSource(
            "value = 1\n" +
            "def get_value() -> int:\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalVariableReadBeforeAssignment_IsReported()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value() -> int:\n" +
            "    Write(value)\n" +
            "    value = 2\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Local variable 'value' is accessed before assignment." &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task LaterLocalAssignment_ShadowsModuleVariableBeforeAssignment()
    {
        var diagnostics = await AnalyzeSource(
            "value = 10\n" +
            "def read_value() -> int:\n" +
            "    Write(value)\n" +
            "    value = 2\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Local variable 'value' is accessed before assignment.");
    }

    [Fact]
    public async Task ParameterReadBeforeReassignment_IsValid()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value(value: int) -> int:\n" +
            "    Write(value)\n" +
            "    value = 2\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NestedClosure_CanReadOuterLocalDeclaredLater()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    def inner() -> int:\n" +
            "        return value\n" +
            "    value = 2\n" +
            "    return inner()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelfReferencingFirstAssignment_IsReportedAsUnbound()
    {
        var diagnostics = await AnalyzeSource(
            "def increment() -> int:\n" +
            "    value = value + 1\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Local variable 'value' is accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalAssignedInOnlyOneIfBranch_IsPossiblyUnboundAfterIf()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value(flag: bool) -> int:\n" +
            "    if flag:\n" +
            "        value = 1\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Local variable 'value' is accessed before assignment." &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task LocalAssignedInBothIfBranches_IsDefinitelyAssignedAfterIf()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value(flag: bool) -> int:\n" +
            "    if flag:\n" +
            "        value = 1\n" +
            "    else:\n" +
            "        value = 2\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReturningBranch_DoesNotMakeOtherBranchVariableUnbound()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value(flag: bool) -> int:\n" +
            "    if not flag:\n" +
            "        return 0\n" +
            "    else:\n" +
            "        value = 2\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UndefinedVariable_IsReportedInsideFunction()
    {
        var diagnostics = await AnalyzeSource(
            "def fij(value: int) -> int:\n" +
            "    return missing_value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Name 'missing_value' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnusedParameter_IsMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "def fij(value: int, unused: int) -> int:\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Parameter 'unused' is never used", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'unused' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParameterOnlyAssigned_IsStillMarkedUnused()
    {
        var diagnostics = await AnalyzeSource(
            "def update(value: int) -> int:\n" +
            "    self.value = 10\n" +
            "    value = 20\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Parameter 'value' is never used", StringComparison.Ordinal) &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task GlobalAssignment_UsesModuleScope()
    {
        var diagnostics = await AnalyzeSource(
            "value = 1\n" +
            "def update() -> int:\n" +
            "    global value\n" +
            "    value = 2\n" +
            "    return value\n" +
            "update()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task NonlocalAssignment_UsesEnclosingFunctionScope()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    value = 1\n" +
            "    def inner() -> int:\n" +
            "        nonlocal value\n" +
            "        value = 2\n" +
            "        return value\n" +
            "    return inner()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task NonlocalAssignment_CanBindOuterParameter()
    {
        var diagnostics = await AnalyzeSource(
            "def outer(value: int) -> int:\n" +
            "    def inner() -> int:\n" +
            "        nonlocal value\n" +
            "        value = 2\n" +
            "        return value\n" +
            "    inner()\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("SyntaxError: invalid syntax", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonlocalAssignment_CanBindGrandparentFunctionVariable()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    value = 1\n" +
            "    def middle() -> int:\n" +
            "        def inner() -> int:\n" +
            "            nonlocal value\n" +
            "            value = 2\n" +
            "            return value\n" +
            "        return inner()\n" +
            "    return middle()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("SyntaxError: invalid syntax", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonlocalBinding_CanBeDeclaredAfterNestedFunction()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    def inner() -> int:\n" +
            "        nonlocal value\n" +
            "        value = 2\n" +
            "        return value\n" +
            "    value = 1\n" +
            "    return inner()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'value' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("No binding for nonlocal 'value'", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonlocalAtModuleScope_IsReported()
    {
        var diagnostics = await AnalyzeSource("nonlocal value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Nonlocal 'value' is not allowed at module scope", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task GlobalParameterDeclaration_IsReported()
    {
        var diagnostics = await AnalyzeSource(
            "def update(value: int) -> int:\n" +
            "    global value\n" +
            "    value = 2\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Parameter 'value' cannot be declared global", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task NameCannotBeBothGlobalAndNonlocal_IsReported()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    value = 1\n" +
            "    def inner() -> int:\n" +
            "        global value\n" +
            "        nonlocal value\n" +
            "        return value\n" +
            "    return inner()\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("cannot be both global and nonlocal", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task NonlocalWithoutEnclosingBinding_IsReported()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    def inner() -> int:\n" +
            "        nonlocal missing\n" +
            "        missing = 1\n" +
            "        return missing\n" +
            "    return inner()\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("No binding for nonlocal 'missing'", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task UnusedLocalVariable_IsMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "def calculate() -> int:\n" +
            "    result = 42\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Variable 'result' is never used", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task UsedLocalVariable_IsNotMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "def calculate() -> int:\n" +
            "    result = 42\n" +
            "    return result\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'result' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsedLoopTarget_IsNotMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "def calculate(values: list) -> int:\n" +
            "    for item in values:\n" +
            "        Write(item)\n" +
            "    return 0\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'item' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ParameterUsedOnlyAfterReturn_IsStillMarkedUnused()
    {
        var diagnostics = await AnalyzeSource(
            "def fij(value: int, unused: int) -> int:\n" +
            "    return value\n" +
            "    return unused\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Parameter 'unused' is never used", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task IfElseBranchesBothReturn_MarksFollowingCodeUnreachable()
    {
        var diagnostics = await AnalyzeSource(
            "def choose(value: int) -> int:\n" +
            "    if value == 0:\n" +
            "        return 10\n" +
            "    elif value == 1:\n" +
            "        return 20\n" +
            "    else:\n" +
            "        return 30\n" +
            "    return 40\n");

        var unreachable = Assert.Single(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal));

        Assert.Equal(7, unreachable.Range.Start.Line);
        Assert.True(unreachable.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task IfWithoutElse_DoesNotMarkFollowingCodeUnreachable()
    {
        var diagnostics = await AnalyzeSource(
            "def choose(value: int) -> int:\n" +
            "    if value == 0:\n" +
            "        return 10\n" +
            "    result = 20\n" +
            "    return result\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Range.Start.Line == 3);
    }

    [Fact]
    public async Task ReturnInsideForLoop_DoesNotTerminateTheFunctionFlow()
    {
        var diagnostics = await AnalyzeSource(
            "def first(values: list) -> int:\n" +
            "    for item in values:\n" +
            "        return item\n" +
            "    return 0\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Range.Start.Line == 3);
    }

    [Fact]
    public async Task ReturnInsideWhileLoop_DoesNotTerminateTheFunctionFlow()
    {
        var diagnostics = await AnalyzeSource(
            "def first(condition: bool) -> int:\n" +
            "    while condition:\n" +
            "        return 1\n" +
            "    return 0\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Range.Start.Line == 3);
    }

    [Fact]
    public async Task BreakAndContinueInAllIfBranches_MarkOnlyLoopBodyUnreachable()
    {
        var diagnostics = await AnalyzeSource(
            "def process(items: list) -> int:\n" +
            "    for item in items:\n" +
            "        if item > 0:\n" +
            "            break\n" +
            "        else:\n" +
            "            continue\n" +
            "        Write(item)\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Range.Start.Line == 6 &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Range.Start.Line == 7);
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("not within a loop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BreakAfterUnindentedBlankLineInsideLoop_IsAccepted()
    {
        var diagnostics = await AnalyzeSource(
            "def process(items: list) -> int:\n" +
            "    for item in items:\n" +
            "\n" +
            "        break\n" +
            "    return 0\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "Break statement is not within a loop.");
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task BreakOutsideLoop_IsReported()
    {
        var diagnostics = await AnalyzeSource("break\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Break statement is not within a loop." &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ContinueOutsideLoop_IsReported()
    {
        var diagnostics = await AnalyzeSource("continue\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Continue statement is not within a loop." &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task BreakInLoopElse_IsReportedOutsideLoop()
    {
        var diagnostics = await AnalyzeSource(
            "def process(items: list) -> int:\n" +
            "    for item in items:\n" +
            "        pass\n" +
            "    else:\n" +
            "        break\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Break statement is not within a loop.");
    }

    [Fact]
    public async Task ContinueInLoopElse_IsReportedOutsideLoop()
    {
        var diagnostics = await AnalyzeSource(
            "def process(items: list) -> int:\n" +
            "    for item in items:\n" +
            "        pass\n" +
            "    else:\n" +
            "        continue\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Continue statement is not within a loop.");
    }

    [Fact]
    public async Task NestedFunction_DoesNotInheritOuterLoopForBreak()
    {
        var diagnostics = await AnalyzeSource(
            "def outer(items: list) -> int:\n" +
            "    for item in items:\n" +
            "        def inner() -> None:\n" +
            "            break\n" +
            "        inner()\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Break statement is not within a loop.");
    }

    [Fact]
    public async Task StatementAfterReturn_IsMarkedUnnecessary()
    {
        var diagnostics = await AnalyzeSource(
            "def fij(value: int) -> int:\n" +
            "    return value\n" +
            "    return 2\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Unreachable code", StringComparison.Ordinal) &&
            item.Severity == DiagnosticSeverity.Hint &&
            item.Tags?.Contains(DiagnosticTag.Unnecessary) == true);
    }

    [Fact]
    public async Task MultilineFunctionParameters_AreAccepted()
    {
        var diagnostics = await AnalyzeSource(
            "def add(\n" +
            "    left: int,\n" +
            "    right: int,\n" +
            ") -> int:\n" +
            "    return left + right\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("not defined", StringComparison.Ordinal));
    }


    [Fact]
    public async Task NestedFunctionClosure_UsesOuterLocalVariable()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    value = 10\n" +
            "    def inner() -> int:\n" +
            "        return value\n" +
            "    return inner()\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NestedFunctionShadowing_DoesNotUseOuterVariable()
    {
        var diagnostics = await AnalyzeSource(
            "def outer() -> int:\n" +
            "    value = 10\n" +
            "    def inner() -> int:\n" +
            "        value = 20\n" +
            "        return value\n" +
            "    return 0\n");

        Assert.Contains(diagnostics, item =>
            item.Message.Contains("Variable 'value' is never used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoopTarget_IsRecognizedAsAFunctionLocalName()
    {
        var diagnostics = await AnalyzeSource(
            "def total(values: list) -> int:\n" +
            "    for item in values:\n" +
            "        Write(item)\n" +
            "    return 0\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'item' is not defined", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalAssignedInTryAndExcept_IsDefinitelyAssignedAfterTry()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value() -> int:\n" +
            "    try:\n" +
            "        value = 1\n" +
            "    except Exception:\n" +
            "        value = 2\n" +
            "    return value\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("accessed before assignment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalAssignedOnlyInTry_IsPossiblyUnboundAfterTry()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value() -> int:\n" +
            "    try:\n" +
            "        value = 1\n" +
            "    except Exception:\n" +
            "        pass\n" +
            "    return value\n");

        Assert.Contains(diagnostics, item =>
            item.Message == "Local variable 'value' is accessed before assignment." &&
            item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ExceptionAlias_IsAssignedInsideExceptHandler()
    {
        var diagnostics = await AnalyzeSource(
            "def read_value() -> None:\n" +
            "    try:\n" +
            "        raise ValueError()\n" +
            "    except Exception as error:\n" +
            "        Write(error)\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Local variable 'error' is accessed before assignment", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'error' is not defined", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task WithTarget_IsRecognizedAsAFunctionLocalName()
    {
        var diagnostics = await AnalyzeSource(
            "def read_file(path: str) -> None:\n" +
            "    with open(path) as stream:\n" +
            "        Write(stream)\n" +
            "    return None\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message.Contains("Name 'stream' is not defined", StringComparison.Ordinal));
    }

    private static async Task<Diagnostic[]> AnalyzeSource(string source)
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "main.spy");
            File.WriteAllText(path, source);
            var server = new SharpThonLanguageServer();
            return await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(path) });
        }
        finally { CliTestSupport.DeleteDirectory(directory); }
    }


    [Fact]
    public async Task FString_IsAcceptedByTheLanguageServer()
    {
        var diagnostics = await AnalyzeSource(
            "value = 8\n" +
            "Write(f\"value: {value}\")\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task PythonicInterfaceAndInheritanceSyntax_IsAccepted()
    {
        var diagnostics = await AnalyzeSource(
            "interface dwsdm:\n" +
            "    def h(self):\n" +
            "        pass\n" +
            "class k(dwsdm):\n" +
            "    def h(self):\n" +
            "        pass\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }


    [Fact]
    public async Task UsingStaticDirective_DoesNotProduceSyntaxError()
    {
        var diagnostics = await AnalyzeSource("using static SomeGeneratedModule;\n");
        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }



    [Fact]
    public async Task MultilineFunctionDocstring_IsNotReportedAsSyntaxError()
    {
        var diagnostics = await AnalyzeSource(
            "def greet(name: str) -> str:\n" +
            "    \"\"\"Return a greeting.\n" +
            "\n" +
            "    The docstring may span several lines.\n" +
            "    \"\"\"\n" +
            "    return name\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task ModuleDocstring_IsNotReportedAsSyntaxError()
    {
        var diagnostics = await AnalyzeSource(
            "\"\"\"Module documentation.\n" +
            "More details on the next line.\n" +
            "\"\"\"\n" +
            "value = 1\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }

    [Fact]
    public async Task ClassDocstring_IsNotReportedAsSyntaxError()
    {
        var diagnostics = await AnalyzeSource(
            "class User:\n" +
            "    \"\"\"Represents a user.\n" +
            "    This is a second line.\n" +
            "    \"\"\"\n" +
            "    pass\n");

        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax");
    }


    [Fact]
    public async Task GlobalUsingDirective_DoesNotProduceSyntaxError()
    {
        var diagnostics = await AnalyzeSource("global using System;\n");
        Assert.DoesNotContain(diagnostics, item => item.Message == "SyntaxError: invalid syntax");
    }



    [Theory]
    [InlineData("require")]
    [InlineData("require os,")]
    [InlineData("require os as")]
    [InlineData("using")]
    [InlineData("using ")]
    [InlineData("global using")]
    public async Task IncompleteDirectives_AreNotReportedWhileTyping(string source)
    {
        var diagnostics = await AnalyzeSource(source);
        Assert.DoesNotContain(diagnostics, item =>
            item.Message == "SyntaxError: invalid syntax" ||
            item.Message.Contains("Unexpected", StringComparison.OrdinalIgnoreCase));
    }

}
