using Xunit;

namespace SharpThon.Tests;

public sealed class ImportErrorTests
{
    [Fact]
    public void MissingModule_ShowsSharpThonImportError()
    {
        var temporaryDirectory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(temporaryDirectory, "MissingImport.spy");
            File.WriteAllText(sourceFile, "import testnist\n");

            var output = CliTestSupport.RunCli(sourceFile);

            Assert.Contains("SharpThon Import Error", output);
            Assert.Contains("Line: 1", output);
            Assert.Contains("1 | import testnist", output);
            Assert.Contains("Imported module 'testnist.spy' not found.", output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(temporaryDirectory);
        }
    }

    [Fact]
    public void UnsupportedRequiredLibrary_ShowsImportContext()
    {
        var temporaryDirectory = CliTestSupport.CreateTemporaryDirectory();

        try
        {
            var sourceFile = Path.Combine(temporaryDirectory, "MissingLibrary.spy");
            File.WriteAllText(
                sourceFile,
                "value = 1\n" +
                "require missing_library\n");

            var output = CliTestSupport.RunCli(sourceFile);

            Assert.Contains("SharpThon Import Error", output);
            Assert.Contains("Line: 2", output);
            Assert.Contains("2 | require missing_library", output);
            Assert.Contains(
                "Required library 'missing_library' is not available.",
                output);
        }
        finally
        {
            CliTestSupport.DeleteDirectory(temporaryDirectory);
        }
    }
}
