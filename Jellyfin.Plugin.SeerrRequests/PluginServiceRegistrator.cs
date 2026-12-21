using Jellyfin.Plugin.SeerrRequests.Seerr;
using Jellyfin.Plugin.SeerrRequests.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrRequests;

/// <summary>
/// Enregistre les services du plugin.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SeerrClient>();

        // Ajoute le script du plugin à la page du client web, sans toucher aux fichiers de Jellyfin.
        serviceCollection.AddTransient<IStartupFilter, ScriptInjectionStartupFilter>();
    }
}
