# MonacoRoslynCompletionProvider

Provides C# and Visual Basic intellisense (completion, hover, signature help, code check, formatting, go to definition, rename) for Monaco Editor using Roslyn.

## Features

- **Tab Completion**: Suggestions for methods, properties, classes, keywords, etc.
- **Hover Information**: XML documentation and signatures on hover.
- **Signature Help**: Parameter info when typing methods.
- **Code Check**: Live diagnostics (errors, warnings) as you type.
- **Dynamic Compilation**: Compiles code in-memory using Roslyn.
- **Visual Basic**: Send `"Language": "vb"` (or call `registerVbProvider()` in the browser) for the same features in VB.

## Performance

Editors send the whole buffer with every request, and several requests arrive per keystroke. Like OmniSharp and
csharp-ls keep open documents, each workspace keeps recent document versions:

- Requests with the same text share one parsed tree, compilation, diagnostics list and completion list
  (completion resolve no longer recomputes the list).
- A new version is applied as a text change to the closest cached version, so Roslyn re-parses incrementally.
- Diagnostics after an edit inside a method body re-analyze only that member and carry the rest over
  (`IncrementalDiagnostics`, checked against full compilation by a randomized test).
- Framework references are created once per process and shared by every workspace.
- The browser cancels stale requests, and completion skips trigger characters Roslyn would ignore.

`Benchmarks/` is a reproducible editor-like benchmark: `dotnet run -c Release --project Benchmarks`.

## Architecture

- **Core Library**: `MonacoRoslynCompletionProvider`
    - `CompletionService`: Main entry point, manages workspaces and handles requests.
    - `CompletionWorkspace`: Wraps Roslyn `AdhocWorkspace`.
    - `Providers`: Specific logic for completion, hover, etc.
- **Sample App**: `Sample` (ASP.NET Core Web API)
    - Exposes endpoints used by the frontend.
    - Serves the Monaco Editor frontend.

## Setup

1.  **Prerequisites**:
    -   .NET 8.0 SDK
    -   Node.js (for frontend dependencies)

2.  **Frontend Setup**:
    ```bash
    cd MonacoRoslynCompletionProvider/Sample/wwwroot
    npm install
    ```

3.  **Run Sample**:
    ```bash
    cd MonacoRoslynCompletionProvider/Sample
    dotnet run
    ```
    Open `http://localhost:5280` in your browser.

## Key Assumptions

- The backend runs on the same machine/network as the frontend access.
- Assemblies for reference are loaded from the machine running the backend.
- Security: the browser chooses which assemblies to reference. Set `CompletionServiceOptions.AllowedAssemblyDirectories`
  (the sample allows only the .NET runtime folder and its own folder; configure more under `Completion` in
  `appsettings.json`). Workspaces are bounded (`MaxWorkspaces`) and expire when idle (`WorkspaceIdleTimeout`), and
  request size can be capped (`MaxCodeLength`, `MaxAssembliesPerRequest`). Code is compiled but never executed;
  still, treat a public deployment with care (no authentication or rate limiting is included).

## Recent Refactoring

- **API Improvements**: Migrated to `MapPost` with typed requests and `[FromBody]`. Added global exception handling and logging.
- **Frontend**: Updated request handling to ensure correct content types.
- **Core Optimization**: Parallelized tab completion description fetching. Improved validation and logging.
- **Project Structure**: Unified target framework to .NET 8.0.
