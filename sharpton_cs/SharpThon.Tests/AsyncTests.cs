using Sharpton.Core;
using Xunit;

namespace SharpThon.Tests;

public sealed class AsyncTests
{
    private static string Transpile(string source) =>
        new Transpiler().Transpile(source);

    [Fact]
    public void AsyncFunction_WrapsItsReturnType()
    {
        var code = Transpile(
            "async def compute(value: int) -> int {\n" +
            "    await Task.Delay(1)\n" +
            "    return value * 2\n" +
            "}\n");

        Assert.Contains("async Task<int> compute(int value)", code);
        Assert.Contains("await Task.Delay(1);", code);
    }

    [Fact]
    public void AsyncFunctionWithoutReturnValue_ReturnsTask()
    {
        var code = Transpile(
            "async def run() {\n" +
            "    await Task.Delay(1)\n" +
            "}\n");

        Assert.Contains("async Task run()", code);
    }

    [Fact]
    public void AsyncInterfaceMethods_ReturnAwaitableTypes()
    {
        var code = Transpile(
            "interface IAsyncService:\n" +
            "    async def get_value() -> int:\n" +
            "        pass\n" +
            "    async def run() -> None:\n" +
            "        pass\n");

        Assert.Contains("Task<int> get_value();", code);
        Assert.Contains("Task run();", code);
        Assert.DoesNotContain("async def", code);
    }

    [Fact]
    public void AsyncInterfaceImplementation_Runs()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var file = Path.Combine(directory, "AsyncInterface.spy");
            File.WriteAllText(
                file,
                "interface IAsyncService:\n" +
                "    async def get_value() -> int:\n" +
                "        pass\n" +
                "class AsyncService : IAsyncService:\n" +
                "    async def get_value() -> int:\n" +
                "        return 42\n" +
                "async def run():\n" +
                "    service = AsyncService()\n" +
                "    Write(await service.get_value())\n" +
                "await run()\n");

            var output = CliTestSupport.RunCli(file);

            Assert.Contains("42", output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public void AsyncScript_Runs()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var file = Path.Combine(directory, "TestAsync.spy");
            File.Copy(
                Path.Combine(CliTestSupport.TestsDirectory, "TestAsync.spy"),
                file);

            var output = CliTestSupport.RunCli(file);

            Assert.Contains("42", output);
            Assert.Contains("async done", output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public void AsyncUserMain_WithModules_Runs()
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            File.Copy(
                Path.Combine(CliTestSupport.TestsDirectory, "async_helper.spy"),
                Path.Combine(directory, "async_helper.spy"));

            var file = Path.Combine(directory, "async_main.spy");
            File.Copy(
                Path.Combine(CliTestSupport.TestsDirectory, "async_main.spy"),
                file);

            var output = CliTestSupport.RunCli(file);

            Assert.Contains("42", output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(directory);
        }
    }
}
