namespace Auth.Api.Infrastructure;

/// <summary>RFC 9457 problem responses with the stable `urn:pptrade:problem:*` types of contracts/openapi/common.yaml. Never carries a secret.</summary>
public static class Problems
{
    public static IResult Validation(HttpContext http, Dictionary<string, string[]> errors) =>
        Results.Problem(
            type: "urn:pptrade:problem:validation",
            title: "The request is not valid",
            statusCode: StatusCodes.Status400BadRequest,
            detail: "One or more fields are invalid.",
            instance: http.Request.Path,
            extensions: new Dictionary<string, object?> { ["errors"] = errors });

    public static IResult Conflict(HttpContext http, string type, string title) =>
        Results.Problem(type: type, title: title, statusCode: StatusCodes.Status409Conflict, instance: http.Request.Path);

    public static IResult NotFound(HttpContext http, string type, string title) =>
        Results.Problem(type: type, title: title, statusCode: StatusCodes.Status404NotFound, instance: http.Request.Path);

    public static IResult Unauthorized(HttpContext http, string type, string title) =>
        Results.Problem(type: type, title: title, statusCode: StatusCodes.Status401Unauthorized, instance: http.Request.Path);

    public static IResult Forbidden(HttpContext http) =>
        Results.Problem(type: "urn:pptrade:problem:forbidden", title: "You are not allowed to do this", statusCode: StatusCodes.Status403Forbidden, instance: http.Request.Path);

    /// <summary>Too many password hashes are running at once (HashGate): the caller may retry shortly.</summary>
    public static IResult Busy(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "2";
        return Results.Problem(type: "urn:pptrade:problem:too-many-requests", title: "Too many requests", statusCode: StatusCodes.Status429TooManyRequests, instance: http.Request.Path);
    }

    public static IResult Internal(HttpContext http) =>
        Results.Problem(type: "urn:pptrade:problem:internal", title: "Something went wrong", statusCode: StatusCodes.Status500InternalServerError, instance: http.Request.Path);

    public static async Task TooManyRequestsAsync(HttpContext http, TimeSpan retryAfter)
    {
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Results.Problem(
            type: "urn:pptrade:problem:too-many-requests",
            title: "Too many requests",
            statusCode: StatusCodes.Status429TooManyRequests,
            instance: http.Request.Path).ExecuteAsync(http);
    }
}
