using System.Net;
using System.Text.Json.Nodes;

namespace Margo.Cloud.Engine;

/// <summary>
/// The Responses API as the engine uses it: <c>model.responses.create(**request)</c> with the OpenAI Responses API
/// request shape, returning the response as JSON. Tests pass a fake.
/// </summary>
public interface IModelClient
{
    /// <summary>Create one response. <paramref name="request"/> is the request body (<c>model</c>, <c>instructions</c>,
    /// <c>input</c>, <c>tools</c>, <c>previous_response_id</c>); the result is the response object.</summary>
    Task<JsonNode?> CreateResponseAsync(JsonObject request, CancellationToken cancellationToken = default);
}

/// <summary>A model request failed with an HTTP status (Python: <c>openai.APIStatusError</c> and its subclasses).</summary>
public sealed class ModelApiException : HttpRequestException
{
    public ModelApiException(string message, HttpStatusCode status) : base(message, null, status)
    {
    }

    public ModelApiException()
    {
    }

    public ModelApiException(string message) : base(message)
    {
    }

    public ModelApiException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>The model did not answer in time (Python: <c>openai.APITimeoutError</c>, "Request timed out.").</summary>
public sealed class ModelTimeoutException : TimeoutException
{
    public ModelTimeoutException() : base("Request timed out.")
    {
    }

    public ModelTimeoutException(string message) : base(message)
    {
    }

    public ModelTimeoutException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>The model could not be reached (Python: <c>openai.APIConnectionError</c>, "Connection error.").</summary>
public sealed class ModelConnectionException : HttpRequestException
{
    public ModelConnectionException() : base("Connection error.")
    {
    }

    public ModelConnectionException(string message) : base(message)
    {
    }

    public ModelConnectionException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
