#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using JobScheduler.Core.Exceptions;

namespace JobScheduler.Core.Utilities;

/// <summary>
/// Provides extension methods for <see cref="ValidationResult"/> to simplify
/// common validation scenarios and result handling, particularly for JSON-related operations.
/// </summary>
public static class ValidationResultJsonExtensions
{
    /// <summary>
    /// Determines whether the validation result is valid.
    /// </summary>
    /// <param name="result">The validation result to check.</param>
    /// <returns>True if the validation result is valid; otherwise false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    public static bool IsValid(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsValid;
    }

    /// <summary>
    /// Gets the error message from the validation result, or returns an empty string if valid.
    /// </summary>
    /// <param name="result">The validation result.</param>
    /// <returns>The error message if invalid; otherwise empty string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    public static string GetErrorMessage(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsValid ? string.Empty : result.Message;
    }

    /// <summary>
    /// Throws a <see cref="JobValidationException"/> if the validation result is invalid.
    /// </summary>
    /// <param name="result">The validation result.</param>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    /// <exception cref="JobValidationException">Thrown when <paramref name="result"/> is invalid.</exception>
    public static void ThrowIfInvalid(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        result.ThrowIfInvalid();
    }

    /// <summary>
    /// Combines two validation results. If both are valid, returns a valid result.
    /// If either is invalid, returns the first invalid result encountered.
    /// </summary>
    /// <param name="result">The current validation result.</param>
    /// <param name="other">Another validation result to combine with.</param>
    /// <returns>A combined validation result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> or <paramref name="other"/> is <see langword="null"/>.</exception>
    public static ValidationResult CombineWith(this ValidationResult result, ValidationResult other)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(other);

        if (result.IsValid && other.IsValid)
        {
            return new ValidationResult(true);
        }

        if (result.IsValid)
        {
            return other;
        }

        if (other.IsValid)
        {
            return result;
        }

        // Both invalid - return the first result
        return result;
    }

    /// <summary>
    /// Validates that a JSON string parameter is not null, empty, or whitespace.
    /// </summary>
    /// <param name="result">The validation result to extend.</param>
    /// <param name="json">The JSON string to validate.</param>
    /// <param name="parameterName">The name of the JSON parameter, used in error messages.</param>
    /// <returns>A new validation result indicating whether the JSON is valid.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    public static ValidationResult ValidateJsonString(this ValidationResult result, string? json, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (string.IsNullOrWhiteSpace(json))
        {
            return new ValidationResult(false, $"{parameterName} is required and cannot be null or empty");
        }

        try
        {
            System.Text.Json.JsonDocument.Parse(json);
            return new ValidationResult(true);
        }
        catch
        {
            return new ValidationResult(false, $"{parameterName} must be valid JSON");
        }
    }

    /// <summary>
    /// Validates that a handler type string is not null or empty.
    /// </summary>
    /// <param name="result">The validation result to extend.</param>
    /// <param name="handlerType">The handler type string to validate.</param>
    /// <param name="parameterName">The name of the handler type parameter, used in error messages.</param>
    /// <returns>A new validation result indicating whether the handler type is valid.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    public static ValidationResult ValidateHandlerTypeString(this ValidationResult result, string? handlerType, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (string.IsNullOrWhiteSpace(handlerType))
        {
            return new ValidationResult(false, $"{parameterName} is required");
        }

        if (handlerType.Length > 500)
        {
            return new ValidationResult(false, $"{parameterName} exceeds maximum length of 500");
        }

        if (!handlerType.Contains('.') || !handlerType.Contains(','))
        {
            return new ValidationResult(false, $"{parameterName} must be in format 'Namespace.Type, AssemblyName'");
        }

        return new ValidationResult(true);
    }
}
