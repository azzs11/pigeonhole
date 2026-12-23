using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;

namespace Relay.Api;

internal static class ProblemDetailsDefaults
{
    public static void AddTraceId(ProblemDetailsContext context) =>
        context.ProblemDetails.Extensions["traceId"] = Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
}

/// <summary>
/// The single place unexpected exceptions become responses: RFC 9457 ProblemDetails
/// with a trace id and never the exception text.
/// </summary>
internal sealed partial class UnhandledExceptionHandler(
    IProblemDetailsService problemDetails, ILogger<UnhandledExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            BadHttpRequestException bad => (bad.StatusCode, "The request could not be read."),
            _ when IsNulCharacter(exception) => (StatusCodes.Status400BadRequest, "Text must not contain NUL (U+0000) characters."),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred."),
        };

        if (status >= 500)
        {
            LogUnhandled(logger, exception);
        }

        httpContext.Response.StatusCode = status;
        // False only when the client accepts no JSON; the status alone is still the right answer.
        await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = { Status = status, Title = title },
        });
        return true;
    }

    /// <summary>
    /// PostgreSQL text cannot hold U+0000, the only character .NET accepts and it refuses. Checking here
    /// covers every field and query parameter, including ones without a validator of their own.
    /// </summary>
    private static bool IsNulCharacter(Exception exception) =>
        (exception as PostgresException ?? exception.InnerException as PostgresException)?.SqlState
            is PostgresErrorCodes.CharacterNotInRepertoire // text columns
            or PostgresErrorCodes.UntranslatableCharacter; // jsonb columns

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception")]
    private static partial void LogUnhandled(ILogger logger, Exception exception);
}
