using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SeerrRequests.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrRequests.Seerr;

/// <summary>
/// Réponse brute de l'API Seerr.
/// </summary>
/// <param name="StatusCode">Code HTTP.</param>
/// <param name="Body">Corps JSON, ou null.</param>
public sealed record SeerrResponse(int StatusCode, JsonNode? Body)
{
    /// <summary>
    /// Gets a value indicating whether la requête a réussi.
    /// </summary>
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    /// <summary>
    /// Gets le message d'erreur renvoyé par Seerr.
    /// </summary>
    public string Message => Json.Str(Body, "message") ?? Json.Str(Body, "error") ?? string.Empty;
}

/// <summary>
/// Utilisateur Seerr (champs utiles).
/// </summary>
/// <param name="Id">Identifiant Seerr.</param>
/// <param name="DisplayName">Nom affiché.</param>
/// <param name="JellyfinUserId">Identifiant Jellyfin lié (32 hex minuscules), ou null.</param>
/// <param name="Permissions">Masque de permissions Seerr.</param>
/// <param name="Names">Noms connus du compte (nom affiché, identifiant, nom Jellyfin, e-mail), en minuscules.</param>
public sealed record SeerrUser(int Id, string DisplayName, string? JellyfinUserId, long Permissions, IReadOnlyList<string> Names)
{
    /// <summary>
    /// Lit un utilisateur depuis le JSON Seerr.
    /// </summary>
    /// <param name="node">Nœud JSON.</param>
    /// <returns>Utilisateur.</returns>
    public static SeerrUser From(JsonNode node)
    {
        var name = Json.Str(node, "displayName") ?? Json.Str(node, "username")
            ?? Json.Str(node, "jellyfinUsername") ?? Json.Str(node, "email") ?? "?";
        var names = new[] { "displayName", "username", "jellyfinUsername", "email" }
            .Select(k => Json.Str(node, k)?.Trim().ToLowerInvariant())
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .Distinct()
            .ToList();
        return new SeerrUser(
            Json.Int(node, "id") ?? 0,
            name,
            NormalizeGuid(Json.Str(node, "jellyfinUserId")),
            Json.Long(node, "permissions") ?? 0,
            names);
    }

    /// <summary>
    /// Met un identifiant Jellyfin au format de Seerr.
    /// </summary>
    /// <param name="value">Identifiant brut.</param>
    /// <returns>32 caractères hexadécimaux minuscules, ou null.</returns>
    public static string? NormalizeGuid(string? value)
        => Guid.TryParse(value, out var guid) ? guid.ToString("N", CultureInfo.InvariantCulture) : null;
}

/// <summary>
/// Titre, année et affiche d'un média.
/// </summary>
/// <param name="Title">Titre.</param>
/// <param name="Year">Année.</param>
/// <param name="Poster">Chemin TMDB de l'affiche.</param>
public sealed record MediaSummary(string Title, string? Year, string? Poster);

/// <summary>
/// Seerr est injoignable ou mal configuré.
/// </summary>
public sealed class SeerrUnavailableException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrUnavailableException"/> class.
    /// </summary>
    /// <param name="message">Message.</param>
    /// <param name="inner">Exception d'origine.</param>
    public SeerrUnavailableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Client de l'API Seerr. Les appels faits au nom d'un utilisateur passent par l'en-tête X-Api-User :
/// Seerr applique alors ses permissions, ses quotas et sa validation automatique.
/// </summary>
public sealed class SeerrClient
{
    private const int UserPageSize = 100;
    private static readonly TimeSpan UserCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SeerrClient> _logger;
    private readonly SemaphoreSlim _usersLock = new(1, 1);
    private readonly ConcurrentDictionary<string, MediaSummary> _mediaCache = new();

    private IReadOnlyList<SeerrUser> _users = Array.Empty<SeerrUser>();
    private DateTime _usersLoadedAt = DateTime.MinValue;
    private string _usersSource = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Fabrique HTTP de Jellyfin.</param>
    /// <param name="logger">Journal.</param>
    public SeerrClient(IHttpClientFactory httpClientFactory, ILogger<SeerrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets a value indicating whether l'adresse et la clé API sont renseignées.
    /// </summary>
    public static bool IsConfigured
        => !string.IsNullOrWhiteSpace(Config.SeerrUrl) && !string.IsNullOrWhiteSpace(Config.ApiKey);

    /// <summary>
    /// Appelle l'API Seerr.
    /// </summary>
    /// <param name="method">Méthode HTTP.</param>
    /// <param name="path">Chemin après /api/v1.</param>
    /// <param name="asUser">Utilisateur Seerr au nom duquel agir, ou null pour le compte administrateur.</param>
    /// <param name="body">Corps JSON.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <param name="baseUrl">Adresse à utiliser à la place de la configuration.</param>
    /// <param name="apiKey">Clé à utiliser à la place de la configuration.</param>
    /// <returns>Réponse.</returns>
    public async Task<SeerrResponse> SendAsync(
        HttpMethod method,
        string path,
        int? asUser,
        object? body,
        CancellationToken cancellationToken,
        string? baseUrl = null,
        string? apiKey = null)
    {
        var url = NormalizeBaseUrl(baseUrl ?? Config.SeerrUrl);
        var key = (apiKey ?? Config.ApiKey).Trim();

        HttpRequestMessage request;
        try
        {
            request = new HttpRequestMessage(method, new Uri(url + "/api/v1" + path, UriKind.Absolute));
        }
        catch (UriFormatException ex)
        {
            throw new SeerrUnavailableException("Adresse Seerr invalide", ex);
        }

        using (request)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", key);
            if (asUser is not null)
            {
                request.Headers.TryAddWithoutValidation("X-Api-User", asUser.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (body is not null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                var client = _httpClientFactory.CreateClient(NamedClient.Default);
                using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return new SeerrResponse((int)response.StatusCode, ParseJson(text));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                _logger.LogWarning("Seerr injoignable à {Url} : {Error}", url, ex.Message);
                throw new SeerrUnavailableException("Seerr injoignable", ex);
            }
        }
    }

    /// <summary>
    /// Liste les utilisateurs Seerr (mise en cache une minute).
    /// </summary>
    /// <param name="refresh">Recharger si le cache a plus de quelques secondes.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Utilisateurs.</returns>
    public async Task<IReadOnlyList<SeerrUser>> GetUsersAsync(bool refresh, CancellationToken cancellationToken)
    {
        var source = NormalizeBaseUrl(Config.SeerrUrl) + "|" + Config.ApiKey.Trim();
        await _usersLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var age = DateTime.UtcNow - _usersLoadedAt;
            if (source == _usersSource && age < UserCacheDuration && !(refresh && age > MinRefreshInterval))
            {
                return _users;
            }

            var users = new List<SeerrUser>();
            for (var skip = 0; skip < 50_000; skip += UserPageSize)
            {
                var response = await SendAsync(
                    HttpMethod.Get,
                    "/user?take=" + UserPageSize + "&skip=" + skip,
                    null,
                    null,
                    cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccess)
                {
                    throw new SeerrUnavailableException(
                        response.StatusCode is 401 or 403 ? "Clé API Seerr refusée" : "Erreur Seerr " + response.StatusCode);
                }

                var page = response.Body?["results"] as JsonArray;
                if (page is null)
                {
                    break;
                }

                users.AddRange(page.Where(n => n is not null).Select(n => SeerrUser.From(n!)));
                if (page.Count < UserPageSize)
                {
                    break;
                }
            }

            _users = users;
            _usersLoadedAt = DateTime.UtcNow;
            _usersSource = source;
            return users;
        }
        finally
        {
            _usersLock.Release();
        }
    }

    /// <summary>
    /// Trouve le compte Seerr lié à un utilisateur Jellyfin.
    /// </summary>
    /// <param name="jellyfinUserId">Identifiant Jellyfin.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Compte Seerr, ou null s'il n'est pas lié.</returns>
    public async Task<SeerrUser?> FindLinkedUserAsync(Guid jellyfinUserId, CancellationToken cancellationToken)
    {
        var key = jellyfinUserId.ToString("N", CultureInfo.InvariantCulture);
        var user = Resolve(await GetUsersAsync(false, cancellationToken).ConfigureAwait(false), key);
        if (user is not null)
        {
            return user;
        }

        // Le compte vient peut-être d'être importé dans Seerr.
        return Resolve(await GetUsersAsync(true, cancellationToken).ConfigureAwait(false), key);
    }

    /// <summary>
    /// Compte Seerr d'un utilisateur Jellyfin : celui qui porte son identifiant, sinon celui lié à la main.
    /// </summary>
    /// <param name="users">Comptes Seerr.</param>
    /// <param name="jellyfinKey">Identifiant Jellyfin (32 hex).</param>
    /// <returns>Compte, ou null.</returns>
    public static SeerrUser? Resolve(IReadOnlyList<SeerrUser> users, string jellyfinKey)
    {
        var byId = users.FirstOrDefault(u => u.JellyfinUserId == jellyfinKey);
        if (byId is not null)
        {
            return byId;
        }

        var link = Config.UserLinks.FirstOrDefault(l => SeerrUser.NormalizeGuid(l.JellyfinUserId) == jellyfinKey);
        return link is null ? null : users.FirstOrDefault(u => u.Id == link.SeerrUserId);
    }

    /// <summary>
    /// Vide le cache des utilisateurs.
    /// </summary>
    public void InvalidateUsers()
    {
        _usersLoadedAt = DateTime.MinValue;
    }

    /// <summary>
    /// Titre, année et affiche d'un film ou d'une série (mis en cache).
    /// </summary>
    /// <param name="type">movie ou tv.</param>
    /// <param name="tmdbId">Identifiant TMDB.</param>
    /// <param name="asUser">Utilisateur Seerr (pour la langue).</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Résumé.</returns>
    public async Task<MediaSummary> GetMediaSummaryAsync(string type, int tmdbId, int asUser, CancellationToken cancellationToken)
    {
        var cacheKey = type + ":" + tmdbId.ToString(CultureInfo.InvariantCulture);
        if (_mediaCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var response = await SendAsync(
            HttpMethod.Get,
            "/" + type + "/" + tmdbId.ToString(CultureInfo.InvariantCulture),
            asUser,
            null,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess || response.Body is null)
        {
            return new MediaSummary("TMDB " + tmdbId.ToString(CultureInfo.InvariantCulture), null, null);
        }

        var isTv = type == "tv";
        var summary = new MediaSummary(
            Json.Str(response.Body, isTv ? "name" : "title") ?? "?",
            Year(Json.Str(response.Body, isTv ? "firstAirDate" : "releaseDate")),
            Json.Str(response.Body, "posterPath"));
        _mediaCache[cacheKey] = summary;
        return summary;
    }

    /// <summary>
    /// Extrait l'année d'une date ISO.
    /// </summary>
    /// <param name="date">Date.</param>
    /// <returns>Année ou null.</returns>
    public static string? Year(string? date) => date is { Length: >= 4 } ? date[..4] : null;

    private static string NormalizeBaseUrl(string value)
    {
        var url = value.Trim().TrimEnd('/');
        if (url.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^7];
        }

        if (url.Length > 0 && !url.Contains("://", StringComparison.Ordinal))
        {
            url = "http://" + url;
        }

        return url;
    }

    private static JsonNode? ParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Lecture tolérante du JSON Seerr.
/// </summary>
public static class Json
{
    /// <summary>
    /// Lit une chaîne.
    /// </summary>
    /// <param name="node">Nœud.</param>
    /// <param name="name">Propriété.</param>
    /// <returns>Valeur ou null.</returns>
    public static string? Str(JsonNode? node, string name)
    {
        try
        {
            return node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lit un entier.
    /// </summary>
    /// <param name="node">Nœud.</param>
    /// <param name="name">Propriété.</param>
    /// <returns>Valeur ou null.</returns>
    public static int? Int(JsonNode? node, string name)
    {
        var value = Long(node, name);
        return value is null ? null : (int)value.Value;
    }

    /// <summary>
    /// Lit un entier long.
    /// </summary>
    /// <param name="node">Nœud.</param>
    /// <param name="name">Propriété.</param>
    /// <returns>Valeur ou null.</returns>
    public static long? Long(JsonNode? node, string name)
    {
        if (node is not JsonObject obj || obj[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<double>(out var d))
        {
            return (long)d;
        }

        return value.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
            ? p
            : null;
    }
}
