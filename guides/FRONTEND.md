# Frontend Integration

To use the completion provider in your web application, include the `csharpLanguageProvider.js` file and register the provider.

## Usage

1.  **Include the script**:
    ```html
    <script src="csharpLanguageProvider.js"></script>
    ```

2.  **Initialize Monaco Editor**:
    ```javascript
    require.config({ paths: { 'vs': 'https://cdnjs.cloudflare.com/ajax/libs/monaco-editor/0.44.0/min/vs' }});
    require(['vs/editor/editor.main'], function() {
        // Register the provider
        registerCsharpProvider();

        // Or with specific assemblies:
        // registerCsharpProvider(["/path/to/assembly.dll"]);

        var editor = monaco.editor.create(document.getElementById('container'), {
            value: [
                'using System;',
                'public class Class1 {',
                '    public void Test() {',
                '        Console.WriteLine("Hello World");',
                '    }',
                '}'
            ].join('\n'),
            language: 'csharp'
        });
    });
    ```

## Visual Basic

Register the same provider for Monaco's `vb` language. Both providers can be active at once; each validates only
models of its own language.

```javascript
const csharp = registerCsharpProvider();
const vb = registerVbProvider();
```

## Cancellation

Every request is tied to Monaco's cancellation token. When Monaco drops a request (the user kept typing, moved the
mouse away, closed the suggestion list), the HTTP request is aborted and the server stops working on it. Validation
requests are cancelled the same way when the text changes again.

## Customization

The `registerCsharpProvider` function accepts an optional array of assembly paths. These paths are sent to the backend with every request, allowing the Roslyn workspace to include references to external libraries.

```javascript
registerCsharpProvider(["/libs/MyLibrary.dll", "/libs/AnotherLib.dll"]);
```

The server must allow those paths: in the sample, add their folder to `Completion:AllowedAssemblyDirectories` in
`appsettings.json`. Paths outside the allowed folders are rejected with HTTP 400.
