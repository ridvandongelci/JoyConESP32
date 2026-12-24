using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Firmware.Licensing;

/// <summary>Where the app activates licence keys (docs/LICENSING.md, "Licence server").</summary>
public static class LicensingEndpoints
{
    /// <summary>
    /// The licence server's base URL; the app POSTs to <c>/activate</c> and <c>/deactivate</c> under it.
    /// A Cloudflare Worker in front of the shop (docs/LICENSING.md). Until it exists, activating says it
    /// can't reach the server, and licence files can still be imported.
    /// </summary>
    public const string ServerUrl = "https://espcon.axonarcade.com/api/licence";
}

/// <summary>The licence server refused or couldn't be reached. <see cref="Exception.Message"/> is for the user.</summary>
public sealed class LicenceServerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Talks to the licence server: exchanges a licence key from the shop for a signed licence for one board,
/// and frees a board's activation. HTTPS only. Thread-safe.
/// </summary>
public sealed class LicenceServerClient
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly string _appVersion;
    private readonly ILogger _logger;

    /// <summary>Creates a client for <paramref name="baseUrl"/> (default <see cref="LicensingEndpoints.ServerUrl"/>).</summary>
    public LicenceServerClient(string? baseUrl = null, string? appVersion = null, HttpClient? httpClient = null, ILogger<LicenceServerClient>? logger = null)
    {
        var url = (baseUrl ?? LicensingEndpoints.ServerUrl).TrimEnd('/') + "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The licence server URL must be an absolute https:// URL.", nameof(baseUrl));
        }

        _baseUrl = uri;
        _appVersion = appVersion ?? AppVersionInfo.Current.WithoutBuild().ToString();
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Activates <paramref name="licenceKey"/> for <paramref name="boardId"/> and returns the signed envelope
    /// (UTF-8 JSON). Activating a board that already has this key's activation returns its licence again.
    /// Throws <see cref="LicenceServerException"/>.
    /// </summary>
    public Task<byte[]> ActivateAsync(string licenceKey, string boardId, CancellationToken ct = default) =>
        PostAsync("activate", licenceKey, boardId, expectEnvelope: true, ct);

    /// <summary>Frees this board's activation of <paramref name="licenceKey"/>. Throws <see cref="LicenceServerException"/>.</summary>
    public Task DeactivateAsync(string licenceKey, string boardId, CancellationToken ct = default) =>
        PostAsync("deactivate", licenceKey, boardId, expectEnvelope: false, ct);

    private async Task<byte[]> PostAsync(string action, string licenceKey, string boardId, bool expectEnvelope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(licenceKey);
        string board = Licences.NormalizeBoardId(boardId);
        var body = new LicenceServerRequest(licenceKey.Trim(), board, _appVersion);
        using var content = new StringContent(JsonSerializer.Serialize(body, LicenceServerJsonContext.Default.LicenceServerRequest), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var uri = new Uri(_baseUrl, action);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            _logger.LogInformation("Licence server: {Action} for board {Board}", action, board);
            using var response = await _http.PostAsync(uri, content, cts.Token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
            {
                throw new LicenceServerException("The licence server redirected to an insecure address.");
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new LicenceServerException(ErrorMessage(response.StatusCode, bytes));
            }

            if (expectEnvelope && Licences.TryParseEnvelope(bytes) is null)
            {
                throw new LicenceServerException("The licence server sent something that isn't a licence. Try again later.");
            }

            return bytes;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LicenceServerException("The licence server didn't answer. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Licence server unreachable: {Message}", ex.Message);
            throw new LicenceServerException("Couldn't reach the licence server. Check your internet connection and try again.", ex);
        }
    }

    private static string ErrorMessage(HttpStatusCode status, byte[] body)
    {
        try
        {
            if (JsonSerializer.Deserialize(body, LicenceServerJsonContext.Default.LicenceServerError) is { Error: { Length: > 0 } error })
            {
                return error;
            }
        }
        catch (JsonException)
        {
            // Not our JSON (for example a proxy's error page): fall through.
        }

        return status switch
        {
            HttpStatusCode.NotFound => "The licence server isn't available yet. Try again later, or import a licence file.",
            HttpStatusCode.TooManyRequests => "Too many attempts. Wait a minute and try again.",
            _ => string.Create(CultureInfo.InvariantCulture, $"The licence server answered {(int)status}. Try again later."),
        };
    }
}

internal sealed record LicenceServerRequest(string Key, string BoardId, string App);

internal sealed record LicenceServerError(string? Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LicenceServerRequest))]
[JsonSerializable(typeof(LicenceServerError))]
internal sealed partial class LicenceServerJsonContext : JsonSerializerContext;
