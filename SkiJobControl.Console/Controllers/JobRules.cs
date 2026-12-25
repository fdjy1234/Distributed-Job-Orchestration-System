using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace SkiJobControl.Console.Controllers;

/// <summary>Limits shared by everything that describes a job.</summary>
internal static class JobRules
{
    public const int MaxPayloadLength = 64 * 1024;
    public const int MaxTimeoutSeconds = 86400; // same as Host:JobTimeoutSeconds
    public const string TypePattern = "^[A-Za-z0-9_.-]*$";
    public const string TypeMessage = "JobType may contain letters, digits, '_', '.' and '-'.";

    public static ValidationResult? ValidatePayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var _ = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            return null;
        }
        catch (JsonException)
        {
            return new ValidationResult("Payload must be a valid JSON document.", ["Payload"]);
        }
    }
}
