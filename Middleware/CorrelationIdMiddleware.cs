using Serilog.Context;

namespace SRAAS.Api.Middleware;

/// <summary>
/// Assigns or propagates a safe X-Correlation-Id header and enriches Serilog LogContext per request.
/// </summary>
public class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";
    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = ResolveCorrelationId(context.Request.Headers[HeaderName].FirstOrDefault());
        context.TraceIdentifier = correlationId;

        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await _next(context);
        }
    }

    public static string ResolveCorrelationId(string? incoming)
    {
        if (!string.IsNullOrWhiteSpace(incoming) &&
            incoming.Length <= 64 &&
            incoming.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.'))
        {
            return incoming;
        }

        return Guid.NewGuid().ToString("N");
    }
}
