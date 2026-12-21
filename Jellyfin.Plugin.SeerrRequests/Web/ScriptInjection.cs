using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SeerrRequests.Web;

/// <summary>
/// Place le middleware d'injection en tête du pipeline HTTP de Jellyfin.
/// </summary>
public sealed class ScriptInjectionStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<ScriptInjectionMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Ajoute la balise &lt;script&gt; du plugin à index.html quand Jellyfin le sert.
/// Rien n'est écrit sur le disque : désinstaller le plugin suffit à tout retirer.
/// </summary>
public sealed class ScriptInjectionMiddleware
{
    /// <summary>
    /// Attribut qui repère la balise déjà ajoutée.
    /// </summary>
    internal const string Marker = "data-seerr-requests";

    private static readonly string ScriptTag =
        "<script defer " + Marker + " src=\"../Seerr/client.js?v="
        + (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1")
        + "\"></script>";

    private readonly RequestDelegate _next;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScriptInjectionMiddleware"/> class.
    /// </summary>
    /// <param name="next">Middleware suivant.</param>
    public ScriptInjectionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// Traite la requête.
    /// </summary>
    /// <param name="context">Contexte HTTP.</param>
    /// <returns>Tâche.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsWebIndex(context.Request))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Réponse complète et non compressée, pour pouvoir y insérer le script.
        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && (context.Response.ContentType ?? string.Empty).StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
            && !context.Response.Headers.ContainsKey("Content-Encoding"))
        {
            var html = Encoding.UTF8.GetString(bytes);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0 && !html.Contains(Marker, StringComparison.Ordinal))
            {
                bytes = Encoding.UTF8.GetBytes(html.Insert(end, ScriptTag));
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
            }
        }

        context.Response.ContentLength = bytes.Length;
        if (bytes.Length > 0)
        {
            await originalBody.WriteAsync(bytes).ConfigureAwait(false);
        }
    }

    private static bool IsWebIndex(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        return !string.IsNullOrEmpty(path)
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
    }
}
