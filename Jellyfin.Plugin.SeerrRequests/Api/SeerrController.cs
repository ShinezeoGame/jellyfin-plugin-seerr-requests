using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SeerrRequests.Configuration;
using Jellyfin.Plugin.SeerrRequests.Seerr;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SeerrRequests.Api;

/// <summary>
/// Corps d'une demande.
/// </summary>
public sealed class MediaRequestBody
{
    /// <summary>
    /// Gets or sets le type : movie ou tv.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets l'identifiant TMDB.
    /// </summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }
}

/// <summary>
/// Corps du test de connexion.
/// </summary>
public sealed class ConnectionTestBody
{
    /// <summary>
    /// Gets or sets l'adresse à tester.
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>
    /// Gets or sets la clé API à tester (vide = clé enregistrée).
    /// </summary>
    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; set; }
}

/// <summary>
/// Point d'accès du plugin. Chaque appel est fait au nom du compte Seerr lié à l'utilisateur Jellyfin connecté.
/// </summary>
[ApiController]
[Route("Seerr")]
public class SeerrController : ControllerBase
{
    private const int MaxListedRequests = 30;

    private readonly SeerrClient _seerr;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrController"/> class.
    /// </summary>
    /// <param name="seerr">Client Seerr.</param>
    /// <param name="userManager">Utilisateurs Jellyfin.</param>
    public SeerrController(SeerrClient seerr, IUserManager userManager)
    {
        _seerr = seerr;
        _userManager = userManager;
    }

    /// <summary>
    /// Script ajouté au client web.
    /// </summary>
    /// <returns>JavaScript.</returns>
    [HttpGet("client.js")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.client.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Compte Seerr lié et ses droits.
    /// </summary>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>État.</returns>
    [HttpGet("Me")]
    [Authorize]
    public async Task<ActionResult> GetMe(CancellationToken cancellationToken)
    {
        if (!SeerrClient.IsConfigured)
        {
            return Ok(new { configured = false });
        }

        var jellyfinUserId = CurrentUserId();
        if (jellyfinUserId == Guid.Empty)
        {
            return Ok(new { configured = true, linked = false });
        }

        try
        {
            var linked = await _seerr.FindLinkedUserAsync(jellyfinUserId, cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return Ok(new { configured = true, linked = false });
            }

            var userTask = _seerr.SendAsync(HttpMethod.Get, "/user/" + linked.Id, null, null, cancellationToken);
            var quotaTask = _seerr.SendAsync(HttpMethod.Get, "/user/" + linked.Id + "/quota", null, null, cancellationToken);
            await Task.WhenAll(userTask, quotaTask).ConfigureAwait(false);

            var user = userTask.Result.IsSuccess && userTask.Result.Body is not null
                ? SeerrUser.From(userTask.Result.Body)
                : linked;
            var quota = quotaTask.Result.IsSuccess ? quotaTask.Result.Body : null;

            return Ok(new
            {
                configured = true,
                linked = true,
                name = user.DisplayName,
                movie = Rights(user.Permissions, false, quota?["movie"]),
                tv = Rights(user.Permissions, true, quota?["tv"])
            });
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    /// <summary>
    /// Recherche de films et séries.
    /// </summary>
    /// <param name="query">Texte cherché.</param>
    /// <param name="page">Page.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Résultats.</returns>
    [HttpGet("Search")]
    [Authorize]
    public async Task<ActionResult> Search([FromQuery] string? query, [FromQuery] int page = 1, CancellationToken cancellationToken = default)
    {
        query = query?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return Ok(new { page = 1, totalPages = 0, results = Array.Empty<object>() });
        }

        try
        {
            var linked = await LinkedUser(cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return NotLinked();
            }

            var response = await _seerr.SendAsync(
                HttpMethod.Get,
                "/search?query=" + Uri.EscapeDataString(query) + "&page=" + Math.Clamp(page, 1, 500).ToString(CultureInfo.InvariantCulture),
                linked.Id,
                null,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return Problem502("Erreur Seerr " + response.StatusCode);
            }

            var results = (response.Body?["results"] as JsonArray ?? new JsonArray())
                .Where(n => Json.Str(n, "mediaType") is "movie" or "tv")
                .Select(n => SearchItem(n!))
                .ToList();

            return Ok(new
            {
                page = Json.Int(response.Body, "page") ?? 1,
                totalPages = Json.Int(response.Body, "totalPages") ?? 1,
                results
            });
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    /// <summary>
    /// Crée une demande au nom de l'utilisateur connecté.
    /// </summary>
    /// <param name="body">Média demandé.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>approved ou pending.</returns>
    [HttpPost("Request")]
    [Authorize]
    public async Task<ActionResult> CreateRequest([FromBody] MediaRequestBody body, CancellationToken cancellationToken)
    {
        if (body.Type is not ("movie" or "tv") || body.Id <= 0)
        {
            return BadRequest(new { message = "Demande invalide" });
        }

        try
        {
            var linked = await LinkedUser(cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return NotLinked();
            }

            if (body.Type == "movie" && await HasOpenMovieRequest(body.Id, linked.Id, cancellationToken).ConfigureAwait(false))
            {
                return Conflict(new { message = "Déjà demandé" });
            }

            object payload = body.Type == "tv"
                ? new { mediaType = "tv", mediaId = body.Id, seasons = "all" }
                : new { mediaType = "movie", mediaId = body.Id };
            var response = await _seerr.SendAsync(HttpMethod.Post, "/request", linked.Id, payload, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == StatusCodes.Status201Created)
            {
                // Statut Seerr : 1 en attente, 2 validée.
                var status = Json.Int(response.Body, "status") == 2 ? "approved" : "pending";
                return Ok(new { status });
            }

            var message = response.Message;
            return response.StatusCode switch
            {
                _ when IsCsrfRejection(response)
                    => Problem502("Seerr en lecture seule"),
                StatusCodes.Status403Forbidden when message.Contains("quota", StringComparison.OrdinalIgnoreCase)
                    => StatusCode(StatusCodes.Status403Forbidden, new { message = "Quota atteint" }),
                StatusCodes.Status403Forbidden when message.Contains("blocklist", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("blacklist", StringComparison.OrdinalIgnoreCase)
                    => StatusCode(StatusCodes.Status403Forbidden, new { message = "Titre bloqué" }),
                StatusCodes.Status403Forbidden
                    => StatusCode(StatusCodes.Status403Forbidden, new { message = "Non autorisé" }),
                StatusCodes.Status409Conflict
                    => Conflict(new { message = "Déjà demandé" }),
                StatusCodes.Status202Accepted
                    => Conflict(new { message = "Rien à demander" }),
                _ => Problem502("Erreur Seerr " + response.StatusCode)
            };
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    /// <summary>
    /// Dernières demandes de l'utilisateur connecté.
    /// </summary>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Demandes.</returns>
    [HttpGet("Requests")]
    [Authorize]
    public async Task<ActionResult> GetMyRequests(CancellationToken cancellationToken)
    {
        try
        {
            var linked = await LinkedUser(cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return NotLinked();
            }

            var response = await _seerr.SendAsync(
                HttpMethod.Get,
                "/user/" + linked.Id + "/requests?take=" + MaxListedRequests + "&skip=0",
                linked.Id,
                null,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return Problem502("Erreur Seerr " + response.StatusCode);
            }

            using var throttle = new SemaphoreSlim(6);
            var tasks = (response.Body?["results"] as JsonArray ?? new JsonArray())
                .Where(n => n?["media"] is JsonObject)
                .Select(async n =>
                {
                    var media = n!["media"];
                    var type = Json.Str(media, "mediaType") == "tv" ? "tv" : "movie";
                    var tmdbId = Json.Int(media, "tmdbId") ?? 0;
                    await throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
                    MediaSummary summary;
                    try
                    {
                        summary = await _seerr.GetMediaSummaryAsync(type, tmdbId, linked.Id, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        throttle.Release();
                    }

                    return new
                    {
                        type,
                        id = tmdbId,
                        title = summary.Title,
                        year = summary.Year,
                        poster = summary.Poster,
                        status = RequestStatus(Json.Int(n, "status"), Json.Int(media, "status")),
                        jellyfinId = Json.Str(media, "jellyfinMediaId"),
                        date = Json.Str(n, "createdAt")
                    };
                })
                .ToList();

            return Ok(new { results = await Task.WhenAll(tasks).ConfigureAwait(false) });
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    /// <summary>
    /// Teste l'adresse et la clé API (administrateurs).
    /// </summary>
    /// <param name="body">Valeurs à tester.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Résultat.</returns>
    [HttpPost("Test")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> TestConnection([FromBody] ConnectionTestBody body, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var url = string.IsNullOrWhiteSpace(body.Url) ? config.SeerrUrl : body.Url;
        var key = string.IsNullOrWhiteSpace(body.ApiKey) ? config.ApiKey : body.ApiKey;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            return Ok(new { ok = false, message = "Adresse et clé API requises" });
        }

        try
        {
            var me = await _seerr.SendAsync(HttpMethod.Get, "/auth/me", null, null, cancellationToken, url, key).ConfigureAwait(false);
            if (me.StatusCode is 401 or 403)
            {
                return Ok(new { ok = false, message = "Clé API refusée" });
            }

            if (!me.IsSuccess || Json.Int(me.Body, "id") is null)
            {
                return Ok(new { ok = false, message = "Ce n'est pas un serveur Seerr (code " + me.StatusCode + ")" });
            }

            // Écriture d'essai sans effet : une demande vide est toujours refusée par Seerr,
            // sauf si la protection CSRF bloque toute écriture avant même de la lire.
            var probe = await _seerr.SendAsync(HttpMethod.Post, "/request", null, new { }, cancellationToken, url, key).ConfigureAwait(false);
            if (IsCsrfRejection(probe))
            {
                return Ok(new { ok = false, message = CsrfMessage });
            }

            // Seerr répond 400 (demande incomplète) : tout autre code veut dire que l'envoi a été bloqué en chemin
            // (proxy, pare-feu, autre service sur cette adresse).
            if (probe.StatusCode != StatusCodes.Status400BadRequest)
            {
                return Ok(new { ok = false, message = "Lecture OK, mais l'envoi vers Seerr est bloqué (" + WriteError(probe) + ")" });
            }

            var status = await _seerr.SendAsync(HttpMethod.Get, "/status", null, null, cancellationToken, url, key).ConfigureAwait(false);
            return Ok(new { ok = true, version = Json.Str(status.Body, "version") });
        }
        catch (SeerrUnavailableException ex)
        {
            return Ok(new { ok = false, message = ex.Message });
        }
    }

    /// <summary>
    /// Utilisateurs Jellyfin et compte Seerr lié (administrateurs).
    /// </summary>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Liste.</returns>
    [HttpGet("Users")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> GetUsers(CancellationToken cancellationToken)
    {
        if (!SeerrClient.IsConfigured)
        {
            return Ok(new { configured = false, users = Array.Empty<object>() });
        }

        try
        {
            var seerrUsers = await _seerr.GetUsersAsync(true, cancellationToken).ConfigureAwait(false);
            var jellyfinUsers = _userManager.GetUsers()
                .OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase)
                .Select(u => (Id: u.Id.ToString("N", CultureInfo.InvariantCulture), Name: u.Username))
                .ToList();
            var jellyfinIds = jellyfinUsers.Select(u => u.Id).ToHashSet();
            var linked = jellyfinUsers.ToDictionary(u => u.Id, u => SeerrClient.Resolve(seerrUsers, u.Id));
            var taken = linked.Values.Where(s => s is not null).Select(s => s!.Id).ToHashSet();

            var rows = jellyfinUsers.Select(u =>
                {
                    var s = linked[u.Id];

                    // Compte Seerr existant au même nom mais rattaché à aucun utilisateur Jellyfin actuel
                    // (ancienne installation, compte recréé…) : on propose de le lier plutôt que d'importer.
                    var candidate = s is not null ? null : seerrUsers.FirstOrDefault(c =>
                        !taken.Contains(c.Id)
                        && (c.JellyfinUserId is null || !jellyfinIds.Contains(c.JellyfinUserId))
                        && c.Names.Contains(u.Name.Trim().ToLowerInvariant()));
                    return new
                    {
                        jellyfinId = u.Id,
                        name = u.Name,
                        seerrName = s?.DisplayName,
                        movie = s is null ? null : Rights(s.Permissions, false, null),
                        tv = s is null ? null : Rights(s.Permissions, true, null),
                        candidateId = candidate?.Id,
                        candidateName = candidate?.DisplayName
                    };
                })
                .ToList();
            return Ok(new { configured = true, users = rows });
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    /// <summary>
    /// Lie un utilisateur Jellyfin à un compte Seerr existant (administrateurs).
    /// </summary>
    /// <param name="jellyfinUserId">Identifiant Jellyfin.</param>
    /// <param name="seerrUserId">Identifiant du compte Seerr.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Résultat.</returns>
    [HttpPost("Users/{jellyfinUserId}/Link/{seerrUserId:int}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> LinkUser([FromRoute] string jellyfinUserId, [FromRoute] int seerrUserId, CancellationToken cancellationToken)
    {
        var id = SeerrUser.NormalizeGuid(jellyfinUserId);
        if (id is null || _userManager.GetUserById(Guid.Parse(id)) is null)
        {
            return BadRequest(new { message = "Utilisateur inconnu" });
        }

        try
        {
            var seerrUsers = await _seerr.GetUsersAsync(true, cancellationToken).ConfigureAwait(false);
            if (!seerrUsers.Any(u => u.Id == seerrUserId))
            {
                return BadRequest(new { message = "Compte Seerr introuvable" });
            }
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }

        var plugin = Plugin.Instance!;
        plugin.Configuration.UserLinks.RemoveAll(l => SeerrUser.NormalizeGuid(l.JellyfinUserId) == id || l.SeerrUserId == seerrUserId);
        plugin.Configuration.UserLinks.Add(new UserLink { JellyfinUserId = id, SeerrUserId = seerrUserId });
        plugin.SaveConfiguration();
        return Ok(new { ok = true });
    }

    /// <summary>
    /// Importe un utilisateur Jellyfin dans Seerr, avec les permissions par défaut de Seerr (administrateurs).
    /// </summary>
    /// <param name="jellyfinUserId">Identifiant Jellyfin.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Résultat.</returns>
    [HttpPost("Users/{jellyfinUserId}/Import")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> ImportUser([FromRoute] string jellyfinUserId, CancellationToken cancellationToken)
    {
        var id = SeerrUser.NormalizeGuid(jellyfinUserId);
        if (id is null || _userManager.GetUserById(Guid.Parse(id)) is null)
        {
            return BadRequest(new { message = "Utilisateur inconnu" });
        }

        try
        {
            var response = await _seerr.SendAsync(
                HttpMethod.Post,
                "/user/import-from-jellyfin",
                null,
                new { jellyfinUserIds = new[] { id } },
                cancellationToken).ConfigureAwait(false);
            _seerr.InvalidateUsers();
            if (!response.IsSuccess)
            {
                return Problem502(WriteError(response));
            }

            return await _seerr.FindLinkedUserAsync(Guid.Parse(id), cancellationToken).ConfigureAwait(false) is null
                ? Problem502("Seerr n'a pas trouvé cet utilisateur dans Jellyfin")
                : Ok(new { ok = true });
        }
        catch (SeerrUnavailableException ex)
        {
            return Problem502(ex.Message);
        }
    }

    private const string CsrfMessage = "Seerr refuse les écritures : protection CSRF activée (Seerr > Paramètres > Réseau)";

    // Avec la protection CSRF, Seerr met son API externe en lecture seule et répond « invalid csrf token ».
    private static bool IsCsrfRejection(SeerrResponse response)
        => !response.IsSuccess && response.Message.Contains("csrf", StringComparison.OrdinalIgnoreCase);

    private static string WriteError(SeerrResponse response)
    {
        if (IsCsrfRejection(response))
        {
            return CsrfMessage;
        }

        if (response.Message.Contains("user.email", StringComparison.OrdinalIgnoreCase))
        {
            return "Un compte Seerr porte déjà ce nom : utilise « Lier »";
        }

        return string.IsNullOrWhiteSpace(response.Message)
            ? "Erreur Seerr " + response.StatusCode
            : "Erreur Seerr " + response.StatusCode + " : " + response.Message;
    }

    private static object Rights(long permissions, bool tv, JsonNode? quota)
    {
        var limit = Json.Int(quota, "limit");
        return new
        {
            canRequest = SeerrPermissions.CanRequest(permissions, tv),
            autoApprove = SeerrPermissions.AutoApproves(permissions, tv),
            quotaLimit = limit is > 0 ? limit : null,
            quotaRemaining = limit is > 0 ? Json.Int(quota, "remaining") : null,
            quotaDays = limit is > 0 ? Json.Int(quota, "days") : null
        };
    }

    private static object SearchItem(JsonNode node)
    {
        var isTv = Json.Str(node, "mediaType") == "tv";
        var info = node["mediaInfo"];
        return new
        {
            type = isTv ? "tv" : "movie",
            id = Json.Int(node, "id") ?? 0,
            title = Json.Str(node, isTv ? "name" : "title") ?? "?",
            year = SeerrClient.Year(Json.Str(node, isTv ? "firstAirDate" : "releaseDate")),
            poster = Json.Str(node, "posterPath"),
            status = MediaStatus(Json.Int(info, "status")),
            jellyfinId = Json.Str(info, "jellyfinMediaId")
        };
    }

    // Statuts média Seerr : 1 inconnu, 2 en attente, 3 en cours, 4 partiel, 5 disponible, 6 bloqué, 7 supprimé.
    private static string MediaStatus(int? status) => status switch
    {
        5 => "available",
        4 => "partial",
        3 => "processing",
        2 => "pending",
        6 => "blocked",
        _ => "none"
    };

    // Statuts demande Seerr : 1 en attente, 2 validée, 3 refusée, 4 échec, 5 terminée.
    private static string RequestStatus(int? request, int? media)
    {
        if (media == 5 || request == 5)
        {
            return "available";
        }

        return request switch
        {
            1 => "pending",
            2 => media == 4 ? "partial" : "processing",
            3 => "declined",
            4 => "failed",
            _ => "pending"
        };
    }

    // Même règle que Seerr : un film ne peut avoir qu'une demande ouverte (ni refusée ni terminée).
    // Jellyseerr 2.x ne l'applique pas toujours, d'où cette vérification.
    private async Task<bool> HasOpenMovieRequest(int tmdbId, int asUser, CancellationToken cancellationToken)
    {
        var details = await _seerr.SendAsync(
            HttpMethod.Get,
            "/movie/" + tmdbId.ToString(CultureInfo.InvariantCulture),
            asUser,
            null,
            cancellationToken).ConfigureAwait(false);
        if (!details.IsSuccess || details.Body?["mediaInfo"]?["requests"] is not JsonArray requests)
        {
            return false;
        }

        foreach (var request in requests.OfType<JsonObject>())
        {
            var is4k = request["is4k"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

            // Statuts de demande : 3 refusée, 5 terminée.
            if (!is4k && Json.Int(request, "status") is not (3 or 5))
            {
                return true;
            }
        }

        return false;
    }

    private Guid CurrentUserId()
    {
        var value = User.FindFirst("Jellyfin-UserId")?.Value;
        return Guid.TryParse(value, out var id) ? id : Guid.Empty;
    }

    private async Task<SeerrUser?> LinkedUser(CancellationToken cancellationToken)
    {
        if (!SeerrClient.IsConfigured)
        {
            return null;
        }

        var id = CurrentUserId();
        return id == Guid.Empty ? null : await _seerr.FindLinkedUserAsync(id, cancellationToken).ConfigureAwait(false);
    }

    private ObjectResult NotLinked()
        => Conflict(new { message = SeerrClient.IsConfigured ? "Compte Seerr non lié" : "Seerr non configuré" });

    private ObjectResult Problem502(string message)
        => StatusCode(StatusCodes.Status502BadGateway, new { message });
}
