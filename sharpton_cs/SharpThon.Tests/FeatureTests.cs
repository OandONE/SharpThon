using Sharpton.Core;
using Xunit;

namespace SharpThon.Tests;

// Fast unit-level checks for the transpiler (no dotnet build/run).
public sealed class TranspilerFeatureTests
{
    private static string Transpile(string source) =>
        new Transpiler().Transpile(source);

    [Fact]
    public void StringsContainingBrackets_AreNotTurnedIntoListLiterals()
    {
        var code = Transpile(
            "Write(\"[hello]\")\n" +
            "Write(\"path/to/[file].txt\")\n");

        Assert.Contains("\"[hello]\"", code);
        Assert.Contains("\"path/to/[file].txt\"", code);
        Assert.DoesNotContain("new List<string> { hello }", code);
    }

    [Fact]
    public void RequireAliasRewrite_DoesNotTouchStringLiterals()
    {
        var code = Transpile(
            "require math\n" +
            "Write(\"math.spy\")\n");

        Assert.Contains("Format(\"math.spy\")", code);
        Assert.DoesNotContain("\"SharpThonMath.spy\"", code);
    }

    [Fact]
    public void ClassFieldInitializer_InfersAnExplicitFieldType()
    {
        var code = Transpile(
            "class Person {\n" +
            "    name = \"Ali\"\n" +
            "    age = 16\n" +
            "}\n");

        Assert.Contains("public string name = \"Ali\";", code);
        Assert.Contains("public int age = 16;", code);
        Assert.DoesNotContain("var name", code);
    }

    [Fact]
    public void AttributeLines_ArePassedThrough()
    {
        var code = Transpile(
            "[Serializable]\n" +
            "class Person {\n" +
            "}\n");

        Assert.Contains("[Serializable]", code);
        Assert.DoesNotContain("new List<object> { Serializable }", code);
    }

    [Fact]
    public void MultiLineCall_IsJoinedBeforeParsing()
    {
        var code = Transpile(
            "def add(a: int, b: int) -> int {\n" +
            "    return a + b\n" +
            "}\n" +
            "result = add(\n" +
            "    10,\n" +
            "    20\n" +
            ")\n");

        Assert.Contains("add(10, 20", code);
    }

    [Fact]
    public void PythonicIndentation_IsConvertedToBraces()
    {
        var code = Transpile(
            "def classify(score: int) -> str:\n" +
            "    if score > 0:\n" +
            "        return \"positive\"\n" +
            "    else:\n" +
            "        return \"other\"\n");

        Assert.Contains("if (score > 0) {", code);
        Assert.Contains("else {", code);
        Assert.Contains("string classify(int score) {", code);
    }

    [Fact]
    public void ParentConstructorCall_BecomesBaseInitializer()
    {
        var code = Transpile(
            "class Animal {\n" +
            "    def Animal(name: str) {\n" +
            "    }\n" +
            "}\n" +
            "class Dog : Animal {\n" +
            "    def Dog(name: str) {\n" +
            "        Animal(name)\n" +
            "    }\n" +
            "}\n");

        Assert.Contains("public Dog(string name) : base(name) {", code);
    }

    [Fact]
    public void PythonInit_IsTreatedAsConstructor()
    {
        var code = Transpile(
            "class Person:\n" +
            "    name: str\n" +
            "    def __init__(self, name: str):\n" +
            "        self.name = name\n");

        Assert.Contains("public Person(string name) {", code);
        Assert.Contains("this.name = name;", code);
    }

    [Fact]
    public void ForInCollection_UsesPythonStyleIteration()
    {
        var code = Transpile(
            "numbers = [1, 2, 3]\n" +
            "for n in numbers:\n" +
            "    Write(n)\n");

        Assert.Contains("SharpThonRuntime.Iterate(numbers)", code);
    }

    [Fact]
    public void LogicalOperatorsAndMembership_AreNormalized()
    {
        var code = Transpile(
            "if x > 0 and x < 10 and 2 in [1, 2, 3]:\n" +
            "    Write(\"ok\")\n");

        Assert.Contains("&&", code);
        Assert.Contains("SharpThonRuntime.Contains(", code);
        Assert.DoesNotContain(" and ", code);
    }

    [Fact]
    public void InlineDictionaryLiteral_IsConverted()
    {
        var code = Transpile("Write(len({\"a\": 1}))\n");

        Assert.Contains("new Dictionary<object, object>", code);
    }

    [Fact]
    public void PythonMethodAliases_AreApplied()
    {
        var code = Transpile(
            "name = \"  Ali  \"\n" +
            "Write(name.strip().upper())\n" +
            "items = [3, 1, 2]\n" +
            "items.append(4)\n" +
            "items.sort()\n");

        Assert.Contains(".Trim().ToUpper()", code);
        Assert.Contains(".Add(4)", code);
        Assert.Contains(".Sort()", code);
    }

    [Fact]
    public void ConstructorCallsInsideExpressions_GetNew()
    {
        var code = Transpile(
            "class Config {\n" +
            "    value: str = \"x\"\n" +
            "}\n" +
            "Write(Config().value)\n");

        Assert.Contains("new Config().value", code);
    }

    [Fact]
    public void GeneralMemberAccess_IsPreserved()
    {
        var code = Transpile(
            "person = load_person()\n" +
            "Write(person.address.city)\n" +
            "person.address.city = \"Shiraz\"\n");

        Assert.Contains("person.address.city", code);
        Assert.Contains("person.address.city = \"Shiraz\";", code);
    }

    [Fact]
    public void AttributesOnMethodsAndFields_ArePreserved()
    {
        var code = Transpile(
            "[Obsolete(\"use new_name\")]\n" +
            "def old_name() -> str {\n" +
            "    return \"old\"\n" +
            "}\n" +
            "class Config {\n" +
            "    [Obsolete(\"old field\")]\n" +
            "    public value: str = \"x\"\n" +
            "}\n");

        Assert.Contains("[Obsolete(\"use new_name\")]", code);
        Assert.Contains("[Obsolete(\"old field\")]", code);
    }

    [Fact]
    public void PythonicInterfaceMethods_AreDeclarations()
    {
        var code = Transpile(
            "interface IAnimal:\n" +
            "    def speak(self) -> str:\n" +
            "        pass\n" +
            "    def move(distance: int) -> None:\n" +
            "        pass\n");

        Assert.Contains("string speak();", code);
        Assert.Contains("void move(int distance);", code);
        Assert.DoesNotContain("pass", code);
    }

    [Fact]
    public void SelfWorksInsideBraceStyleClasses()
    {
        var code = Transpile(
            "class Person {\n" +
            "    name: str\n" +
            "    def __init__(self, name: str) {\n" +
            "        self.name = name\n" +
            "    }\n" +
            "    def greet(self) -> str:\n" +
            "        return \"Hi \" + self.name\n" +
            "}\n");

        Assert.Contains("public Person(string name) {", code);
        Assert.Contains("this.name = name;", code);
        Assert.Contains("return \"Hi \" + this.name;", code);
    }

    [Fact]
    public void StaticClassFields_ArePublicAndTyped()
    {
        var code = Transpile(
            "class Counter {\n" +
            "    static count = 0\n" +
            "    public static Name: str = \"counter\"\n" +
            "}\n");

        Assert.Contains("public static int count = 0;", code);
        Assert.Contains("public static string Name = \"counter\";", code);
    }

    [Fact]
    public void NullableTypes_ArePreserved()
    {
        var code = Transpile(
            "name: str? = None\n" +
            "age: int? = 5\n");

        Assert.Contains("string? name = null;", code);
        Assert.Contains("int? age = 5;", code);
    }

    [Fact]
    public void NoneInitializer_InfersNullableObject()
    {
        var code = Transpile("value = None\n");

        Assert.Contains("object? value = null;", code);
    }

    [Fact]
    public void DefaultParameters_AreSupported()
    {
        var code = Transpile(
            "def greet(name: str = \"world\") -> str {\n" +
            "    return \"Hello \" + name\n" +
            "}\n");

        Assert.Contains("string name = \"world\"", code);
    }

    [Fact]
    public void InlinePythonicSuite_IsSupported()
    {
        var code = Transpile(
            "def sign(value: int) -> str:\n" +
            "    if value > 0: return \"positive\"\n" +
            "    else: return \"other\"\n");

        Assert.Contains("if (value > 0) {", code);
        Assert.Contains("return \"positive\";", code);
        Assert.Contains("else {", code);
    }

    [Fact]
    public void CSharpIsPattern_IsPreserved()
    {
        var code = Transpile(
            "x: Any = \"hello\"\n" +
            "if (x is string) {\n" +
            "    Write(\"string\")\n" +
            "}\n");

        Assert.Contains("x is string", code);
    }

    [Fact]
    public void RequireLinesStillMapToOriginalSourceLines()
    {
        var result = new Transpiler().TranspileWithMapping(
            "require math\n" +
            "\n" +
            "x = 0\n" +
            "y = 10 / x\n");

        var lines = result.Code.Split('\n');
        var failingLine = Array.FindIndex(
            lines,
            line => line.Contains("10 / x", StringComparison.Ordinal));

        Assert.True(failingLine >= 0);
        Assert.Equal(4, result.SourceLineNumbers[failingLine]);
    }
}

// End-to-end checks through the CLI, exercising generated C# at runtime.
public sealed class CliFeatureTests
{
    private static string Run(string source)
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var file = Path.Combine(directory, "main.spy");
            File.WriteAllText(file, source);
            return CliTestSupport.RunCli(file);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public void StringsWithBrackets_PrintLiterally()
    {
        var output = Run(
            "Write(\"[hello]\")\n" +
            "Write(\"regex [A-Za-z]+\")\n");

        Assert.Contains("[hello]", output);
        Assert.Contains("regex [A-Za-z]+", output);
        Assert.DoesNotContain("new List<", output.Split("=== OutPut ===").Last());
    }

    [Fact]
    public void PythonicControlFlow_RunsCorrectly()
    {
        var output = Run(
            "def classify(value: int) -> str:\n" +
            "    if value > 0:\n" +
            "        return \"positive\"\n" +
            "    elif value == 0:\n" +
            "        return \"zero\"\n" +
            "    else:\n" +
            "        return \"negative\"\n" +
            "\n" +
            "for i in range(3):\n" +
            "    Write(i)\n" +
            "\n" +
            "Write(classify(1))\n" +
            "Write(classify(0))\n" +
            "Write(classify(-1))\n");

        Assert.Contains("positive", output);
        Assert.Contains("zero", output);
        Assert.Contains("negative", output);
    }

    [Fact]
    public void PythonicClassWithFieldsAndInit_Runs()
    {
        var output = Run(
            "[Serializable]\n" +
            "class Person:\n" +
            "    name: str\n" +
            "    age: int = 16\n" +
            "\n" +
            "    def __init__(self, name: str):\n" +
            "        self.name = name\n" +
            "\n" +
            "    def greet(self) -> str:\n" +
            "        return \"Hi \" + self.name\n" +
            "\n" +
            "p = Person(\"Ali\")\n" +
            "Write(p.greet())\n" +
            "Write(p.age)\n");

        Assert.Contains("Hi Ali", output);
        Assert.Contains("16", output);
    }

    [Fact]
    public void BuiltinSum_HandlesIntegerLists()
    {
        var output = Run(
            "values = [1, 2, 3, 4]\n" +
            "Write(sum(values))\n");

        Assert.Contains("10", output);
    }

    [Fact]
    public void ForInCollectionsAndDictionaries_Runs()
    {
        var output = Run(
            "numbers = [10, 20]\n" +
            "for n in numbers:\n" +
            "    Write(n)\n" +
            "data = {\"key\": 1}\n" +
            "for k in data:\n" +
            "    Write(k)\n");

        Assert.Contains("10", output);
        Assert.Contains("20", output);
        Assert.Contains("key", output);
    }

    [Fact]
    public void InlinePythonicSuites_Run()
    {
        var output = Run(
            "def sign(value: int) -> str:\n" +
            "    if value > 0: return \"pos\"\n" +
            "    else: return \"neg\"\n" +
            "Write(sign(1))\n" +
            "Write(sign(-1))\n");

        Assert.Contains("pos", output);
        Assert.Contains("neg", output);
    }

    [Fact]
    public void CSharpIsPattern_CompilesAndRuns()
    {
        var output = Run(
            "x: Any = \"hello\"\n" +
            "if (x is string) {\n" +
            "    Write(\"string\")\n" +
            "}\n" +
            "else {\n" +
            "    Write(\"other\")\n" +
            "}\n");

        Assert.Contains("string", output);
    }

    [Fact]
    public void AwaitGoExpression_WorksInsideFunctions()
    {
        var output = Run(
            "def run() {\n" +
            "    Write(\"before\")\n" +
            "    await go Write(\"awaited\")\n" +
            "    Write(\"after\")\n" +
            "}\n" +
            "run()\n");

        Assert.Contains("awaited", output);
    }

    [Fact]
    public void ImportWithTrailingComment_LoadsTheModule()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            File.WriteAllText(
                Path.Combine(directory, "helper.spy"),
                "def answer() -> int {\n    return 42\n}\n");

            var file = Path.Combine(directory, "main.spy");
            File.WriteAllText(
                file,
                "import helper  # trailing comment\n" +
                "Write(helper.answer())\n");

            var output = CliTestSupport.RunCli(file);

            Assert.Contains("42", output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public void CompileError_ShowsSourceContextAndColumnMarker()
    {
        var output = Run(
            "value = missingName\n");

        Assert.Contains("=== SharpThon Error ===", output);
        Assert.Contains("File: ", output);
        Assert.Contains("Line: 1", output);
        Assert.Contains("1 | value = missingName", output);
        Assert.Contains("    |         ^", output);
        Assert.Contains("C# Error: CS0103", output);
    }

    [Fact]
    public void RuntimeError_ShowsSourceLineAndReadableExceptionName()
    {
        var output = Run(
            "divisor = int(\"0\")\n" +
            "value = 1 / divisor\n" +
            "Write(value)\n");

        Assert.Contains("=== SharpThon Runtime Error ===", output);
        Assert.Contains("Line: 2", output);
        Assert.Contains("2 | value = 1 / divisor", output);
        Assert.Contains("DivideByZeroException:", output);
        Assert.DoesNotContain("System.DivideByZeroException:", output);
    }
}
