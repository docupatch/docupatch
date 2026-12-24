using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>
/// Centralized error formatting for consistent MCP responses.
/// Implements error response format per REWRITE_PLAN.md section 1.7.
/// </summary>
public static class ErrorFormatter
{
    /// <summary>
    /// Formats a DocuPatchException for MCP response output.
    /// </summary>
    public static string Format(DocuPatchException ex)
    {
        return ex.ToFormattedString();
    }

    /// <summary>
    /// Formats a generic exception for MCP response output.
    /// </summary>
    public static string Format(Exception ex)
    {
        return $"✗ [INTERNAL_ERROR] {ex.Message}\n  This is an unexpected error. Please report if it persists.";
    }

    /// <summary>
    /// Formats an error with structured context.
    /// </summary>
    public static string Format(string errorCode, string message, string? suggestion = null, 
        Dictionary<string, object>? context = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"✗ [{errorCode}] {message}");
        
        if (suggestion != null)
        {
            sb.AppendLine($"  Suggestion: {suggestion}");
        }
        
        if (context != null)
        {
            foreach (var (key, value) in context)
            {
                if (value is IEnumerable<string> list)
                {
                    sb.AppendLine($"  {key}: {string.Join(", ", list.Take(10))}");
                }
                else if (value != null)
                {
                    sb.AppendLine($"  {key}: {value}");
                }
            }
        }
        
        return sb.ToString();
    }

    /// <summary>
    /// Creates a JSON-serializable error response object.
    /// </summary>
    public static ErrorResponse ToErrorResponse(DocuPatchException ex)
    {
        return new ErrorResponse
        {
            Code = ex.ErrorCode,
            Message = ex.Message,
            Suggestion = ex.Suggestion,
            Context = ex.Context
        };
    }

    /// <summary>
    /// Creates a JSON-serializable error response object from a generic exception.
    /// </summary>
    public static ErrorResponse ToErrorResponse(Exception ex)
    {
        return new ErrorResponse
        {
            Code = "INTERNAL_ERROR",
            Message = ex.Message,
            Suggestion = "This is an unexpected error. Please report if it persists."
        };
    }
}

/// <summary>
/// Structured error response for JSON serialization.
/// Matches the format specified in REWRITE_PLAN.md section 1.7.
/// </summary>
public class ErrorResponse
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? Suggestion { get; init; }
    public Dictionary<string, object>? Context { get; init; }
}
