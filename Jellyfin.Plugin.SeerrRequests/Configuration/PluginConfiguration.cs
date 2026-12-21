using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SeerrRequests.Configuration;

/// <summary>
/// Configuration du plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets l'adresse de Seerr vue depuis le serveur Jellyfin (ex. http://192.168.1.111:5055).
    /// </summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets la clé API Seerr (Paramètres &gt; Général).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}
