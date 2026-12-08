namespace VideoPublisher;

/// <summary>Safe RFC 9457 problem details; never contains credentials or upstream response bodies.</summary>
public sealed record ApiProblem(string Type, string Title, int Status, string Detail, string TraceId);

public sealed class ApiFault(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal static class ApiErrors
{
    public static Task WriteAsync(HttpContext context, int status, string code, string detail, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ApiProblem("about:blank", code, status, detail, context.TraceIdentifier),
            ApiJsonContext.Default.ApiProblem, "application/problem+json", cancellationToken);
    }

    public static string Required(string? value, string name, int maximum = 4096)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl))
            throw new ApiFault(400, "invalid_parameter", $"{name} is required and must be at most {maximum} characters without control characters.");
        return value;
    }
}