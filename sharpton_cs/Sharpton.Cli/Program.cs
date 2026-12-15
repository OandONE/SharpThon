using Sharpton.Core;

if (args.Length < 1)
{
    Console.WriteLine("Usage: sharpton <file.spy> [--transpile-only]");
    return 1;
}

var filepath = args[0];
var transpileOnly = args.Any(argument =>
    argument is "--transpile-only" or "--emit" or "--no-run");

if (!File.Exists(filepath))
{
    Console.WriteLine($"File not found: {filepath}");
    return 1;
}

// `dotnet run --project ...` sets the working directory to the project or
// repository root, so version.txt must be resolved relative to the binary.
var versionPath = Path.Combine(AppContext.BaseDirectory, "version.txt");
var version = File.Exists(versionPath)
    ? File.ReadAllText(versionPath).Trim()
    : "unknown";
Console.WriteLine($"SharpThon {version}");

var transpiler = new Transpiler();

(string Code, List<int> SourceLineNumbers) transpileResult;

try
{
    transpileResult = transpiler.TranspileFileWithMapping(filepath);
}
catch (SharpThonCircularImportException exception)
{
    PrintImportError(
        "SharpThon Circular Import Error",
        exception.SourceFile,
        exception.LineNumber,
        "Circular import detected:",
        $"Import chain: {string.Join(" -> ", exception.Cycle)}",
        filepath
    );
    return 1;
}
catch (SharpThonImportException exception)
{
    PrintImportError(
        "SharpThon Import Error",
        exception.SourceFile,
        exception.LineNumber,
        exception.Message,
        sourceFileFallback: filepath
    );
    return 1;
}
catch (SharpThonLibraryException exception)
{
    PrintImportError(
        "SharpThon Import Error",
        exception.SourceFile,
        exception.LineNumber,
        exception.Message,
        sourceFileFallback: filepath
    );
    return 1;
}

var csCode = transpileResult.Code;
var sourceLineNumbers = transpileResult.SourceLineNumbers;

var sourceLines = File.ReadAllLines(filepath);

var outputDir = Path.Combine(
    Path.GetDirectoryName(filepath)!,
    "__sharpthon__"
);

Directory.CreateDirectory(outputDir);

var csFile = Path.Combine(
    outputDir,
    Path.GetFileNameWithoutExtension(filepath) + ".cs"
);

File.WriteAllText(csFile, csCode);

Console.WriteLine($"✅ Generated: {csFile}");
Console.WriteLine("=== C# Code ===");
Console.WriteLine(csCode);

if (transpileOnly)
{
    Console.WriteLine("=== Transpile Only (program not executed) ===");
    return 0;
}

Console.WriteLine("=== OutPut ===");

// Create a temporary .NET project
var tempDir = Path.Combine(
    Path.GetTempPath(),
    "sharpthon_" + Guid.NewGuid().ToString("N")
);

Directory.CreateDirectory(tempDir);

var tempProject = Path.Combine(tempDir, "SharpThonTemp.csproj");
var tempProgram = Path.Combine(tempDir, "Program.cs");

var projectFile = """
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

</Project>
""";

File.WriteAllText(tempProject, projectFile);
File.WriteAllText(
    tempProgram,
    BuildMappedCSharp(
        csCode,
        sourceLineNumbers,
        filepath
    )
);

try
{
    var process = System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{tempProject}\" --no-launch-profile",
            WorkingDirectory = tempDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }
    );

    if (process == null)
    {
        Console.WriteLine("Failed to start .NET.");
        return 1;
    }

    var output = process.StandardOutput.ReadToEnd();
    var errors = process.StandardError.ReadToEnd();

    process.WaitForExit();

    if (!string.IsNullOrWhiteSpace(output))
    {
        var errorLines = output.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries
        );

        foreach (var errorLine in errorLines)
        {
            Console.WriteLine(errorLine);

            var match = System.Text.RegularExpressions.Regex.Match(
                errorLine,
                @"^(?<file>.+?)\((?<line>\d+),(?<column>\d+)\): error (?<error>.+)$"
            );

            if (!match.Success)
                continue;

            int reportedLine = int.Parse(match.Groups["line"].Value);
            int reportedColumn = int.Parse(match.Groups["column"].Value);
            string reportedFile = match.Groups["file"].Value;
            string errorMessage = match.Groups["error"].Value;

            int bracketIndex = errorMessage.IndexOf(" [");
            if (bracketIndex >= 0)
                errorMessage = errorMessage[..bracketIndex];

            string errorCode = "";

            var codeMatch = System.Text.RegularExpressions.Regex.Match(
                errorMessage,
                @"^(CS\d+):\s*(.*)$"
            );

            if (codeMatch.Success)
            {
                errorCode = codeMatch.Groups[1].Value;
                errorMessage = codeMatch.Groups[2].Value;
            }

            int sharpThonLine;

            bool pointsToSource =
                PathsReferToSameFile(reportedFile, filepath);

            if (pointsToSource)
            {
                sharpThonLine = reportedLine;
            }
            else if (reportedLine >= 1 &&
                     reportedLine <= sourceLineNumbers.Count)
            {
                sharpThonLine = sourceLineNumbers[reportedLine - 1];
            }
            else
            {
                continue;
            }

            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine();
            Console.WriteLine("=== SharpThon Error ===");
            Console.WriteLine();
            Console.WriteLine($"File: {filepath}");
            Console.WriteLine($"Line: {sharpThonLine}");

            PrintSourceLink(
                filepath,
                sharpThonLine,
                reportedColumn
            );

            if (sharpThonLine >= 1 && sharpThonLine <= sourceLines.Length)
            {
                Console.WriteLine();
                var sourceColumn = FindSourceColumn(
                    errorMessage,
                    sourceLines[sharpThonLine - 1],
                    reportedColumn
                );
                PrintSourceContext(
                    sharpThonLine,
                    sourceLines[sharpThonLine - 1],
                    sourceColumn
                );
            }

            Console.WriteLine();
            Console.WriteLine(errorMessage);

            if (!string.IsNullOrEmpty(errorCode))
                Console.WriteLine($"C# Error: {errorCode}");

            Console.WriteLine();
            Console.WriteLine("=======================");
            Console.WriteLine();
            Console.ResetColor();
        }
    }

    if (!string.IsNullOrWhiteSpace(errors))
    {
        PrintRuntimeError(
            errors,
            filepath,
            sourceLineNumbers,
            sourceLines
        );
    }

    return process.ExitCode;
}
finally
{
    try
    {
        Directory.Delete(tempDir, true);
    }
    catch
    {
        // Ignore cleanup errors.
    }
}

static void PrintRuntimeError(
    string standardError,
    string sourceFile,
    IReadOnlyList<int> sourceLineNumbers,
    IReadOnlyList<string> sourceLines)
{
    var exceptionMatch =
        System.Text.RegularExpressions.Regex.Match(
            standardError,
            @"Unhandled exception\.\s+(?<type>[\w.]+):\s*(?<message>[^\r\n]*)"
        );

    if (!exceptionMatch.Success)
    {
        Console.Error.WriteLine(standardError.TrimEnd());
        return;
    }

    int? sharpThonLine = null;

    // Runtime frames generated from the SharpThon source use #line
    // directives and therefore report the .spy file directly. Helper
    // functions (runtime/builtins) are mapped to line 1, so prefer the first
    // frame that points at a real user line.
    var sourceStackMatches =
        System.Text.RegularExpressions.Regex.Matches(
            standardError,
            @"(?<file>[^\r\n:]+\.spy):line\s+(?<line>\d+)"
        );

    var sourceLineCandidates = new List<int>();

    foreach (System.Text.RegularExpressions.Match match in sourceStackMatches)
    {
        if (int.TryParse(match.Groups["line"].Value, out var candidate))
            sourceLineCandidates.Add(candidate);
    }

    if (sourceLineCandidates.Count > 0)
    {
        sharpThonLine = sourceLineCandidates.FirstOrDefault(line => line != 1);

        if (sharpThonLine == 0)
            sharpThonLine = sourceLineCandidates[0];
    }
    else
    {
        var generatedLineMatches =
            System.Text.RegularExpressions.Regex.Matches(
                standardError,
                @"Program\.cs:line\s+(?<line>\d+)"
            );

        var generatedCandidates = new List<int>();

        foreach (System.Text.RegularExpressions.Match match in generatedLineMatches)
        {
            if (int.TryParse(match.Groups["line"].Value, out var generatedLine) &&
                generatedLine >= 1 &&
                generatedLine <= sourceLineNumbers.Count)
            {
                generatedCandidates.Add(sourceLineNumbers[generatedLine - 1]);
            }
        }

        if (generatedCandidates.Count > 0)
        {
            sharpThonLine = generatedCandidates.FirstOrDefault(line => line != 1);

            if (sharpThonLine == 0)
                sharpThonLine = generatedCandidates[0];
        }
    }

    var exceptionType = exceptionMatch.Groups["type"].Value;
    var shortExceptionType = exceptionType.Split('.').Last();
    var exceptionMessage = exceptionMatch.Groups["message"].Value.Trim();

    const string orange = "\x1b[1;38;2;255;165;0m";
    const string reset = "\x1b[0m";

    Console.WriteLine();
    Console.WriteLine($"{orange}=== SharpThon Runtime Error ==={reset}");
    Console.WriteLine();
    Console.WriteLine($"{orange}File: {sourceFile}{reset}");

    if (sharpThonLine.HasValue)
    {
        Console.WriteLine($"{orange}Line: {sharpThonLine.Value}{reset}");
        PrintSourceLink(sourceFile, sharpThonLine.Value);

        if (sharpThonLine.Value >= 1 &&
            sharpThonLine.Value <= sourceLines.Count)
        {
            Console.WriteLine();
            PrintSourceContext(
                sharpThonLine.Value,
                sourceLines[sharpThonLine.Value - 1],
                color: orange,
                reset: reset
            );
        }
    }
    else
    {
        Console.WriteLine($"{orange}Line: Unknown{reset}");
    }

    Console.WriteLine();
    Console.WriteLine(
        $"{orange}" +
        (string.IsNullOrEmpty(exceptionMessage)
            ? shortExceptionType
            : $"{shortExceptionType}: {exceptionMessage}") +
        $"{reset}"
    );
    Console.WriteLine();
    Console.WriteLine($"{orange}==============================={reset}");
    Console.WriteLine();
}

static void PrintImportError(
    string title,
    string sourceFile,
    int lineNumber,
    string message,
    string? detail = null,
    string? sourceFileFallback = null)
{
    var file = string.IsNullOrWhiteSpace(sourceFile)
        ? sourceFileFallback ?? sourceFile
        : sourceFile;

    Console.WriteLine();
    Console.WriteLine($"=== {title} ===");
    Console.WriteLine();
    Console.WriteLine($"File: {file}");
    Console.WriteLine($"Line: {lineNumber}");

    if (lineNumber >= 1 && File.Exists(file))
    {
        var sourceLines = File.ReadAllLines(file);
        if (lineNumber <= sourceLines.Length)
        {
            Console.WriteLine();
            PrintSourceContext(lineNumber, sourceLines[lineNumber - 1]);
        }
    }

    Console.WriteLine();
    Console.WriteLine(message);

    if (!string.IsNullOrWhiteSpace(detail))
    {
        Console.WriteLine();
        Console.WriteLine(detail);
    }

    Console.WriteLine("===============================");
    Console.WriteLine();
}

static void PrintSourceContext(
    int lineNumber,
    string sourceLine,
    int? column = null,
    string color = "",
    string reset = "")
{
    Console.WriteLine($"{color}  {lineNumber} | {sourceLine}{reset}");

    if (column is not int reportedColumn)
        return;

    var markerColumn = Math.Clamp(reportedColumn - 1, 0, sourceLine.Length);
    Console.WriteLine(
        $"{color}    | {new string(' ', markerColumn)}^{reset}"
    );
}

static int FindSourceColumn(
    string errorMessage,
    string sourceLine,
    int generatedColumn)
{
    var identifierMatch = System.Text.RegularExpressions.Regex.Match(
        errorMessage,
        @"'(?<identifier>[A-Za-z_][A-Za-z0-9_]*)'"
    );

    if (identifierMatch.Success)
    {
        var sourceIndex = sourceLine.IndexOf(
            identifierMatch.Groups["identifier"].Value,
            StringComparison.Ordinal
        );

        if (sourceIndex >= 0)
            return sourceIndex + 1;
    }

    return generatedColumn;
}

static string BuildMappedCSharp(
    string csCode,
    IReadOnlyList<int> sourceLineNumbers,
    string sourceFile)
{
    var lines = csCode.Split('\n');
    var escapedPath =
        Path.GetFullPath(sourceFile)
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"");

    var builder = new System.Text.StringBuilder();

    for (int i = 0; i < lines.Length; i++)
    {
        var sourceLine =
            i < sourceLineNumbers.Count
                ? sourceLineNumbers[i]
                : 1;

        builder.AppendLine(
            $"#line {sourceLine} \"{escapedPath}\""
        );
        builder.AppendLine(lines[i]);
    }

    builder.AppendLine("#line default");
    return builder.ToString();
}

static bool PathsReferToSameFile(
    string reportedFile,
    string sourceFile)
{
    try
    {
        return string.Equals(
            Path.GetFullPath(reportedFile.Trim()),
            Path.GetFullPath(sourceFile),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );
    }
    catch
    {
        return false;
    }
}

static void PrintSourceLink(
    string sourceFile,
    int line,
    int column = 1)
{
    var absolutePath = Path.GetFullPath(sourceFile);

    var uri =
        $"vscode://file/{Uri.EscapeDataString(absolutePath)}:{line}:{column}";

    Console.WriteLine(
        $"\u001b]8;;{uri}\u0007" +
        $"🔗 Open source line {line}" +
        $"\u001b]8;;\u0007"
    );
}
