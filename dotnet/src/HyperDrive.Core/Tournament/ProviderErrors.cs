using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace HyperDrive.Core.Tournament;

/// <summary>What can go wrong asking a tournament data provider (ProviderErrors.py).</summary>
public static class ProviderErrorKind
{
    /// <summary>The network, the provider's servers, an answer that makes no sense: trying
    /// again later might work.</summary>
    public const string Transient = "transient";
    /// <summary>The API key or token is missing, wrong, or not allowed to see this.</summary>
    public const string Auth = "auth";
    /// <summary>The tournament, event or set doesn't exist (anymore).</summary>
    public const string NotFound = "not_found";
    /// <summary>Too many requests: try again after a while.</summary>
    public const string RateLimited = "rate_limited";

    public static readonly string[] All = [Transient, Auth, NotFound, RateLimited];
}

/// <summary>A request to a provider failed, so "it failed" can be told from "there's nothing".
/// Response is what the provider answered, if anything; RetryAfter the seconds it asked to wait
/// (rate limited only).</summary>
public class ProviderException(string message, string kind = ProviderErrorKind.Transient,
    JsonNode? response = null, double? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public string Kind { get; } = kind;
    public JsonNode? Response { get; } = response;
    public double? RetryAfter { get; } = retryAfter;

    /// <summary>Whether the same request might work later, without the user changing anything.</summary>
    public bool Retryable => Kind is ProviderErrorKind.Transient or ProviderErrorKind.RateLimited;

    public override string ToString() => $"{Kind}: {Message}";
}

/// <summary>
/// A provider's public methods only throw a ProviderException inside <c>using
/// (ProviderErrors.Raise())</c>, which is how the data manager and the stream queue call them.
/// Called directly, they log the error and return something empty, as they always did: the web
/// server's actions call them that way. Like Python's, it's per thread.
/// </summary>
public static class ProviderErrors
{
    [ThreadStatic] static int _depth;

    public static ProviderException FromHttpStatus(int status, string message, JsonNode? response = null, double? retryAfter = null) => status switch
    {
        401 or 403 => new(message, ProviderErrorKind.Auth, response),
        404 => new(message, ProviderErrorKind.NotFound, response),
        429 => new(message, ProviderErrorKind.RateLimited, response, retryAfter),
        _ => new(message, ProviderErrorKind.Transient, response),
    };

    /// <summary>The provider methods this thread calls inside throw when they can't get their answer.</summary>
    public static IDisposable Raise()
    {
        _depth++;
        return new Scope();
    }

    public static bool Raising => _depth > 0;

    sealed class Scope : IDisposable
    {
        bool _done;

        public void Dispose()
        {
            if (!_done) _depth--;
            _done = true;
        }
    }

    /// <summary>What a provider's public method does with the error that stopped it: throws it
    /// inside Raise(), else logs it and returns empty.</summary>
    public static T Failed<T>(ProviderException error, T empty, ILogger? logger = null)
    {
        if (Raising) throw error;
        logger?.LogError("{Error}", error.ToString());
        return empty;
    }
}
