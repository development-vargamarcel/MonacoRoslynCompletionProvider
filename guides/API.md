# API Reference

The backend exposes several endpoints to support code completion and analysis.

## Endpoints

### Tab Completion
*   **URL**: `/completion/complete`
*   **Method**: `POST`
*   **Body**: `TabCompletionRequest`
    ```json
    {
      "Code": "string",
      "Position": int,
      "Assemblies": ["string"],
      "Language": "csharp | vb",
      "TriggerCharacter": "string (optional)"
    }
    ```
    `TriggerCharacter` mirrors LSP's `CompletionContext.triggerCharacter`: send the character that opened the list
    (e.g. `"."` or `" "`), or leave it out when the user asked for completion explicitly (Ctrl+Space). When it is set,
    the server returns an empty list if Roslyn would not open completion for that character (a space only does after
    `new`, `As`, ...).
*   **Response**: `TabCompletionResult[]`
    ```json
    [
      {
        "Suggestion": "string",
        "Description": "string",
        "Tag": "string",
        "SortText": "string",
        "FilterText": "string | null",
        "OffsetFrom": int,
        "OffsetTo": int,
        "InlineDescription": "string | null",
        "Preselect": bool
      }
    ]
    ```
    `OffsetFrom`/`OffsetTo` is the text the suggestion replaces; `SortText` keeps Roslyn's ordering.

### Completion Resolve
*   **URL**: `/completion/resolve`
*   **Method**: `POST`
*   **Body**: a completion request plus `"Suggestion": "string"`.
*   **Response**: one `TabCompletionResult` with `Description` filled in. The list computed for the matching
    completion request is reused, so resolving an item doesn't recompute the whole list.

### Hover Information
*   **URL**: `/completion/hover`
*   **Method**: `POST`
*   **Body**: `HoverInfoRequest`
    ```json
    {
      "Code": "string",
      "Position": int,
      "Assemblies": ["string"]
    }
    ```
*   **Response**: `HoverInfoResult`
    ```json
    {
      "Information": "string",
      "OffsetFrom": int,
      "OffsetTo": int
    }
    ```

### Signature Help
*   **URL**: `/completion/signature`
*   **Method**: `POST`
*   **Body**: `SignatureHelpRequest`
*   **Response**: `SignatureHelpResult`

### Format, Go to Definition, Rename
*   **URLs**: `/completion/format`, `/completion/definition`, `/completion/rename`
*   **Method**: `POST`
*   **Body**: `CodeFormatRequest` (optional `Start`/`End` range), `GoToDefinitionRequest`, `RenameRequest` (`NewName`).

### Code Check
*   **URL**: `/completion/codeCheck`
*   **Method**: `POST`
*   **Body**: `CodeCheckRequest`
*   **Response**: `CodeCheckResult[]`
    ```json
    [
      {
        "Id": "string",
        "Message": "string",
        "Keyword": "string",
        "Severity": int, // 1: Hint, 2: Info, 4: Warning, 8: Error (same values as monaco.MarkerSeverity)
        "OffsetFrom": int,
        "OffsetTo": int
      }
    ]
    ```

## Request Objects

All requests share common properties:
*   `Code`: The full source code of the file.
*   `Assemblies`: A list of assembly paths to reference. The server only accepts paths inside
    `CompletionServiceOptions.AllowedAssemblyDirectories` when that option is set (the sample sets it to the .NET
    runtime folder and the app folder); other paths get HTTP 400.
*   `Language`: `"csharp"` (default) or `"vb"`.

Requests requiring a cursor position (Completion, Hover, Signature) also include:
*   `Position`: The zero-based character offset of the cursor.

## Errors

Invalid input (a position outside the code, an invalid rename target, an unknown language, a disallowed assembly
path, too many assemblies or too much code) returns HTTP 400 with `{ "error": "..." }`.

## Server options

`CompletionService` takes a `CompletionServiceOptions`:

| Option | Default | Meaning |
| --- | --- | --- |
| `AllowedAssemblyDirectories` | null (any path) | Directories `Assemblies` may point into. Set it whenever a browser can reach the service. |
| `AssemblyFilter` | null | Extra check on the full path of each assembly. |
| `MaxAssembliesPerRequest` | 64 | Limit on `Assemblies` per request. |
| `MaxWorkspaces` | 16 | Workspaces (one per language + assembly set) kept; the least recently used is dropped. |
| `WorkspaceIdleTimeout` | 30 minutes | Unused workspaces are dropped after this. |
| `MaxDocumentsPerWorkspace` | 8 | Recent document versions kept for reuse and incremental updates. |
| `IncrementalDiagnostics` | true | Re-analyze only the edited member when an edit stays inside one method body. |
| `MaxCodeLength` | 0 (unlimited) | Maximum `Code` length in characters. |
