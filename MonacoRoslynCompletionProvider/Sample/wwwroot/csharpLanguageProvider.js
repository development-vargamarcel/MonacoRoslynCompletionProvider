
/**
 * Connects Monaco to the Roslyn completion service for one language ("csharp" or "vb").
 *
 * Like an LSP client (e.g. monaco-languageclient), every request honours Monaco's cancellation token: when Monaco
 * drops a stale request (the user kept typing, moved the mouse, closed the widget) the HTTP request is aborted, so the
 * server stops working on it instead of computing results nobody will see.
 */
class CSharpLanguageProvider {
    constructor(assemblies = [], baseUrl = '/completion', languageId = 'csharp') {
        this.assemblies = assemblies;
        this.baseUrl = baseUrl;
        this.languageId = languageId;
        this.pendingRequests = 0;
        this.disposables = [];
        this.mapTagToKind = {
            'Class': monaco.languages.CompletionItemKind.Class,
            'Delegate': monaco.languages.CompletionItemKind.Function,
            'Enum': monaco.languages.CompletionItemKind.Enum,
            'EnumMember': monaco.languages.CompletionItemKind.EnumMember,
            'Event': monaco.languages.CompletionItemKind.Event,
            'ExtensionMethod': monaco.languages.CompletionItemKind.Method,
            'Field': monaco.languages.CompletionItemKind.Field,
            'Interface': monaco.languages.CompletionItemKind.Interface,
            'Keyword': monaco.languages.CompletionItemKind.Keyword,
            'Local': monaco.languages.CompletionItemKind.Variable,
            'Method': monaco.languages.CompletionItemKind.Method,
            'Module': monaco.languages.CompletionItemKind.Module,
            'Namespace': monaco.languages.CompletionItemKind.Module,
            'Operator': monaco.languages.CompletionItemKind.Operator,
            'Parameter': monaco.languages.CompletionItemKind.Variable,
            'Property': monaco.languages.CompletionItemKind.Property,
            'RangeVariable': monaco.languages.CompletionItemKind.Variable,
            'Reference': monaco.languages.CompletionItemKind.Reference,
            'Structure': monaco.languages.CompletionItemKind.Struct,
            'TypeParameter': monaco.languages.CompletionItemKind.TypeParameter,
            'Snippet': monaco.languages.CompletionItemKind.Snippet,
            'Constant': monaco.languages.CompletionItemKind.Constant
        };
    }

    /**
     * Sends a request to the backend.
     * @param {string} endpoint - The API endpoint (relative to baseUrl).
     * @param {object} request - The request body.
     */
    async sendRequest(endpoint, request, token) {
        if (token && token.isCancellationRequested) return null;
        const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
        const subscription = token && controller ? token.onCancellationRequested(() => controller.abort()) : null;
        try {
            // Trigger loading event (can be hooked into UI later). A counter keeps the indicator
            // visible until the last of several overlapping requests has finished.
            this.pendingRequests++;
            this.onLoading(true);
            request.Language = this.languageId;
            const response = await axios.post(`${this.baseUrl}/${endpoint}`, request,
                controller ? { signal: controller.signal } : undefined);
            if (token && token.isCancellationRequested) return null;
            return response;
        } catch (error) {
            if ((controller && controller.signal.aborted) || (axios.isCancel && axios.isCancel(error))) {
                return null; // cancelled on purpose: not an error
            }
            console.warn(`Failed to perform request: ${endpoint}`, error);
            this.onError(`Request failed: ${endpoint}`);
            return null;
        } finally {
            if (subscription) subscription.dispose();
            this.pendingRequests = Math.max(0, this.pendingRequests - 1);
            this.onLoading(this.pendingRequests > 0);
        }
    }

    /**
     * Placeholder for loading state change.
     * @param {boolean} isLoading
     */
    onLoading(isLoading) {}

    /**
     * Placeholder for error reporting.
     * @param {string} message
     */
    onError(message) {}

    /**
     * Registers all providers with Monaco.
     */
    register() {
        const lang = this.languageId;
        const add = (d) => this.disposables.push(d);

        add(monaco.languages.registerCompletionItemProvider(lang, {
            // The server asks Roslyn whether a trigger character should open the list (a space only does after
            // "new", "As", ...), so these can stay broad without flooding the editor.
            triggerCharacters: [".", " ", "<", "("],
            provideCompletionItems: (model, position, context, token) => this.provideCompletionItems(model, position, context, token),
            resolveCompletionItem: (item, token) => this.resolveCompletionItem(item, token)
        }));

        add(monaco.languages.registerSignatureHelpProvider(lang, {
            signatureHelpTriggerCharacters: ["("],
            signatureHelpRetriggerCharacters: [","],
            provideSignatureHelp: (model, position, token, context) => this.provideSignatureHelp(model, position, token, context)
        }));

        add(monaco.languages.registerHoverProvider(lang, {
            provideHover: (model, position, token) => this.provideHover(model, position, token)
        }));

        add(monaco.languages.registerDocumentFormattingEditProvider(lang, {
            provideDocumentFormattingEdits: (model, options, token) => this.provideDocumentFormattingEdits(model, options, token)
        }));

        add(monaco.languages.registerDocumentRangeFormattingEditProvider(lang, {
            provideDocumentRangeFormattingEdits: (model, range, options, token) => this.provideDocumentRangeFormattingEdits(model, range, options, token)
        }));

        add(monaco.languages.registerDefinitionProvider(lang, {
            provideDefinition: (model, position, token) => this.provideDefinition(model, position, token)
        }));

        add(monaco.languages.registerRenameProvider(lang, {
            provideRenameEdits: (model, position, newName, token) => this.provideRenameEdits(model, position, newName, token)
        }));

        // Validate models of this language only, including ones that already exist or switch language later.
        add(monaco.editor.onDidCreateModel((model) => this.setupValidation(model)));
        for (const model of monaco.editor.getModels()) {
            this.setupValidation(model);
        }
    }

    /** Unregisters every provider and stops validating. */
    dispose() {
        for (const d of this.disposables.splice(0)) {
            try { d.dispose(); } catch (e) { /* already disposed */ }
        }
    }

    async provideRenameEdits(model, position, newName, token) {
        let request = {
            Code: model.getValue(),
            Position: model.getOffsetAt(position),
            NewName: newName,
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("rename", request, token);

        if (resultQ && resultQ.data && resultQ.data.changesInDocument) {
            let edits = [];
            for (let change of resultQ.data.changesInDocument) {
                let posStart = model.getPositionAt(change.offsetFrom);
                let posEnd = model.getPositionAt(change.offsetTo);
                edits.push({
                    resource: model.uri,
                    versionId: model.getVersionId(),
                    textEdit: {
                        range: {
                            startLineNumber: posStart.lineNumber,
                            startColumn: posStart.column,
                            endLineNumber: posEnd.lineNumber,
                            endColumn: posEnd.column
                        },
                        text: change.newText
                    }
                });
            }

            return {
                edits: edits
            };
        }

        return {
            edits: [],
            rejectReason: "This element can't be renamed."
        };
    }

    async provideDefinition(model, position, token) {
        let request = {
            Code: model.getValue(),
            Position: model.getOffsetAt(position),
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("definition", request, token);

        if (resultQ && resultQ.data && resultQ.data.definitions) {
            let definitions = [];
            for (let def of resultQ.data.definitions) {
                let posStart = model.getPositionAt(def.offsetFrom);
                let posEnd = model.getPositionAt(def.offsetTo);
                definitions.push({
                    uri: model.uri, // Assuming definitions are in the same file for now
                    range: {
                        startLineNumber: posStart.lineNumber,
                        startColumn: posStart.column,
                        endLineNumber: posEnd.lineNumber,
                        endColumn: posEnd.column
                    }
                });
            }
            return definitions;
        }

        return [];
    }

    async provideDocumentFormattingEdits(model, options, token) {
        let request = {
            Code: model.getValue(),
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("format", request, token);
        return this.mapFormatEdits(model, resultQ);
    }

    async provideDocumentRangeFormattingEdits(model, range, options, token) {
        let request = {
            Code: model.getValue(),
            Start: model.getOffsetAt(range.getStartPosition()),
            End: model.getOffsetAt(range.getEndPosition()),
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("format", request, token);
        return this.mapFormatEdits(model, resultQ);
    }

    mapFormatEdits(model, resultQ) {
        if (resultQ && resultQ.data && resultQ.data.length > 0) {
            let elem = resultQ.data[0]; // Format document usually returns one 'CodeActionResult' with multiple changes
            if (elem.changesInDocument) {
                let edits = [];
                for (let change of elem.changesInDocument) {
                    let posStart = model.getPositionAt(change.offsetFrom);
                    let posEnd = model.getPositionAt(change.offsetTo);
                    edits.push({
                        range: {
                            startLineNumber: posStart.lineNumber,
                            startColumn: posStart.column,
                            endLineNumber: posEnd.lineNumber,
                            endColumn: posEnd.column
                        },
                        text: change.newText
                    });
                }
                return edits;
            }
        }
        return [];
    }

    async provideCompletionItems(model, position, context, token) {
        let suggestions = [];

        let request = {
            Code: model.getValue(),
            Position: model.getOffsetAt(position),
            Assemblies: this.assemblies
        };
        // LSP-style completion context: lets the server skip characters Roslyn wouldn't complete on.
        if (context && context.triggerKind === monaco.languages.CompletionTriggerKind.TriggerCharacter && context.triggerCharacter) {
            request.TriggerCharacter = context.triggerCharacter;
        }

        let resultQ = await this.sendRequest("complete", request, token);

        if (resultQ && resultQ.data) {
            const word = model.getWordUntilPosition(position);
            const defaultRange = new monaco.Range(position.lineNumber, word.startColumn, position.lineNumber, word.endColumn);
            for (let elem of resultQ.data) {
                let kind = monaco.languages.CompletionItemKind.Function;
                if (elem.tag && this.mapTagToKind[elem.tag]) {
                    kind = this.mapTagToKind[elem.tag];
                }
                // Replace exactly the span Roslyn computed (e.g. includes "@" or the text after the caret).
                let range = defaultRange;
                if (typeof elem.offsetFrom === 'number' && typeof elem.offsetTo === 'number' && elem.offsetTo >= request.Position) {
                    const start = model.getPositionAt(elem.offsetFrom);
                    const end = model.getPositionAt(elem.offsetTo);
                    if (start.lineNumber === position.lineNumber && end.lineNumber === position.lineNumber) {
                        range = new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column);
                    }
                }
                const item = {
                    label: {
                        label: elem.suggestion,
                        detail: elem.inlineDescription ? ` ${elem.inlineDescription}` : undefined,
                        description: elem.description || ""
                    },
                    kind: kind,
                    insertText: elem.suggestion,
                    range: range,
                    // Store context for resolve
                    _roslynContext: {
                        Code: request.Code,
                        Position: request.Position,
                        Assemblies: this.assemblies,
                        Suggestion: elem.suggestion,
                        TriggerCharacter: request.TriggerCharacter // lets the server reuse the cached list
                    }
                };
                if (elem.sortText) item.sortText = elem.sortText;
                if (elem.filterText) item.filterText = elem.filterText;
                if (elem.preselect) item.preselect = true;
                suggestions.push(item);
            }
        }

        return { suggestions: suggestions };
    }

    async resolveCompletionItem(item, token) {
        let context = item._roslynContext;
        if (!context) return item;

        let request = {
            Code: context.Code,
            Position: context.Position,
            Assemblies: context.Assemblies,
            Suggestion: context.Suggestion,
            TriggerCharacter: context.TriggerCharacter
        };

        let resultQ = await this.sendRequest("resolve", request, token);

        if (resultQ && resultQ.data && resultQ.data.description) {
            if (typeof item.label === 'string') {
                item.label = {
                    label: item.label,
                    description: resultQ.data.description
                };
            } else {
                item.label.description = resultQ.data.description;
            }
            item.documentation = resultQ.data.description;
        }

        return item;
    }

    async provideSignatureHelp(model, position, token, context) {
        let request = {
            Code: model.getValue(),
            Position: model.getOffsetAt(position),
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("signature", request, token);
        if (!resultQ || !resultQ.data) return;

        let signatures = [];
        if (resultQ.data.signatures) {
            for (let signature of resultQ.data.signatures) {
                let params = [];
                if (signature.parameters) {
                    for (let param of signature.parameters) {
                        params.push({
                            label: param.label,
                            documentation: param.documentation ?? ""
                        });
                    }
                }

                signatures.push({
                    label: signature.label,
                    documentation: signature.documentation ?? "",
                    parameters: params,
                });
            }
        }

        return {
            value: {
                signatures: signatures,
                activeParameter: resultQ.data.activeParameter,
                activeSignature: resultQ.data.activeSignature
            },
            dispose: () => { }
        };
    }

    async provideHover(model, position, token) {
        let request = {
            Code: model.getValue(),
            Position: model.getOffsetAt(position),
            Assemblies: this.assemblies
        };

        let resultQ = await this.sendRequest("hover", request, token);

        if (resultQ && resultQ.data) {
            let posStart = model.getPositionAt(resultQ.data.offsetFrom);
            let posEnd = model.getPositionAt(resultQ.data.offsetTo);

            return {
                range: new monaco.Range(posStart.lineNumber, posStart.column, posEnd.lineNumber, posEnd.column),
                contents: [
                    { value: resultQ.data.information }
                ]
            };
        }

        return null;
    }

    setupValidation(model) {
        // Every model is tracked (its language can change later), but only models of this provider's language are
        // validated. State is kept per model so several editors don't cancel each other's validation, and a slow,
        // outdated response can't overwrite the markers of newer content.
        if (!this.validatedModels) this.validatedModels = new WeakSet();
        if (this.validatedModels.has(model)) return;
        this.validatedModels.add(model);

        const owner = `roslyn-${this.languageId}`;
        let validationHandle = null;
        let validationRun = 0;
        let inFlight = null; // cancellation source of the request still running, if any

        const isMine = () => !model.isDisposed() && model.getLanguageId() === this.languageId;

        const cancelInFlight = () => {
            if (inFlight) {
                inFlight.cancel();
                inFlight = null;
            }
        };

        const validate = async () => {
            if (!isMine()) return;
            const run = ++validationRun;
            cancelInFlight();
            const source = new monaco.CancellationTokenSource();
            inFlight = source;
            let request = {
                Code: model.getValue(),
                Assemblies: this.assemblies
            };

            let resultQ = await this.sendRequest("codeCheck", request, source.token);
            if (inFlight === source) inFlight = null;
            source.dispose();

            if (run !== validationRun || !isMine() || !resultQ) {
                return;
            }

            let markers = [];
            if (resultQ.data) {
                for (let elem of resultQ.data) {
                    let posStart = model.getPositionAt(elem.offsetFrom);
                    let posEnd = model.getPositionAt(elem.offsetTo);
                    markers.push({
                        severity: elem.severity, // CodeCheckSeverity values match monaco.MarkerSeverity
                        startLineNumber: posStart.lineNumber,
                        startColumn: posStart.column,
                        endLineNumber: posEnd.lineNumber,
                        endColumn: posEnd.column,
                        message: elem.message,
                        code: elem.id
                    });
                }
            }
            monaco.editor.setModelMarkers(model, owner, markers);

            // Notify validation complete (can be hooked into UI)
            this.onValidationComplete(markers, model);
        };

        const schedule = (delay) => {
            validationRun++; // invalidate any request still in flight
            cancelInFlight();
            clearTimeout(validationHandle);
            validationHandle = setTimeout(() => validate(), delay);
        };

        const subscriptions = [
            model.onWillDispose(() => {
                clearTimeout(validationHandle);
                cancelInFlight();
            }),
            model.onDidChangeContent(() => {
                if (!isMine()) return;
                // Keep the old markers until the new ones arrive (they're shifted with the text by Monaco), so
                // squiggles don't flicker on every keystroke.
                schedule(500);
            }),
            model.onDidChangeLanguage(() => {
                if (isMine()) {
                    schedule(0);
                } else {
                    validationRun++;
                    cancelInFlight();
                    clearTimeout(validationHandle);
                    monaco.editor.setModelMarkers(model, owner, []);
                }
            })
        ];
        this.disposables.push({ dispose: () => subscriptions.forEach(s => s.dispose()) });

        // Initial validation
        validate();
    }

    /**
     * Placeholder for validation complete event.
     * @param {Array} markers
     * @param {object} model the validated Monaco model
     */
    onValidationComplete(markers, model) {}
}

// Global instance for convenience and backward compatibility
var csharpProviderInstance;

function registerCsharpProvider(assemblies = [], baseUrl = '/completion') {
    csharpProviderInstance = new CSharpLanguageProvider(assemblies, baseUrl, 'csharp');
    csharpProviderInstance.register();
    return csharpProviderInstance;
}

/**
 * Registers Roslyn IntelliSense for Visual Basic models (Monaco language id "vb").
 */
function registerVbProvider(assemblies = [], baseUrl = '/completion') {
    const provider = new CSharpLanguageProvider(assemblies, baseUrl, 'vb');
    provider.register();
    return provider;
}
