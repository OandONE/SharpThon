using Microsoft.VisualStudio.LanguageServer.Protocol;
using SharpThon.LSP;
using Xunit;

namespace SharpThon.Tests;

public sealed class LanguageServerTypeCheckingTests
{
    [Fact]
    public async Task AsyncFunctionCall_RejectsBooleanForIntegerParameter()
    {
        var diagnostics = await Analyze(
            "async def h(a: int) -> None:\n" +
            "    return None\n" +
            "await h(False)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(2, diagnostic.Range.Start.Line);
        Assert.Equal(8, diagnostic.Range.Start.Character);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionHeader_AllowsWhitespaceBeforeColon()
    {
        var diagnostics = await Analyze(
            "def mamad(ch: char) :\n" +
            "    Write(None)\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task FunctionCall_AcceptsMatchingPrimitiveArgument()
    {
        var diagnostics = await Analyze(
            "def h(a: int) -> None:\n" +
            "    return None\n" +
            "h(42)\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task FunctionCall_RejectsStringForCharacterParameter()
    {
        var diagnostics = await Analyze(
            "def h(ch: char) -> None:\n" +
            "    return None\n" +
            "h(\"x\")\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("str", diagnostic.Message);
        Assert.Contains("char", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_AcceptsSingleQuotedCharacterForCharacterParameter()
    {
        var diagnostics = await Analyze(
            "def h(ch: char) -> None:\n" +
            "    return None\n" +
            "h('x')\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task TypedVariable_RejectsIncompatibleInitializer()
    {
        var diagnostics = await Analyze("count: int = False\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_ReportsMissingRequiredArguments()
    {
        var diagnostics = await Analyze(
            "def add(a: int, b: int) -> int:\n" +
            "    return a + b\n" +
            "add(1)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("expects 2", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_ReportsExtraArguments()
    {
        var diagnostics = await Analyze(
            "def add(a: int) -> int:\n" +
            "    return a\n" +
            "add(1, 2)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("but 2 were provided", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_UsesInferredVariableType()
    {
        var diagnostics = await Analyze(
            "value = False\n" +
            "def consume(number: int) -> None:\n" +
            "    return None\n" +
            "consume(value)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
    }

    [Fact]
    public async Task ReturnStatement_RejectsWrongReturnType()
    {
        var diagnostics = await Analyze(
            "def calculate() -> int:\n" +
            "    return False\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task ReturnStatement_AcceptsNoneForNoneReturnType()
    {
        var diagnostics = await Analyze(
            "async def h(a: int) -> None:\n" +
            "    return None\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task TypeChecker_IgnoresStringsAndComments()
    {
        var diagnostics = await Analyze(
            "def h(a: int) -> None:\n" +
            "    return None\n" +
            "message = \"h(False)\"\n" +
            "# h(False)\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task NumericWidening_AllowsIntegerForDoubleParameter()
    {
        var diagnostics = await Analyze(
            "def h(a: double) -> None:\n" +
            "    return None\n" +
            "h(1)\n");

        Assert.Empty(diagnostics);
    }


    [Fact]
    public async Task FunctionCall_MapsNamedArgumentsByParameterName()
    {
        var diagnostics = await Analyze(
            "def send(message: str, count: int) -> None:\n" +
            "    return None\n" +
            "send(count=3, message=\"hello\")\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task FunctionCall_ReportsWrongTypeForNamedArgument()
    {
        var diagnostics = await Analyze(
            "def send(message: str, count: int) -> None:\n" +
            "    return None\n" +
            "send(count=False, message=\"hello\")\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("count", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_ReportsUnknownNamedArgument()
    {
        var diagnostics = await Analyze(
            "def send(message: str) -> None:\n" +
            "    return None\n" +
            "send(text=\"hello\")\n");

        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Message.Contains("no parameter named 'text'", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Message.Contains("missing required argument", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FunctionCall_ReportsMissingNamedRequiredArgument()
    {
        var diagnostics = await Analyze(
            "def send(message: str, count: int = 1) -> None:\n" +
            "    return None\n" +
            "send(count=2)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("message", diagnostic.Message);
    }

    [Fact]
    public async Task FunctionCall_AllowsNullableUnionToAcceptNone()
    {
        var diagnostics = await Analyze(
            "def set_value(value: int | None) -> None:\n" +
            "    return None\n" +
            "set_value(None)\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task FunctionCall_RejectsValueOutsideUnion()
    {
        var diagnostics = await Analyze(
            "def set_value(value: int | str) -> None:\n" +
            "    return None\n" +
            "set_value(False)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int|str", diagnostic.Message);
    }


    [Fact]
    public async Task AwaitedAsyncCall_UsesTheDeclaredReturnType()
    {
        var diagnostics = await Analyze(
            "async def fetch() -> int:\n" +
            "    return 42\n" +
            "value: int = await fetch()\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AwaitedAsyncCall_RejectsWrongReturnType()
    {
        var diagnostics = await Analyze(
            "async def fetch() -> str:\n" +
            "    return \"hello\"\n" +
            "value: int = await fetch()\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("str", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task UnawaitedAsyncCall_HasTaskType()
    {
        var diagnostics = await Analyze(
            "async def fetch() -> int:\n" +
            "    return 42\n" +
            "task: Task = fetch()\n");

        Assert.Empty(diagnostics);
    }


    [Fact]
    public async Task ArithmeticExpression_InfersNumericResultType()
    {
        var diagnostics = await Analyze(
            "def consume(value: str) -> None:\n" +
            "    return None\n" +
            "result = 1 + 2 * 3\n" +
            "consume(result)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("int", diagnostic.Message);
        Assert.Contains("str", diagnostic.Message);
    }

    [Fact]
    public async Task ComparisonExpression_InfersBooleanType()
    {
        var diagnostics = await Analyze(
            "def consume(value: bool) -> None:\n" +
            "    return None\n" +
            "consume(1 < 2)\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task StringConcatenation_InfersStringType()
    {
        var diagnostics = await Analyze(
            "def consume(value: str) -> None:\n" +
            "    return None\n" +
            "message = \"hello\" + \" world\"\n" +
            "consume(message)\n");

        Assert.Empty(diagnostics);
    }


    [Fact]
    public async Task FunctionReturnType_AllowsNoneInUnion()
    {
        var diagnostics = await Analyze(
            "def maybe() -> int | None:\n" +
            "    return None\n");

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task FunctionReturnType_RejectsValueOutsideUnion()
    {
        var diagnostics = await Analyze(
            "def maybe() -> int | str:\n" +
            "    return False\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int|str", diagnostic.Message);
    }


    [Fact]
    public async Task TypedVariable_ReassignmentRejectsIncompatibleType()
    {
        var diagnostics = await Analyze(
            "count: int = 1\n" +
            "count = False\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task InferredVariable_ReassignmentKeepsTheInferredType()
    {
        var diagnostics = await Analyze(
            "count = 1\n" +
            "count = False\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("bool", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task LocalVariablesWithSameName_AreCheckedWithinTheirOwnFunctions()
    {
        var diagnostics = await Analyze(
            "def first() -> None:\n" +
            "    value = 1\n" +
            "    value = False\n" +
            "def second(value: bool) -> None:\n" +
            "    value = \"text\"\n");

        Assert.Contains(diagnostics, item => item.Message.Contains("bool", StringComparison.Ordinal));
        Assert.Contains(diagnostics, item => item.Message.Contains("str", StringComparison.Ordinal));
    }


    [Fact]
    public async Task UnionReturnValue_IsAssignableToMatchingUnionParameter()
    {
        var diagnostics = await Analyze(
            "def maybe() -> int | None:\n" +
            "    return None\n" +
            "def accept(value: int | None) -> None:\n" +
            "    return None\n" +
            "accept(maybe())\n");

        Assert.Empty(diagnostics);
    }


    [Fact]
    public async Task TypedVariable_UsesStringLiteralForInitializerTypeCheck()
    {
        var diagnostics = await Analyze("count: int = \"not an integer\"\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("str", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    [Fact]
    public async Task InferredStringVariable_UsesStringLiteralWhenPassedToFunction()
    {
        var diagnostics = await Analyze(
            "message = \"hello\"\n" +
            "def consume(value: int) -> None:\n" +
            "    return None\n" +
            "consume(message)\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("str", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }

    private static async Task<Diagnostic[]> Analyze(string source)
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var file = Path.Combine(directory, "main.spy");
            File.WriteAllText(file, source);

            var server = new SharpThonLanguageServer();
            var diagnostics = await server.TextDocumentDiagnosticsAsync(
                new TextDocumentIdentifier { Uri = new Uri(file) });

            // These tests cover type errors. Unnecessary-code hints are
            // verified separately by the diagnostics tests.
            return diagnostics
                .Where(item => item.Severity == DiagnosticSeverity.Error)
                .ToArray();
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task InferredVariable_ReassignmentRejectsStringAfterInteger()
    {
        var diagnostics = await Analyze(
            "value = 10\n" +
            "value = \"Hello\"\n");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("str", diagnostic.Message);
        Assert.Contains("int", diagnostic.Message);
    }


}
