# SharpThon for Visual Studio Code

فارسی: [README.fa.md](README.fa.md)

SharpThon language support for Visual Studio Code. The extension activates for
`.spy` files and connects to the .NET Language Server included in this repository.

## Features

### Editor experience

- TextMate syntax highlighting for language keywords, declarations, built-ins,
  primitive types, strings (including f-string interpolation), comments, operators,
  and numeric literals. Line comments use `#` by default; `//` remains supported.
- Semantic highlighting for declared functions, parameters, variables, classes,
  interfaces, built-in types, and built-in functions.
- Bracket matching, auto-closing pairs, indentation rules, and region folding.
- Snippets for functions, classes, control flow, exceptions, and output.

### Language intelligence

- Context-aware completion for keywords, declarations, built-ins, and type names.
- Import completion for sibling `.spy` modules and package folders, built-in
  `require` libraries and their public members, and common .NET namespaces after `using`.
- A completion action to add an inferred type annotation when an initializer's
  return type is known (for example, `result = get_number()` → `result: int = get_number()`).
- Hover information for signatures and triple-quoted docstrings on functions,
  classes, and imported modules.
- Signature help with parameter names and types.
- Go to Definition, Find All References, and document highlights within the active document.
- Rename unique function, class, and interface declarations within the active document.
- Document Outline / symbol list.
- Workspace symbol search across currently open SharpThon documents.
- Live parser diagnostics and conservative static type diagnostics.
- A Code Action to add an inferred type annotation when an initializer's return
  type is known. Place the cursor on the assignment and invoke **Quick Fix /
  Refactor** with `Ctrl+.`; for example, `result = Console.ReadLine()` can offer
  `result: str = Console.ReadLine()`.

### Static type diagnostics

The current checker reports common, confidently detectable issues:

- Passing an incompatible positional or named argument to a typed function parameter.
- Unknown, duplicated, missing, and excess function arguments.
- Assignability against simple union types such as `int | str` and `int | None`.
- Assigning an incompatible initializer or later reassignment to a typed or inferred variable.
- Using a default parameter value that conflicts with its annotation.
- Returning a value that conflicts with the declared return type.

For example, the following is reported because `False` is a boolean, not an integer:

```sharpthon
async def h(a: int) -> None:
    return None

await h(False)
```

The checker is deliberately conservative. Expressions whose types cannot be
resolved are treated as unknown instead of being reported as errors. This is
not yet a complete Pyright/Pylance-equivalent type checker. Cross-file symbol
resolution, flow-sensitive inference, full class/member typing, generic
constraints, and workspace-wide import indexing are still in development.

.NET metadata completion indexes public types in the runtime assemblies and
managed assemblies copied beside the language server. It does not yet resolve
every arbitrary project/package reference from a user's separate .NET project.

## Requirements

- Visual Studio Code 1.85 or newer.
- .NET 8 SDK or runtime to launch the Language Server.
- Node.js and npm only when building or packaging the VS Code extension.

## Install / develop

From this directory:

```sh
npm install
npm run compile
```

Open the repository root in VS Code. Use **Run and Debug → Run SharpThon
Extension** to launch the Extension Development Host, then open a `.spy` file.

By default, the extension starts the adjacent Language Server project:

```sh
dotnet run --project ../sharpton_cs/SharpThon.LSP/SharpThon.LSP.csproj --no-launch-profile
```

To use a prebuilt server, set `sharpthon.server.path` to an absolute path to
`SharpThon.LSP.dll` (it is launched with `dotnet`) or to a server executable.
Relative paths are resolved from the first workspace folder.

## Tests

Run the language server and compiler tests from the repository root:

```sh
dotnet test sharpton_cs/SharpThon.Tests/SharpThon.Tests.csproj
```

Compile the extension from this directory:

```sh
npm run compile
```

## Commands

- **SharpThon: Restart Language Server** — restart the language server.
- **SharpThon: Show Language Server Output** — open the SharpThon output channel.

## Versioning

The VS Code extension is versioned independently from the SharpThon language
and runtime. Its package version and release cycle do not need to match the
SharpThon compiler/runtime version.

## Roadmap

- Persistent workspace-wide and cross-file symbol indexing, including closed files.
- Workspace-wide import resolution and auto-import code actions (current import
  completion only scans sibling `.spy` modules and package folders).
- More complete type inference, scopes, class members, and generic typing.
- Scope-aware rename for local variables and parameters, plus additional refactorings.
- Code actions and quick fixes.
- Inlay hints and formatting.
- Workspace configuration and analysis performance improvements.

A debugger is intentionally outside the current extension scope.
