using Microsoft.AspNetCore.Mvc;
using MonacoRoslynCompletionProvider;
using MonacoRoslynCompletionProvider.Api;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// The browser chooses which assemblies to reference, so only allow paths from known directories (by default the
// .NET runtime and this app's own folder) instead of any file on the server. Override in appsettings.json under
// "Completion" (see CompletionServiceOptions for every setting).
var completionOptions = new CompletionServiceOptions { MaxCodeLength = 4_000_000 };
builder.Configuration.GetSection("Completion").Bind(completionOptions);
completionOptions.AllowedAssemblyDirectories = new[]
    {
        Path.GetDirectoryName(typeof(object).Assembly.Location)!,
        AppContext.BaseDirectory
    }
    .Concat(builder.Configuration.GetSection("Completion:AllowedAssemblyDirectories").Get<string[]>() ?? Array.Empty<string>())
    .ToList();
builder.Services.AddSingleton<ICompletionService>(sp =>
    new CompletionService(sp.GetRequiredService<ILogger<CompletionService>>(), completionOptions));
builder.Logging.ClearProviders();
builder.Logging.AddConsole();

var app = builder.Build();

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        var exceptionHandlerPathFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();

        var error = exceptionHandlerPathFeature?.Error;

        // The client went away (e.g. Monaco cancelled a stale completion request): nothing to report.
        if (error is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        // Invalid input (bad position, bad format range, invalid rename target name, malformed JSON) is the caller's fault.
        if (error is ArgumentException || error is BadHttpRequestException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = error.Message });
            return;
        }

        if (error != null)
        {
            logger.LogError(error, "Unhandled exception occurred.");
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = "An unexpected error occurred." });
    });
});

// Translate expected failures into proper responses before they reach the exception handler
// (which would log them as unhandled errors).
var completion = app.MapGroup("/completion").AddEndpointFilter(async (context, next) =>
{
    try
    {
        return await next(context);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
    {
        // The client cancelled (e.g. Monaco dropped a stale completion request).
        return Results.Empty;
    }
});

completion.MapPost("/complete", async ([FromBody] TabCompletionRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetTabCompletion(request, cancellationToken);
});

completion.MapPost("/resolve", async ([FromBody] CompletionResolveRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetCompletionResolve(request, cancellationToken);
});

completion.MapPost("/signature", async ([FromBody] SignatureHelpRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetSignatureHelp(request, cancellationToken);
});

completion.MapPost("/hover", async ([FromBody] HoverInfoRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetHoverInformation(request, cancellationToken);
});

completion.MapPost("/codeCheck", async ([FromBody] CodeCheckRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetCodeCheckResults(request, cancellationToken);
});

completion.MapPost("/format", async ([FromBody] CodeFormatRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetCodeFormatting(request, cancellationToken);
});

completion.MapPost("/definition", async ([FromBody] GoToDefinitionRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetGoToDefinition(request, cancellationToken);
});

completion.MapPost("/rename", async ([FromBody] RenameRequest request, ICompletionService completionService, CancellationToken cancellationToken) =>
{
    return await completionService.GetRename(request, cancellationToken);
});

app.UseFileServer();

app.Run();
