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
    public void AsyncFor_TranslatesToAwaitForeach()
    {
        var code = Transpile(
            "async def run(stream):\n" +
            "    async for item in stream:\n" +
            "        Write(item)\n");

        Assert.Contains("await foreach (var item in stream) {", code);
    }

    [Fact]
    public void AsyncFor_IteratesAsyncStreams()
    {
        var output = Run(
            "class TestStreams {\n" +
            "    public static async IAsyncEnumerable<int> values() {\n" +
            "        await Task.Yield()\n" +
            "        yield return 42\n" +
            "    }\n" +
            "}\n" +
            "async for value in TestStreams.values():\n" +
            "    Write(value)\n");

        Assert.Contains("42", output);
    }

    [Fact]
    public void AsyncWith_TranslatesToAwaitUsing()
    {
        var code = Transpile(
            "async def run():\n" +
            "    async with await open_resource() as resource:\n" +
            "        Write(resource)\n");

        Assert.Contains("await using (var resource = await open_resource()) {", code);
    }

    [Fact]
    public void AsyncWith_DisposesResourceAtBlockExit()
    {
        var output = Run(
            "class TestResource : IAsyncDisposable {\n" +
            "    public ValueTask DisposeAsync() {\n" +
            "        Write(\"disposed\")\n" +
            "        return ValueTask.CompletedTask\n" +
            "    }\n" +
            "}\n" +
            "class TestResources {\n" +
            "    public static Task<TestResource> open_resource() {\n" +
            "        return Task.FromResult(new TestResource())\n" +
            "    }\n" +
            "}\n" +
            "async def run():\n" +
            "    async with await TestResources.open_resource() as resource:\n" +
            "        Write(\"inside\")\n" +
            "await run()\n");

        var insideIndex = output.IndexOf("inside", StringComparison.Ordinal);
        var disposedIndex = output.IndexOf("disposed", StringComparison.Ordinal);
        Assert.True(insideIndex >= 0);
        Assert.True(disposedIndex > insideIndex);
    }

    [Fact]
    public void AsyncGenerator_UsesAnnotatedYieldType()
    {
        var code = Transpile(
            "async def values() -> int:\n" +
            "    yield 42\n");

        Assert.Contains("async IAsyncEnumerable<int> values()", code);
        Assert.Contains("yield return 42;", code);
    }

    [Fact]
    public void AsyncGenerator_UsesDynamicWhenYieldTypeIsNotAnnotated()
    {
        var code = Transpile(
            "async def values():\n" +
            "    yield 42\n");

        Assert.Contains("async IAsyncEnumerable<dynamic> values()", code);
    }

    [Fact]
    public void AsyncGenerator_CanBeIterated()
    {
        var output = Run(
            "async def values() -> int:\n" +
            "    await Task.Yield()\n" +
            "    yield 42\n" +
            "async for value in values():\n" +
            "    Write(value)\n");

        Assert.Contains("42", output);
    }

    [Fact]
    public void AsyncLambda_CanBeAwaited()
    {
        var output = Run(
            "async def apply(callback: Func<int, int, Task<int>>) -> int:\n" +
            "    return await callback(40, 2)\n" +
            "async def run():\n" +
            "    transform = async lambda value, increment: await Task.FromResult(value + increment)\n" +
            "    Write(await transform(40, 2))\n" +
            "    Write(await apply(async lambda value, increment: await Task.FromResult(value + increment)))\n" +
            "await run()\n");

        var programOutput = output.Split("=== OutPut ===").Last();
        Assert.Equal(2, programOutput.Split("42", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void AsyncLambdaTextInsideStrings_IsPreserved()
    {
        var code = Transpile("Write(\"async lambda value: await transform(value)\")\n");

        Assert.Contains("\"async lambda value: await transform(value)\"", code);
        Assert.DoesNotContain("\"async (value) =>", code);
    }

    private static string Run(string source)
    {
        var directory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var file = Path.Combine(directory, "AsyncFeature.spy");
            File.WriteAllText(file, source);
            return CliTestSupport.RunCli(file);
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
