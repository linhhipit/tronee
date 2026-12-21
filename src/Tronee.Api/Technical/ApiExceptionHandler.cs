using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Technical;

internal static class RequestTrace
{
    public static string Id(HttpContext context) =>
        Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
}

internal sealed class ApiExceptionHandler(IProblemDetailsService problemDetails, ILogger<ApiExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        logger.LogError("Unhandled request exception of type {ExceptionType}", exception.GetType().FullName);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        if (PropertyEndpoints.OwnsPath(context.Request.Path))
        {
            await PropertyEndpoints.FrameworkProblem(StatusCodes.Status500InternalServerError).ExecuteAsync(context);
            return true;
        }
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "An unexpected error occurred."
        };

        if (!await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problem
        }))
        {
            problem.Extensions["traceId"] = RequestTrace.Id(context);
            await Results.Problem(problem).ExecuteAsync(context);
        }

        return true;
    }
}
