# SharpThon for Visual Studio Code

Language support for SharpThon .spy files, with editor grammar, snippets, and
the SharpThon Language Server.

## Current features

- Syntax highlighting for SharpThon keywords, declarations, built-ins, types,
  strings, comments, operators, and numeric literals.
- Bracket matching, auto-closing pairs, indentation rules, and region folding.
- Function, class, control-flow, exception, and output snippets.
- Language Server integration for completion, hover information, and diagnostics.
- Commands to restart the Language Server and inspect its output.

The language server is under active development. Semantic completion,
go-to-definition, references, rename, formatting, and code actions require
reliable symbol and type information and are not claimed as implemented here.
The extension does not currently provide a debugger.

## Development

From this directory, install dependencies and compile the extension:

```sh
npm install
npm run compile
```

Open the repository root in VS Code, then launch **Run SharpThon Extension**
from the Run and Debug view. The Extension Development Host opens with the
repository as its workspace. Open a .spy file to activate the extension.

The extension starts the adjacent server project by default:

```sh
dotnet run --project ../sharpton_cs/SharpThon.LSP/SharpThon.LSP.csproj --no-launch-profile
```

The Language Server currently targets .NET 8. Install the matching .NET runtime
or SDK to run it. To use a prebuilt server, set sharpthon.server.path to an
absolute path to SharpThon.LSP.dll (executed by dotnet) or a server executable.
Relative paths are resolved from the first workspace folder.

## Versioning

The VS Code extension has its own version and release cycle, independent of
the SharpThon language/runtime version.


## Semantic language features

The Language Server provides document-local semantic editor features:

- Type-aware completion after parameter and variable annotations.
- Suggestions for declared functions, classes and variables, plus built-in types,
  functions and language keywords.
- Hover information for declared symbols and built-in functions.
- Signature help while entering function arguments.
- Go to Definition and Find All References within the active document.

The current semantic index is document-scoped. Workspace-wide indexing,
cross-file resolution, flow-sensitive type analysis, rename and code actions
remain future work. This is an incremental foundation, not a claim of
Pyright/Pylance-level type checking.
